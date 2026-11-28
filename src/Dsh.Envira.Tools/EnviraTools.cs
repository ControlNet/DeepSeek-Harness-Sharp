using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Safety;

namespace Dsh.Envira.Tools;

/** Exposes user-scope software discovery, planning, and safety-approved install/update/retry tools. */
public sealed class EnviraTools(EnviraService service) : IDisposable
{
    private const string ToolGroup = "envira";
    private const string ToolGroupSummary = "Inspect and manage user-scope developer tools and runtimes.";

    private readonly List<IDisposable> _registrations = [];
    private int _disposed;

    public IDisposable Register(Context context)
    {
        var runtime = context.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
        _registrations.Add(runtime.Register(Define(
            "envira_status",
            "Inspect user-scope software installation status, versions, and catalog items without modifying the machine.",
            """{"category":{"type":"string","description":"Optional category filter, e.g. agent, language, runtime, cli."},"query":{"type":"string","description":"Optional substring filter against item id, label, or description."},"missingOnly":{"type":"boolean","description":"Return only items that are currently not installed."},"refreshLatest":{"type":"boolean","description":"Fetch upstream latest versions when online."}}""",
            [],
            StatusAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "envira_plan",
            "Preview the exact user-scope installation, update, or retry steps before requesting execution.",
            """{"operation":{"type":"string","enum":["install","update","retry"],"description":"Operation to plan (defaults to install)."},"items":{"type":"array","items":{"type":"string"},"description":"Catalog item or bundle ids."}}""",
            [],
            PlanAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "envira_explain",
            "Inspect detection details, install route, and plan for a single software catalog item or bundle.",
            """{"item":{"type":"string","description":"Catalog item or bundle id."}}""",
            ["item"],
            ExplainAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "envira_install",
            "Install requested catalog tools or bundles into user scope after showing the planned commands for user approval.",
            """{"items":{"type":"array","items":{"type":"string"},"description":"Catalog tool or bundle ids to install."},"force":{"type":"boolean","description":"Reinstall even if already present."}}""",
            ["items"],
            (args, exec) => RunWithApprovalAsync("install", ReadItems(args), args.TryGetProperty("force", out var f) && f.ValueKind == JsonValueKind.True, exec),
            readOnly: false)));
        _registrations.Add(runtime.Register(Define(
            "envira_update",
            "Update managed user-scope tools after showing the planned commands for user approval.",
            """{"items":{"type":"array","items":{"type":"string"},"description":"Optional catalog ids; omit to update all managed items."}}""",
            [],
            (args, exec) => RunWithApprovalAsync("update", ReadItems(args), force: false, exec),
            readOnly: false)));
        _registrations.Add(runtime.Register(Define(
            "envira_retry",
            "Retry previously failed user-scope software steps after showing the planned commands for user approval.",
            """{}""",
            [],
            (_, exec) => RunWithApprovalAsync("retry", [], force: false, exec),
            readOnly: false)));
        return this;
    }

