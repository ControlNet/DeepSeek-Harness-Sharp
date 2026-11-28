using Dsh.Boot;
using Dsh.Envira;
using Dsh.RemoteHost;

namespace Dsh.Host;

internal sealed class HarnessRemoteSoftwareBackend(EnviraService service) : IRemoteSoftwareBackend
{
    public async Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing, Action<string>? progress, CancellationToken cancellationToken)
    {
        try
        {
            var path = await service.EnsureReadyAsync(installIfMissing, progress, cancellationToken).ConfigureAwait(false);
            return new RemoteSoftwareEnsureResult(true, EnviraBootstrapper.IsSupportedPlatform, path);
        }
        catch (PlatformNotSupportedException error)
        {
            return new RemoteSoftwareEnsureResult(false, false, null, error.Message);
        }
        catch (InvalidOperationException error)
        {
            return new RemoteSoftwareEnsureResult(false, EnviraBootstrapper.IsSupportedPlatform, null, error.Message);
        }
    }

    public async Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken)
    {
        var snapshot = await service.QuerySnapshotAsync(refreshLatest, cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareSnapshot(
            snapshot.Available,
            snapshot.PlatformSupported,
            snapshot.ExecutablePath,
            snapshot.Version,
            snapshot.Items.Select(MapItem).ToList());
    }

    public async Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken)
        => MapPlan(await service.PlanAsync(operation, items, cancellationToken).ConfigureAwait(false));

    public async Task<RemoteSoftwareRunResult> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force,
        Action<RemoteSoftwareEvent>? onEvent,
        CancellationToken cancellationToken)
    {
        var summary = await service.RunAsync(
            runId,
            operation,
            items,
            force,
            onEvent is null ? null : ev => onEvent(MapEvent(runId, ev)),
            cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareRunResult(runId, summary.Succeeded, summary.Ok, summary.Total, summary.Failed, summary.SkippedCount);
    }

    public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken)
        => Task.FromResult(service.CancelRun(runId));

    public async Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken)
    {
        var explain = await service.ExplainAsync(itemId, cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareExplain(
            MapItem(new EnviraSnapshotItem(explain.Item, explain.Desc, [], DshCatalogOverlay.IsRecommended(explain.Item.Id))),
            explain.Desc,
            explain.Detect?.Cmd,
            explain.Detect?.Exit,
            explain.Detect?.Output,
            explain.Plan is { } plan ? MapPlan(plan) : null);
    }

    private static RemoteSoftwareItem MapItem(EnviraSnapshotItem item)
    {
        var s = item.Status;
        return new RemoteSoftwareItem(
            s.Id,
            s.Kind,
            s.Category,
            s.Label,
            s.Present,
            s.Version,
            s.Ownership,
            s.Path,
            s.Via,
            s.Scope,
            s.Latest,
            s.Reason,
            s.LastError,
            item.Description,
            item.Bundles,
            item.IsRecommended);
    }

    private static RemoteSoftwarePlan MapPlan(EnviraPlan plan)
        => new(
            plan.Units.Select(unit => new RemoteSoftwarePlanUnit(
                unit.Id,
                unit.Kind,
                unit.Action,
                unit.Via,
                unit.Scope,
                unit.Steps.Select(step => new RemoteSoftwarePlanStep(step.Label, step.Cmd)).ToList(),
                unit.Deps,
                unit.Reason)).ToList(),
            plan.Skipped.Select(skip => new RemoteSoftwareSkippedItem(skip.Id, skip.Reason)).ToList(),
            plan.NeedsSudo);

    private static RemoteSoftwareEvent MapEvent(string runId, EnviraRunEvent ev)
        => new(
            runId,
            ev.Event,
            ev.Index,
            ev.Id,
            ev.Action,
            ev.Via,
            ev.Scope,
            ev.Line,
            ev.Outcome,
            ev.Version,
            ev.Error,
            ev.Needs,
            ev.Seconds,
            ev.Message,
            ev.Code,
            ev.Ok,
            ev.Total);
}
