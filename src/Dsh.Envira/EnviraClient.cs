using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Dsh.Envira;

/** Subprocess client for `envira` CLI `--json` and NDJSON commands (user-scope only, no env-var config). */
public sealed class EnviraClient(string executable, EnviraOptions options)
{
    public string Executable { get; } = executable;

    public Task<IReadOnlyList<EnviraItemStatus>> StatusAsync(bool latest = false, bool refresh = false, CancellationToken cancellationToken = default)
    {
        List<string> args = ["status", "--json"];
        if (latest)
            args.Add("--latest");
        if (refresh)
            args.Add("--refresh");
        return QueryAsync(args, EnviraJsonContext.Default.IReadOnlyListEnviraItemStatus, cancellationToken);
    }

    public Task<EnviraCatalog> CatalogAsync(CancellationToken cancellationToken = default)
        => QueryAsync(["catalog", "show", "--json"], EnviraJsonContext.Default.EnviraCatalog, cancellationToken);

    public Task<EnviraDoctor> DoctorAsync(CancellationToken cancellationToken = default)
        => QueryAsync(["doctor", "--json"], EnviraJsonContext.Default.EnviraDoctor, cancellationToken);

    public Task<EnviraExplain> ExplainAsync(string item, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(item);
        return QueryAsync(["explain", item, "--json"], EnviraJsonContext.Default.EnviraExplain, cancellationToken);
    }

    public Task<EnviraPlan> PlanAsync(IReadOnlyList<string> items, CancellationToken cancellationToken = default)
        => QueryAsync(["plan", .. items, "--json"], EnviraJsonContext.Default.EnviraPlan, cancellationToken);

    public async Task<EnviraPlan> DryRunPlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
    {
        List<string> args = operation switch
        {
            "install" => ["install", .. items, "--dry-run", "--json"],
            "update" => ["update", .. items, "--dry-run", "--json"],
            "retry" => ["retry", "--dry-run", "--json"],
            _ => throw new ArgumentException($"Unsupported operation \"{operation}\".", nameof(operation)),
        };
        EnviraRunEvent? plan = null;
        await StreamRunAsync(args, ev =>
        {
            if (ev.Event == "plan")
                plan = ev;
        }, cancellationToken).ConfigureAwait(false);
        return new EnviraPlan(plan?.Units ?? [], plan?.Skipped ?? [], plan?.NeedsSudo ?? false, []);
    }

    public Task<EnviraRunSummary> RunAsync(
        string operation,
        IReadOnlyList<string> items,
        bool force = false,
        Action<EnviraRunEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        List<string> args = operation switch
        {
            "install" => ["install", .. items, "-y", "--json"],
            "update" => ["update", .. items, "-y", "--json"],
            "retry" => ["retry", "-y", "--json"],
            _ => throw new ArgumentException($"Unsupported operation \"{operation}\" (expected install, update, or retry).", nameof(operation)),
        };
        if (force && operation == "install")
            args.Add("--force");
        return StreamRunAsync(args, onEvent, cancellationToken);
    }

    private async Task<T> QueryAsync<T>(IEnumerable<string> commandArgs, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var startInfo = BuildStartInfo(commandArgs);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Failed to start {Executable}.");
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            KillProcessTree(process);
            throw;
        }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw CreateFailure(stdout, stderr, process.ExitCode);
        return JsonSerializer.Deserialize(stdout, typeInfo)
            ?? throw new InvalidDataException("Software manager returned an empty JSON payload.");
    }

    private async Task<EnviraRunSummary> StreamRunAsync(
        IEnumerable<string> commandArgs,
        Action<EnviraRunEvent>? onEvent,
        CancellationToken cancellationToken)
    {
        var startInfo = BuildStartInfo(commandArgs);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Failed to start {Executable}.");
        process.StandardInput.Close();
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        EnviraRunEvent? errorEvent = null;
        EnviraRunEvent? finishedEvent = null;
        EnviraRunEvent? planEvent = null;
        List<EnviraRunEvent> unitFinished = [];

        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var ev = JsonSerializer.Deserialize(line, EnviraJsonContext.Default.EnviraRunEvent);
                if (ev is null)
                    continue;
                onEvent?.Invoke(ev);
                switch (ev.Event)
                {
                    case "plan":
                        planEvent = ev;
                        break;
                    case "unit_finished":
                        unitFinished.Add(ev);
                        break;
                    case "finished":
                        finishedEvent = ev;
                        break;
                    case "error":
                        errorEvent = ev;
                        break;
                }
            }
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            KillProcessTree(process);
            throw;
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        if (errorEvent is not null)
            throw new EnviraCommandException(errorEvent.Code ?? "error", errorEvent.Message ?? "Software operation failed.");
        if (process.ExitCode != 0 && finishedEvent is null)
            throw CreateFailure("", stderr, process.ExitCode);

        var ok = finishedEvent?.Ok ?? unitFinished.Count(u => string.Equals(u.Outcome, "ok", StringComparison.Ordinal));
        var total = finishedEvent?.Total ?? unitFinished.Count;
        var failed = unitFinished.Count(u => string.Equals(u.Outcome, "failed", StringComparison.Ordinal) || string.Equals(u.Outcome, "blocked", StringComparison.Ordinal));
        return new EnviraRunSummary(
            Succeeded: process.ExitCode == 0 && failed == 0,
            Ok: ok,
            Total: total,
            Failed: failed,
            SkippedCount: planEvent?.Skipped?.Count ?? 0);
    }

    private ProcessStartInfo BuildStartInfo(IEnumerable<string> commandArgs)
    {
        var startInfo = new ProcessStartInfo(Executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--scope");
        startInfo.ArgumentList.Add("user");
        if (options.NoRemoteCatalog)
            startInfo.ArgumentList.Add("--no-remote");
        if (options.ExtraCatalogPaths is { Count: > 0 } catalogs)
        {
            foreach (var catalog in catalogs.Where(path => !string.IsNullOrWhiteSpace(path)))
            {
                startInfo.ArgumentList.Add("--catalog");
                startInfo.ArgumentList.Add(catalog.Trim());
            }
        }
        if (options.StepTimeoutSeconds is > 0 and var timeout)
        {
            startInfo.ArgumentList.Add("--step-timeout");
            startInfo.ArgumentList.Add(timeout.ToString());
        }
        if (options.Retries is >= 0 and var retries)
        {
            startInfo.ArgumentList.Add("--retries");
            startInfo.ArgumentList.Add(retries.ToString());
        }
        if (options.Jobs is > 0 and var jobs)
        {
            startInfo.ArgumentList.Add("--jobs");
            startInfo.ArgumentList.Add(jobs.ToString());
        }
        foreach (var arg in commandArgs)
            startInfo.ArgumentList.Add(arg);
        return startInfo;
    }

    private static Exception CreateFailure(string stdout, string stderr, int exitCode)
    {
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try
            {
                var err = JsonSerializer.Deserialize(stdout, EnviraJsonContext.Default.EnviraRunEvent);
                if (err is { Event: "error" })
                    return new EnviraCommandException(err.Code ?? "error", err.Message ?? $"Command failed (exit {exitCode}).");
            }
            catch (JsonException)
            {
            }
        }
        var detail = string.IsNullOrWhiteSpace(stderr) ? $"Software manager exited with code {exitCode}." : stderr.Trim();
        return new InvalidOperationException(detail);
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}

public sealed record EnviraRunSummary(bool Succeeded, int Ok, int Total, int Failed, int SkippedCount);