    private async Task<object?> StatusAsync(JsonElement arguments, ToolRunContext execution)
    {
        var category = ReadOptionalString(arguments, "category");
        var query = ReadOptionalString(arguments, "query");
        var missingOnly = arguments.TryGetProperty("missingOnly", out var m) && m.ValueKind == JsonValueKind.True;
        var refreshLatest = arguments.TryGetProperty("refreshLatest", out var r) && r.ValueKind == JsonValueKind.True;

        var snapshot = await service.QuerySnapshotAsync(refreshLatest, execution.Signal).ConfigureAwait(false);
        var filtered = snapshot.Items.Where(item =>
        {
            if (missingOnly && item.Status.Present)
                return false;
            if (category is not null && !string.Equals(item.Status.Category, category, StringComparison.OrdinalIgnoreCase))
                return false;
            if (query is not null
                && !item.Status.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !item.Status.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !(item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;
            return true;
        });

        var itemsArray = new JsonArray();
        foreach (var item in filtered)
            itemsArray.Add(SerializeSnapshotItem(item));

        return new JsonObject
        {
            ["available"] = snapshot.Available,
            ["platformSupported"] = snapshot.PlatformSupported,
            ["version"] = snapshot.Version,
            ["items"] = itemsArray,
        };
    }

    private async Task<object?> PlanAsync(JsonElement arguments, ToolRunContext execution)
    {
        var operation = ReadOptionalString(arguments, "operation") ?? "install";
        var items = ReadItems(arguments);
        var plan = await service.PlanAsync(operation, items, execution.Signal).ConfigureAwait(false);
        return SerializePlan(plan);
    }

    private async Task<object?> ExplainAsync(JsonElement arguments, ToolRunContext execution)
    {
        var itemId = arguments.GetProperty("item").GetString()!;
        var explain = await service.ExplainAsync(itemId, execution.Signal).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["item"] = SerializeStatus(explain.Item),
            ["description"] = explain.Desc,
            ["plan"] = explain.Plan is not null ? SerializePlan(explain.Plan) : null,
        };
        if (explain.Detect is { } detect)
        {
            result["detect"] = new JsonObject
            {
                ["command"] = detect.Cmd,
                ["exit"] = detect.Exit,
                ["output"] = detect.Output,
            };
        }
        return result;
    }

    private async Task<object?> RunWithApprovalAsync(
        string operation,
        IReadOnlyList<string> items,
        bool force,
        ToolRunContext execution)
    {
        var plan = await service.PlanAsync(operation, items, execution.Signal).ConfigureAwait(false);
        if (plan.NeedsSudo)
            throw new InvalidOperationException("Refused plan requiring elevated privileges (sudo); only user-scope installs are permitted.");

        if (plan.Units.Count == 0)
        {
            return new JsonObject
            {
                ["ran"] = false,
                ["succeeded"] = true,
                ["ok"] = 0,
                ["total"] = 0,
                ["failed"] = 0,
                ["skipped"] = SerializeSkipped(plan.Skipped),
            };
        }

        var summary = BuildApprovalSummary(operation, plan);
        var approval = execution.Agent is { } agent
            ? new SettingsApproval(new ApprovalRequest(agent, execution.Name, execution.CallId, summary, execution.Arguments.GetRawText()))
            : (SettingsApproval?)null;
        await SafetyFileAccess.AuthorizeAsync(service.UserBinDirectory, "write", execution, execution.Signal, approval).ConfigureAwait(false);

        var runId = Guid.NewGuid().ToString("N");
        List<string> logs = [];
        var outcome = await service.RunAsync(runId, operation, items, force, ev =>
        {
            if (ev.Event == "step_log" && !string.IsNullOrWhiteSpace(ev.Line))
                logs.Add(ev.Line);
        }, execution.Signal).ConfigureAwait(false);

        return new JsonObject
        {
            ["ran"] = true,
            ["runId"] = runId,
            ["succeeded"] = outcome.Succeeded,
            ["ok"] = outcome.Ok,
            ["total"] = outcome.Total,
            ["failed"] = outcome.Failed,
            ["skipped"] = SerializeSkipped(plan.Skipped),
            ["logs"] = new JsonArray(logs.TakeLast(40).Select(line => (JsonNode?)JsonValue.Create(line)).ToArray()),
        };
    }

    private static string BuildApprovalSummary(string operation, EnviraPlan plan)
    {
        var lines = new List<string>(plan.Units.Count + 1)
        {
            $"Approve user-scope software {operation} ({plan.Units.Count} unit(s)):"
        };
        foreach (var unit in plan.Units)
        {
            var commands = unit.Steps
                .Where(step => !string.IsNullOrWhiteSpace(step.Cmd))
                .Select(step => step.Cmd!.Trim());
            var preview = string.Join(" && ", commands);
            lines.Add(preview.Length > 0
                ? $"- {unit.Id} ({unit.Action} via {unit.Via}, {unit.Scope}): {preview}"
                : $"- {unit.Id} ({unit.Action} via {unit.Via}, {unit.Scope})");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static ToolDefinition Define(
        string name,
        string description,
        string properties,
        string[] required,
        Func<JsonElement, ToolRunContext, Task<object?>> execute,
        bool readOnly) => new()
    {
        Name = name,
        Description = description,
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = JsonNode.Parse(properties),
            ["required"] = new JsonArray(required.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
        },
        Output = new ToolOutputDefinition(new JsonObject { ["type"] = "object" }, (_, value) => [new TextBlock(value.GetRawText())]),
        Disclosure = new ToolDisclosure(ToolGroup, ToolGroupSummary),
        IsConcurrencySafe = readOnly ? _ => true : null,
        MediatesFileAccess = !readOnly,
        Execute = execute,
    };

    private static IReadOnlyList<string> ReadItems(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array)
            return [];
        return array.EnumerateArray()
            .Where(element => element.ValueKind == JsonValueKind.String)
            .Select(element => element.GetString()!)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
    }

    private static string? ReadOptionalString(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonObject SerializeSnapshotItem(EnviraSnapshotItem item)
    {
        var obj = SerializeStatus(item.Status);
        obj["description"] = item.Description;
        obj["bundles"] = new JsonArray(item.Bundles.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray());
        obj["recommended"] = item.IsRecommended;
        return obj;
    }

    private static JsonObject SerializeStatus(EnviraItemStatus status) => new()
    {
        ["id"] = status.Id,
        ["kind"] = status.Kind,
        ["category"] = status.Category,
        ["label"] = status.Label,
        ["present"] = status.Present,
        ["version"] = status.Version,
        ["ownership"] = status.Ownership,
        ["path"] = status.Path,
        ["via"] = status.Via,
        ["scope"] = status.Scope,
        ["latest"] = status.Latest,
        ["reason"] = status.Reason,
        ["lastError"] = status.LastError,
    };

    private static JsonObject SerializePlan(EnviraPlan plan)
    {
        var units = new JsonArray();
        foreach (var unit in plan.Units)
        {
            var steps = new JsonArray();
            foreach (var step in unit.Steps)
            {
                steps.Add(new JsonObject
                {
                    ["label"] = step.Label,
                    ["command"] = step.Cmd,
                });
            }
            units.Add(new JsonObject
            {
                ["id"] = unit.Id,
                ["kind"] = unit.Kind,
                ["action"] = unit.Action,
                ["via"] = unit.Via,
                ["scope"] = unit.Scope,
                ["steps"] = steps,
                ["dependencies"] = new JsonArray(unit.Deps.Select(d => (JsonNode?)JsonValue.Create(d)).ToArray()),
                ["reason"] = unit.Reason,
            });
        }
        return new JsonObject
        {
            ["needsSudo"] = plan.NeedsSudo,
            ["units"] = units,
            ["skipped"] = SerializeSkipped(plan.Skipped),
        };
    }

    private static JsonArray SerializeSkipped(IReadOnlyList<EnviraSkippedItem> skipped)
    {
        var arr = new JsonArray();
        foreach (var item in skipped)
        {
            arr.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["reason"] = item.Reason,
            });
        }
        return arr;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var reg in _registrations)
            reg.Dispose();
    }
}
