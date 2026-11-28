using System.Collections.Concurrent;
using Dsh.Boot;
using Dsh.Runtime;

namespace Dsh.Envira;

/** Host-owned software management facade backed by EnviraBootstrapper and EnviraClient. */
public sealed class EnviraService(
    HarnessHome home,
    EnviraOptions options,
    OutboundProxy? proxy = null,
    string? userHomeDirectory = null,
    Func<string, CancellationToken, Task<(byte[] Binary, string Sha256Hex)>>? downloader = null) : IDisposable
{
    public const string ServiceName = "envira";

    private readonly SemaphoreSlim _bootstrapGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new(StringComparer.Ordinal);
    private readonly Lock _catalogGate = new();
    private EnviraCatalog? _catalogCache;
    private bool _disposed;

    public HarnessHome Home => home;
    public EnviraOptions Options => options;

    public string UserBinDirectory
    {
        get
        {
            var baseHome = string.IsNullOrWhiteSpace(userHomeDirectory)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : userHomeDirectory;
            return Path.Combine(baseHome, ".local", "bin");
        }
    }

    public async Task<string> EnsureReadyAsync(bool installIfMissing = true, Action<string>? progress = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _bootstrapGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var effective = installIfMissing ? options : options with { AutoBootstrap = false };
            var executable = await EnviraBootstrapper.EnsureAsync(effective, home, proxy, progress, cancellationToken, downloader).ConfigureAwait(false);
            if (options.InstallOverlay)
                DshCatalogOverlay.EnsureOverlayFile(userHomeDirectory);
            return executable;
        }
        finally
        {
            _bootstrapGate.Release();
        }
    }

    public async Task<EnviraSnapshot> QuerySnapshotAsync(bool refreshLatest = false, CancellationToken cancellationToken = default)
    {
        var existing = EnviraBootstrapper.ResolveExisting(options, home);
        if (existing is null)
        {
            return new EnviraSnapshot(
                Available: false,
                PlatformSupported: EnviraBootstrapper.IsSupportedPlatform,
                ExecutablePath: null,
                Version: null,
                Items: []);
        }
        if (options.InstallOverlay)
            DshCatalogOverlay.EnsureOverlayFile(userHomeDirectory);

        var client = new EnviraClient(existing, options);
        var statusTask = client.StatusAsync(latest: refreshLatest, refresh: refreshLatest, cancellationToken: cancellationToken);
        var catalogTask = GetCatalogAsync(client, cancellationToken);
        var doctorTask = client.DoctorAsync(cancellationToken);
        await Task.WhenAll(statusTask, catalogTask, doctorTask).ConfigureAwait(false);

        var statuses = await statusTask.ConfigureAwait(false);
        var catalog = await catalogTask.ConfigureAwait(false);
        var doctor = await doctorTask.ConfigureAwait(false);
        var bundlesByItem = IndexBundles(catalog);
        var items = statuses.Select(item => new EnviraSnapshotItem(
            item,
            DescribeItem(catalog, item),
            bundlesByItem.GetValueOrDefault(item.Id) ?? [],
            DshCatalogOverlay.IsRecommended(item.Id))).ToList();
        return new EnviraSnapshot(true, EnviraBootstrapper.IsSupportedPlatform, existing, doctor.Envira, items);
    }

    public async Task<EnviraPlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
    {
        var executable = await EnsureReadyAsync(installIfMissing: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var client = new EnviraClient(executable, options);
        if (operation is "plan" or "install")
            return await client.PlanAsync(items, cancellationToken).ConfigureAwait(false);
        return await client.DryRunPlanAsync(operation, items, cancellationToken).ConfigureAwait(false);
    }

    public async Task<EnviraRunSummary> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force = false,
        Action<EnviraRunEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        var executable = await EnsureReadyAsync(installIfMissing: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_activeRuns.TryAdd(runId, linked))
        {
            linked.Dispose();
            throw new InvalidOperationException($"Run \"{runId}\" is already active.");
        }
        try
        {
            var client = new EnviraClient(executable, options);
            var summary = await client.RunAsync(operation, items, force, onEvent, linked.Token).ConfigureAwait(false);
            if (summary.Ok > 0)
                await RefreshProcessPathAsync(client, linked.Token).ConfigureAwait(false);
            return summary;
        }
        finally
        {
            _activeRuns.TryRemove(runId, out _);
            linked.Dispose();
        }
    }

    public bool CancelRun(string runId)
    {
        if (!_activeRuns.TryGetValue(runId, out var cts))
            return false;
        cts.Cancel();
        return true;
    }

    public async Task<EnviraExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
    {
        var executable = await EnsureReadyAsync(installIfMissing: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await new EnviraClient(executable, options).ExplainAsync(itemId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task RefreshProcessPathAsync(EnviraClient client, CancellationToken cancellationToken)
    {
        try
        {
            var doctor = await client.DoctorAsync(cancellationToken).ConfigureAwait(false);
            var dirs = doctor.Path
                .Where(entry => entry.Exists && !string.IsNullOrWhiteSpace(entry.Dir))
                .Select(entry => entry.Dir)
                .Append(UserBinDirectory)
                .Where(Directory.Exists)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
            if (dirs.Count == 0)
                return;

            var current = Environment.GetEnvironmentVariable("PATH") ?? "";
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var existing = new HashSet<string>(current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries), comparer);
            var missing = dirs.Where(dir => !existing.Contains(dir)).ToList();
            if (missing.Count == 0)
                return;

            var updated = current.Length == 0
                ? string.Join(Path.PathSeparator, missing)
                : $"{string.Join(Path.PathSeparator, missing)}{Path.PathSeparator}{current}";
            Environment.SetEnvironmentVariable("PATH", updated);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
        }
    }

    private async Task<EnviraCatalog> GetCatalogAsync(EnviraClient client, CancellationToken cancellationToken)
    {
        lock (_catalogGate)
            if (_catalogCache is { } cached)
                return cached;
        var loaded = await client.CatalogAsync(cancellationToken).ConfigureAwait(false);
        lock (_catalogGate)
            _catalogCache = loaded;
        return loaded;
    }

    private static Dictionary<string, IReadOnlyList<string>> IndexBundles(EnviraCatalog catalog)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (catalog.Bundles is null)
            return [];
        foreach (var (bundleId, bundle) in catalog.Bundles)
        {
            if (bundle.Items is null)
                continue;
            foreach (var item in bundle.Items)
            {
                if (!map.TryGetValue(item, out var list))
                {
                    list = [];
                    map[item] = list;
                }
                list.Add(bundleId);
            }
        }
        return map.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal);
    }

    private static string? DescribeItem(EnviraCatalog catalog, EnviraItemStatus item)
        => string.Equals(item.Kind, "config", StringComparison.OrdinalIgnoreCase)
            ? catalog.Configs?.GetValueOrDefault(item.Id)?.Desc
            : catalog.Tools?.GetValueOrDefault(item.Id)?.Desc;

    public void Dispose()
    {
        _disposed = true;
        foreach (var (_, cts) in _activeRuns)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        _bootstrapGate.Dispose();
    }
}
