using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Envira;
using Dsh.Envira.Gui;
using Dsh.Envira.Tools;
using Dsh.Fleet;
using Dsh.GitInspect;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Host;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Safety;
using Dsh.Transport;
using Dsh.Workspace;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class EnviraIntegrationTests
{
    [Fact(Timeout = 10000)]
    public async Task Bootstrapper_VerifiesSha256_RejectsCorruptBinary_AndReusesExisting()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!EnviraBootstrapper.IsSupportedPlatform)
            return;

        var root = TempTree.CreateDirectory("envira-boot");
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var emptyBin = Path.Combine(root, "empty-bin");
            Directory.CreateDirectory(emptyBin);
            Environment.SetEnvironmentVariable("PATH", emptyBin);

            var home = HarnessHome.Resolve(root);
            home.Ensure();
            var options = new EnviraOptions { AutoBootstrap = true };

            var payload = "#!/usr/bin/env sh\necho ok\n"u8.ToArray();
            var validHash = Convert.ToHexStringLower(SHA256.HashData(payload));
            var downloadCount = 0;

            await Assert.ThrowsAsync<InvalidDataException>(() => EnviraBootstrapper.EnsureAsync(
                options,
                home,
                downloader: (_, _) =>
                {
                    downloadCount++;
                    return Task.FromResult((payload, new string('0', 64)));
                },
                cancellationToken: ct));

            var expectedPath = EnviraBootstrapper.ManagedBinaryPath(home);
            Assert.False(File.Exists(expectedPath));
            Assert.Equal(1, downloadCount);

            var installedPath = await EnviraBootstrapper.EnsureAsync(
                options,
                home,
                downloader: (url, _) =>
                {
                    downloadCount++;
                    Assert.Contains("envira-", url, StringComparison.Ordinal);
                    return Task.FromResult((payload, validHash));
                },
                cancellationToken: ct);

            Assert.Equal(expectedPath, installedPath);
            Assert.True(File.Exists(installedPath));
            Assert.Equal(2, downloadCount);

            var reusedPath = await EnviraBootstrapper.EnsureAsync(
                options,
                home,
                downloader: (_, _) => throw new InvalidOperationException("should not download twice"),
                cancellationToken: ct);

            Assert.Equal(installedPath, reusedPath);
            Assert.Equal(2, downloadCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 15000)]
    public async Task ClientAndService_QueryPlanStreamEventsRefreshPathAndCancelCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        if (OperatingSystem.IsWindows())
            return;

        var root = TempTree.CreateDirectory("envira-svc");
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var envHome = Path.Combine(root, "user-home");
            var toolBin = Path.Combine(envHome, ".local", "bin");
            Directory.CreateDirectory(toolBin);
            var shim = CreateEnviraShim(root, toolBin);

            var home = HarnessHome.Resolve(Path.Combine(root, "dsh-home"));
            home.Ensure();
            var options = new EnviraOptions { Executable = shim, AutoBootstrap = false, InstallOverlay = true };
            using var service = new EnviraService(home, options, userHomeDirectory: envHome);

            var snapshot = await service.QuerySnapshotAsync(refreshLatest: true, ct);
            Assert.True(snapshot.Available);
            Assert.Equal("0.1.0-test", snapshot.Version);
            Assert.True(File.Exists(Path.Combine(envHome, ".config", "envira", "catalog.d", "90-dsh.toml")));
            Assert.Contains(snapshot.Items, item => item.Status.Id == "codex" && item.IsRecommended && !item.Status.Present);
            Assert.Contains(snapshot.Items, item => item.Status.Id == "git" && item.IsRecommended && item.Status.Present);

            var installPlan = await service.PlanAsync("install", ["codex"], ct);
            Assert.False(installPlan.NeedsSudo);
            Assert.Single(installPlan.Units);
            Assert.Contains("npm install -g @openai/codex", installPlan.Units[0].Steps[0].Cmd);

            var updatePlan = await service.PlanAsync("update", ["codex"], ct);
            Assert.Single(updatePlan.Units);
            var retryPlan = await service.PlanAsync("retry", [], ct);
            Assert.Single(retryPlan.Units);

            var explain = await service.ExplainAsync("codex", ct);
            Assert.Equal("codex", explain.Item.Id);
            Assert.Equal("codex --version", explain.Detect?.Cmd);

            List<EnviraRunEvent> events = [];
            var summary = await service.RunAsync("run-1", "install", ["codex"], onEvent: events.Add, cancellationToken: ct);
            Assert.True(summary.Succeeded);
            Assert.Equal(1, summary.Ok);
            Assert.Contains(events, ev => ev.Event == "step_log" && ev.Line == "installing codex");
            Assert.Contains(toolBin, (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));

            File.WriteAllText(Path.Combine(root, "error.flag"), "1");
            var cmdError = await Assert.ThrowsAsync<EnviraCommandException>(() => service.RunAsync("run-err", "install", ["codex"], cancellationToken: ct));
            Assert.Equal("network", cmdError.Code);
            File.Delete(Path.Combine(root, "error.flag"));

            File.WriteAllText(Path.Combine(root, "slow.flag"), "1");
            var firstEventSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowTask = service.RunAsync("run-slow", "install", ["codex"], onEvent: ev =>
            {
                if (ev.Event == "unit_started")
                    firstEventSeen.TrySetResult();
            }, cancellationToken: ct);
            await firstEventSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(service.CancelRun("run-slow"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowTask);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 15000)]
    public async Task RemoteSoftwareRpc_StreamsEventsAndCancelsOverHarnessHostFixture()
    {
        var ct = TestContext.Current.CancellationToken;
        if (OperatingSystem.IsWindows())
            return;

        var root = TempTree.CreateDirectory("envira-rpc");
        try
        {
            var toolBin = Path.Combine(root, "bin");
            Directory.CreateDirectory(toolBin);
            var shim = CreateEnviraShim(root, toolBin);
            var yaml = $$"""
                plugins:
                  "@deepseek-ai/dsh-envira":
                    enabled: true
                    executable: "{{shim}}"
                    autoBootstrap: false
                    installOverlay: false
                """;
            await using var host = await HarnessHostFixture.CreateAsync("env", ct, homeSettings: yaml);
            var client = await host.ConnectAsync("software-client", ct);

            Assert.True(client.Supports(SoftwareProtocol.Capability));

            var ensure = await client.Software.EnsureAsync(installIfMissing: true, ct);
            Assert.True(ensure.Available);
            Assert.Equal(shim, ensure.ExecutablePath);

            var status = await client.Software.StatusAsync(refreshLatest: false, ct);
            Assert.True(status.Available);
            Assert.Contains(status.Items, item => item.Id == "codex");

            var plan = await client.Software.PlanAsync("install", ["codex"], ct);
            Assert.Single(plan.Units);

            var explain = await client.Software.ExplainAsync("codex", ct);
            Assert.Equal("codex", explain.Item.Id);

            List<RemoteSoftwareEvent> pushed = [];
            var runResult = await client.Software.RunAsync(
                "rpc-run-1",
                "install",
                ["codex"],
                onEvent: pushed.Add,
                cancellationToken: ct);
            Assert.True(runResult.Succeeded);
            Assert.Equal(1, runResult.Ok);
            Assert.Contains(pushed, ev => ev.RunId == "rpc-run-1" && ev.Event == "step_log");

            File.WriteAllText(Path.Combine(root, "slow.flag"), "1");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runTask = client.Software.RunAsync("rpc-slow", "install", ["codex"], onEvent: ev =>
            {
                if (ev.Event == "unit_started")
                    started.TrySetResult();
            }, cancellationToken: ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(await client.Software.CancelAsync("rpc-slow", ct));
            await Assert.ThrowsAnyAsync<Exception>(() => runTask);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task EnviraTools_FilterStatusEnforceSafetyApprovalSkipEmptyPlanAndBlockSudo()
    {
        var ct = TestContext.Current.CancellationToken;
        if (OperatingSystem.IsWindows())
            return;

        var root = TempTree.CreateDirectory("envira-tools");
        try
        {
            var envHome = Path.Combine(root, "home");
            var toolBin = Path.Combine(envHome, ".local", "bin");
            Directory.CreateDirectory(toolBin);
            var shim = CreateEnviraShim(root, toolBin);

            var dshRoot = Path.Combine(root, "dsh-home");
            var home = HarnessHome.Resolve(dshRoot);
            home.Ensure();
            var options = new EnviraOptions { Executable = shim, AutoBootstrap = false, InstallOverlay = false };
            using var service = new EnviraService(home, options, userHomeDirectory: envHome);

            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dshRoot);
            ctx.SetOwn("harnessOptions", new HarnessOptions(home, root));
            var safety = new SafetySettings
            {
                Whitelist = new()
                {
                    ["envira-readonly"] = new() { Tool = ["envira_status", "envira_plan", "envira_explain"] },
                },
            };
            _ = new SafetyPolicySource(ctx, () => new HarnessSettings { Safety = safety });
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            var tools = new ToolRuntime(ctx);
            var approval = new RecordingApprovalService();
            ctx.Provide("approval", approval);
            using var registered = new EnviraTools(service).Register(ctx);
            var agent = InspectionTestAgent.Open(ctx);

            var statusResult = Assert.IsType<ToolExecutionResult.Success>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-status"),
                Name = "envira_status",
                Arguments = JsonDocument.Parse("""{"category":"agent","missingOnly":true}""").RootElement,
                Agent = agent,
                Signal = ct,
            }));
            var statusItems = statusResult.Value.GetProperty("items");
            Assert.Single(statusItems.EnumerateArray());
            Assert.Equal("codex", statusItems[0].GetProperty("id").GetString());

            var planResult = Assert.IsType<ToolExecutionResult.Success>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-plan"),
                Name = "envira_plan",
                Arguments = JsonDocument.Parse("""{"operation":"install","items":["codex"]}""").RootElement,
                Agent = agent,
                Signal = ct,
            }));
            Assert.Single(planResult.Value.GetProperty("units").EnumerateArray());
            Assert.Empty(approval.Requests);

            approval.NextOutcome = ApprovalOutcome.Rejected;
            var rejected = Assert.IsType<ToolExecutionResult.Failure>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-reject"),
                Name = "envira_install",
                Arguments = JsonDocument.Parse("""{"items":["codex"]}""").RootElement,
                Agent = agent,
                Signal = ct,
            }));
            Assert.Single(approval.Requests);
            Assert.Contains("npm install -g @openai/codex", approval.Requests[0].Reason);
            Assert.False(File.Exists(Path.Combine(root, "ran.marker")));

            approval.NextOutcome = ApprovalOutcome.AllowedOnce;
            var approved = Assert.IsType<ToolExecutionResult.Success>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-allow"),
                Name = "envira_install",
                Arguments = JsonDocument.Parse("""{"items":["codex"]}""").RootElement,
                Agent = agent,
                Signal = ct,
            }));
            Assert.True(approved.Value.GetProperty("succeeded").GetBoolean());
            Assert.True(File.Exists(Path.Combine(root, "ran.marker")));
            Assert.Equal(2, approval.Requests.Count);

            var emptyPlanResult = Assert.IsType<ToolExecutionResult.Success>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-empty"),
                Name = "envira_install",
                Arguments = JsonDocument.Parse("""{"items":["already-installed"]}""").RootElement,
                Agent = agent,
                Signal = ct,
            }));
            Assert.False(emptyPlanResult.Value.GetProperty("ran").GetBoolean());
            Assert.Equal(2, approval.Requests.Count);

            File.WriteAllText(Path.Combine(root, "sudo.flag"), "1");
            var sudoBlocked = Assert.IsType<ToolExecutionResult.Failure>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-sudo"),
                Name = "envira_install",
                Arguments = JsonDocument.Parse("""{"items":["codex"]}""").RootElement,
                Agent = agent,
                Signal = ct,
            }));
            Assert.Equal(2, approval.Requests.Count);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task GuiViewModels_FilterStreamLogsShowWslGuidanceAndInstallMissingAgent()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeWorkspaceHost();
        using var softwareVm = new SoftwarePageViewModel((_, _) => Task.FromResult<IWorkspaceHost>(host), ["wsl-ubuntu", "win-local"], "wsl-ubuntu");
        await softwareVm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, softwareVm.Items.Count);
        Assert.True(softwareVm.IsEnviraAvailable);
        Assert.False(softwareVm.HasWslGuidance);

        softwareVm.OnlyMissing = true;
        Assert.Single(softwareVm.Items);
        Assert.Equal("codex", softwareVm.Items[0].Id);

        softwareVm.OnlyMissing = false;
        softwareVm.SearchText = "OpenAI";
        Assert.Single(softwareVm.Items);

        softwareVm.SearchText = "";
        await softwareVm.InstallItemCommand.ExecuteAsync(softwareVm.Items.First(item => item.Id == "codex"));
        Assert.Contains(softwareVm.LogLines, line => line.Contains("installed codex"));
        Assert.False(softwareVm.Items.First(item => item.Id == "codex").CanInstall);

        host.SoftwareDomain.PlatformSupported = false;
        await softwareVm.RefreshCommand.ExecuteAsync(null);
        Assert.True(softwareVm.HasWslGuidance);

        if (OperatingSystem.IsWindows())
            return;

        var agentInstalled = false;
        await using var hostFixture = await HarnessHostFixture.CreateAsync(
            "ens",
            ct,
            decorateBackend: inner => new CatalogSwappingBackend(inner, () => agentInstalled, () => agentInstalled = true));
        TempTree.AssertFitsMacOsSocketLimit(RemoteHostEndpoint.SocketPath(hostFixture.Root));
        await WaitUntilAsync(() => File.Exists(RemoteHostEndpoint.SocketPath(hostFixture.Root)), ct);
        var options = FleetConnectionTests.TestOptions with { ClientName = "envira-gui-test" };
        var store = new MachineStore(new HarnessHome(hostFixture.Root));
        await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
            store,
            options,
            () => new FleetClient([MachineSpec.Local(hostFixture.Root, "alpha")], options)));
        fleet.Start();
        await fleet.Find("alpha")!.WaitConnectedAsync(ct);

        using var form = new NewSessionViewModel(fleet, new FleetSessionActions(fleet), "alpha", hostFixture.Root);
        await WaitUntilAsync(() => form.Agents.Count > 0, ct);

        Assert.Contains(form.InstallableMissingAgents, item => item.CatalogId == "codex");
        var codexAction = form.InstallableMissingAgents.First(item => item.CatalogId == "codex");
        await form.InstallMissingAgentCommand.ExecuteAsync(codexAction);

        Assert.Empty(form.InstallableMissingAgents);
        Assert.Contains(form.Agents, choice => choice.Entry.AgentKind == "codex" && choice.IsAvailable);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting for async ViewModel update.");
            await Task.Delay(25, cancellationToken);
        }
    }

    private static string CreateEnviraShim(string root, string toolBin)
    {
        var shimPath = Path.Combine(root, "envira-shim.sh");
        var script = """
            #!/usr/bin/env sh
            set -eu
            ROOT="__ROOT__"
            TOOL_BIN="__TOOL_BIN__"

            while [ "$#" -gt 0 ]; do
              case "$1" in
                --scope|--catalog|--step-timeout|--retries|--jobs) shift 2 ;;
                --no-remote) shift ;;
                *) break ;;
              esac
            done

            cmd="${1:-}"
            shift || true

            case "$cmd" in
              status)
                printf '[{"id":"codex","kind":"tool","category":"agent","label":"Codex CLI","present":false,"via":"npm","scope":"user","latest":"0.2.0"},{"id":"git","kind":"tool","category":"scm","label":"Git","present":true,"version":"2.47.0","ownership":"system","via":"apt","scope":"user"}]\n'
                ;;
              catalog)
                printf '{"tools":{"codex":{"desc":"OpenAI Codex CLI","category":"agent"},"git":{"desc":"Version control","category":"scm"}},"bundles":{"dsh-recommended":{"name":"Recommended","items":["codex","git"]}}}\n'
                ;;
              doctor)
                printf '{"envira":"0.1.0-test","install":{"channel":"github","exe":"%s"},"facts":{"os":"linux","distro_id":"ubuntu","distro_name":"Ubuntu","arch":"x86_64","wsl":false,"user_mode":true},"path":[{"dir":"%s","exists":true}],"rc_duplicates":["export PATH=secret-token"]}\n' "$0" "$TOOL_BIN"
                ;;
              explain)
                printf '{"item":{"id":"codex","kind":"tool","category":"agent","label":"Codex CLI","present":false,"via":"npm","scope":"user"},"desc":"OpenAI Codex CLI","detect":{"cmd":"codex --version","exit":1,"output":"not found"},"plan":{"units":[{"id":"codex","kind":"tool","action":"install","via":"npm","scope":"user","steps":[{"label":"install","cmd":"npm install -g @openai/codex"}],"deps":[],"reason":"missing"}],"skipped":[],"needs_sudo":false}}\n'
                ;;
              plan)
                if [ -f "$ROOT/sudo.flag" ]; then
                  printf '{"units":[{"id":"codex","kind":"tool","action":"install","via":"apt","scope":"system","steps":[{"label":"install","cmd":"sudo apt install codex"}],"deps":[],"reason":"missing"}],"skipped":[],"needs_sudo":true}\n'
                elif printf '%s\n' "$*" | grep -q 'already-installed'; then
                  printf '{"units":[],"skipped":[{"id":"already-installed","reason":"already present"}],"needs_sudo":false}\n'
                else
                  printf '{"units":[{"id":"codex","kind":"tool","action":"install","via":"npm","scope":"user","steps":[{"label":"install","cmd":"npm install -g @openai/codex"}],"deps":[],"reason":"missing"}],"skipped":[],"needs_sudo":false}\n'
                fi
                ;;
              install|update|retry)
                has_dry=0
                for arg in "$@"; do
                  if [ "$arg" = "--dry-run" ]; then has_dry=1; fi
                done
                if [ "$has_dry" = "1" ]; then
                  printf '{"event":"plan","units":[{"id":"codex","kind":"tool","action":"%s","via":"npm","scope":"user","steps":[{"label":"step","cmd":"npm install -g @openai/codex"}],"deps":[],"reason":"planned"}],"skipped":[],"needs_sudo":false}\n' "$cmd"
                  exit 0
                fi
                if [ -f "$ROOT/error.flag" ]; then
                  printf '{"event":"error","code":"network","message":"offline"}\n'
                  exit 2
                fi
                printf '{"event":"plan","units":[{"id":"codex","kind":"tool","action":"%s","via":"npm","scope":"user","steps":[{"label":"step","cmd":"npm install -g @openai/codex"}],"deps":[],"reason":"planned"}],"skipped":[],"needs_sudo":false}\n' "$cmd"
                printf '{"event":"unit_started","index":0,"id":"codex","action":"%s","via":"npm","scope":"user"}\n' "$cmd"
                if [ -f "$ROOT/slow.flag" ]; then
                  sleep 10
                  exit 0
                fi
                touch "$ROOT/ran.marker"
                printf '{"event":"step_log","index":0,"id":"codex","line":"installing codex"}\n'
                printf '{"event":"unit_finished","index":0,"id":"codex","outcome":"ok","version":"0.2.0","seconds":0.1}\n'
                printf '{"event":"finished","ok":1,"total":1}\n'
                ;;
              *)
                echo "unknown command: $cmd" >&2
                exit 1
                ;;
            esac
            """
            .Replace("__ROOT__", root, StringComparison.Ordinal)
            .Replace("__TOOL_BIN__", toolBin, StringComparison.Ordinal);
        File.WriteAllText(shimPath, script);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(shimPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shimPath;
    }

    private sealed class RecordingApprovalService : IApprovalService
    {
        public List<ApprovalRequest> Requests { get; } = [];
        public ApprovalOutcome NextOutcome { get; set; } = ApprovalOutcome.AllowedOnce;

        public Task<ApprovalOutcome> Request(ApprovalRequest request, CancellationToken signal)
        {
            Requests.Add(request);
            return Task.FromResult(NextOutcome);
        }

        public bool IsDenied(IAgent agent) => false;
    }

    private sealed class FakeWorkspaceHost : IWorkspaceHost
    {
        public HostHelloResponse Hello => new(true, HostProtocol.Version, HostProtocol.ReleaseVersion, null, [SoftwareProtocol.Capability]);
        public bool Supports(string capability) => capability == SoftwareProtocol.Capability;
        public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", "/tmp"));
        public IWorkspaceAgents Agent => throw new NotSupportedException();
        public T? GetCapability<T>() where T : class => null;
        public IWorkspaceFiles Files => throw new NotSupportedException();
        public IWorkspaceGit Git => throw new NotSupportedException();
        public IWorkspaceNotifications Notifications => throw new NotSupportedException();
        public IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
        public IWorkspacePlugins Plugins => throw new NotSupportedException();
        public IWorkspaceNetwork Network => throw new NotSupportedException();
        public IWorkspaceTerminals Pty => throw new NotSupportedException();
        public FakeSoftwareDomain SoftwareDomain { get; } = new();
        public IWorkspaceSoftware Software => SoftwareDomain;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => throw new NotSupportedException();
        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => throw new NotSupportedException();
        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeSoftwareDomain : IWorkspaceSoftware
    {
        public bool PlatformSupported { get; set; } = true;
        public bool CodexInstalled { get; set; }

        public Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing = true, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwareEnsureResult(true, PlatformSupported, "/fake/envira"));

        public Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest = false, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwareSnapshot(
                Available: true,
                PlatformSupported: PlatformSupported,
                ExecutablePath: "/fake/envira",
                Version: "0.1.0",
                Items:
                [
                    new RemoteSoftwareItem("codex", "tool", "agent", "Codex CLI", CodexInstalled, CodexInstalled ? "0.2.0" : null, "envira", "/bin/codex", "npm", "user", Description: "OpenAI Codex CLI", IsRecommended: true),
                    new RemoteSoftwareItem("git", "tool", "scm", "Git", true, "2.47.0", "system", "/usr/bin/git", "apt", "user", Description: "Version control", IsRecommended: true),
                ]));

        public Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwarePlan(
                [new RemoteSoftwarePlanUnit("codex", "tool", operation, "npm", "user", [new RemoteSoftwarePlanStep("install", "npm install -g @openai/codex")], [], "missing")],
                [],
                false));

        public Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force = false, Action<RemoteSoftwareEvent>? onEvent = null, CancellationToken cancellationToken = default)
        {
            CodexInstalled = true;
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "unit_started", 0, "codex", operation, "npm", "user"));
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "step_log", 0, "codex", Line: "installed codex"));
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "unit_finished", 0, "codex", Outcome: "ok", Version: "0.2.0"));
            return Task.FromResult(new RemoteSoftwareRunResult(runId, true, 1, 1, 0, 0));
        }

        public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwareExplain(
                new RemoteSoftwareItem(itemId, "tool", "agent", "Codex CLI", CodexInstalled),
                "OpenAI Codex CLI",
                "codex --version",
                CodexInstalled ? 0 : 1,
                CodexInstalled ? "0.2.0" : "not found"));
    }

    private sealed class CatalogSwappingBackend(
        IRemoteHostBackend inner,
        Func<bool> isInstalled,
        Action markInstalled) : IRemoteHostBackend, IRemoteAgentBackend, IRemoteSoftwareBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => inner.InfoAsync(cancellationToken);
        public IRemoteSessionBackend Session => inner.Session;
        public IRemoteAgentBackend Agent => this;
        public IRemotePtyBackend? Pty => inner.Pty;
        public HostFileSystem? Files => inner.Files;
        public HostGitService? Git => inner.Git;
        public HostNotificationCenter? Notifications => inner.Notifications;
        public IRemoteSessionEditingBackend? SessionEditing => inner.SessionEditing;
        public IRemotePluginsBackend? Plugins => inner.Plugins;
        public IRemoteNetworkBackend? Network => inner.Network;
        public IRemoteSoftwareBackend Software => this;
        public IRemoteEditorBackend? Editor => inner.Editor;

        public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteAgentCatalogEntry>>(
            [
                new RemoteAgentCatalogEntry(HostAgentKinds.Dsharp, "DSH", HostSessionKinds.Harness, true, false, false, true, false),
                new RemoteAgentCatalogEntry("codex", "Codex", "codex", isInstalled(), true, true, true, false),
            ]);

        public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
            => inner.Agent!.StartAgentAsync(request, cancellationToken);
        public Task PromptAgentAsync(string sessionId, string text, CancellationToken cancellationToken)
            => inner.Agent!.PromptAgentAsync(sessionId, text, cancellationToken);
        public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken)
            => inner.Agent!.CancelAgentAsync(sessionId, cancellationToken);
        public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken)
            => inner.Agent!.StopAgentAsync(sessionId, cancellationToken);
        public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken)
            => inner.Agent!.ResumeAgentAsync(sessionId, cancellationToken);

        public Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing, Action<string>? progress, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwareEnsureResult(true, true, "/fake/envira"));
        public Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwareSnapshot(true, true, "/fake/envira", "0.1.0", []));
        public Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwarePlan([], [], false));
        public Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force, Action<RemoteSoftwareEvent>? onEvent, CancellationToken cancellationToken)
        {
            markInstalled();
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "step_log", 0, "codex", Line: "codex installed"));
            return Task.FromResult(new RemoteSoftwareRunResult(runId, true, 1, 1, 0, 0));
        }
        public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwareExplain(new RemoteSoftwareItem(itemId, "tool", "agent", itemId, isInstalled())));
    }
}
