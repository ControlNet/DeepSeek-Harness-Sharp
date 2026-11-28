using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Gui.Services;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Envira.Gui;

/** View item wrapping a catalog tool/config status entry for display and per-row install/update actions. */
public sealed class SoftwareItemViewModel(RemoteSoftwareItem item)
{
    public RemoteSoftwareItem Item { get; } = item;
    public string Id => Item.Id;
    public string Label => string.IsNullOrWhiteSpace(Item.Label) ? Item.Id : Item.Label;
    public string Kind => Item.Kind;
    public string Category => Item.Category;
    public bool Present => Item.Present;
    public bool IsRecommended => Item.IsRecommended;
    public bool HasUpdate => Item.Present && !string.IsNullOrWhiteSpace(Item.Latest)
        && !string.Equals(Item.Latest, Item.Version, StringComparison.OrdinalIgnoreCase);
    public string StatusBadge => Item.Present
        ? (HasUpdate ? $"可更新 → {Item.Latest}" : $"已安装 {Item.Version ?? ""}".Trim())
        : "未安装";
    public string OwnershipText => string.IsNullOrWhiteSpace(Item.Ownership) ? "-" : Item.Ownership;
    public string ViaText => string.IsNullOrWhiteSpace(Item.Via) ? "-" : Item.Via;
    public string ScopeText => string.IsNullOrWhiteSpace(Item.Scope) ? "-" : Item.Scope;
    public string? Description => Item.Description;
    public string? LastError => Item.LastError;
    public bool CanInstall => !Item.Present;
    public bool CanUpdate => Item.Present;
}

/** Standalone workspace page view model managing local, SSH, Iroh, and WSL user-scope software. */
public sealed partial class SoftwarePageViewModel : ObservableObject, IDisposable
{
    private const int MaxLogLines = 500;
    public const string CategoryAll = "全部";
    public const string CategoryRecommended = "推荐";

    private readonly Func<string, CancellationToken, Task<IWorkspaceHost>> _hostResolver;
    private readonly List<SoftwareItemViewModel> _allItems = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _activeRun;
    private string? _activeRunId;
    private string? _activeRunMachine;
    private bool _disposed;

    public SoftwarePageViewModel(FleetWorkspace? fleet, string? initialMachine = null)
        : this(
            ResolveFromFleet(fleet),
            fleet?.Client.Machines.Select(machine => machine.Machine.Name).ToList() ?? [],
            initialMachine,
            autoLoad: true)
    {
    }

    internal SoftwarePageViewModel(
        Func<string, CancellationToken, Task<IWorkspaceHost>> hostResolver,
        IReadOnlyList<string> machines,
        string? initialMachine = null,
        bool autoLoad = false)
    {
        _hostResolver = hostResolver;
        foreach (var machine in machines)
            Machines.Add(machine);
        Categories.Add(CategoryAll);
        Categories.Add(CategoryRecommended);

        _selectedMachine = initialMachine is not null && Machines.Contains(initialMachine)
            ? initialMachine
            : Machines.FirstOrDefault();

        if (autoLoad && SelectedMachine is not null)
            _ = RefreshAsync();
    }

    public ObservableCollection<string> Machines { get; } = [];
    public ObservableCollection<string> Categories { get; } = [];
    public ObservableCollection<SoftwareItemViewModel> Items { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    [ObservableProperty] private string? _selectedMachine;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedCategory = CategoryAll;
    [ObservableProperty] private bool _onlyMissing;
    [ObservableProperty] private SoftwareItemViewModel? _selectedItem;
    [ObservableProperty] private RemoteSoftwareExplain? _selectedExplain;
    [ObservableProperty] private RemoteSoftwarePlan? _activePlan;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isSupportedPlatform = true;
    [ObservableProperty] private bool _isEnviraAvailable;
    [ObservableProperty] private string _statusMessage = "就绪。";
    [ObservableProperty] private string? _enviraVersion;

    public bool HasWslGuidance => !IsSupportedPlatform;
    public bool CanBootstrapEnvira => !IsLoading && !IsRunning && IsSupportedPlatform && !IsEnviraAvailable;
    public bool HasSelectedExplain => SelectedExplain is not null;
    public bool HasActivePlan => ActivePlan is { Units.Count: > 0 };
    public string LogText => string.Join(Environment.NewLine, LogLines);

    partial void OnSelectedMachineChanged(string? value)
    {
        if (!_disposed && value is not null)
            _ = RefreshAsync();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnSelectedCategoryChanged(string value) => ApplyFilter();
    partial void OnOnlyMissingChanged(bool value) => ApplyFilter();
    partial void OnIsLoadingChanged(bool value) => NotifyCommandStates();
    partial void OnIsRunningChanged(bool value) => NotifyCommandStates();
    partial void OnIsSupportedPlatformChanged(bool value)
    {
        OnPropertyChanged(nameof(HasWslGuidance));
        OnPropertyChanged(nameof(CanBootstrapEnvira));
    }
    partial void OnIsEnviraAvailableChanged(bool value) => OnPropertyChanged(nameof(CanBootstrapEnvira));
    partial void OnSelectedExplainChanged(RemoteSoftwareExplain? value) => OnPropertyChanged(nameof(HasSelectedExplain));
    partial void OnActivePlanChanged(RemoteSoftwarePlan? value) => OnPropertyChanged(nameof(HasActivePlan));

    partial void OnSelectedItemChanged(SoftwareItemViewModel? value)
    {
        NotifyCommandStates();
        SelectedExplain = null;
        if (value is not null && IsEnviraAvailable && !_disposed)
            _ = ExplainSelectedAsync();
    }

    [RelayCommand(CanExecute = nameof(CanQuery))]
    public Task RefreshAsync() => LoadSnapshotAsync(refreshLatest: false);

    [RelayCommand(CanExecute = nameof(CanQuery))]
    public Task CheckUpdatesAsync() => LoadSnapshotAsync(refreshLatest: true);

    [RelayCommand(CanExecute = nameof(CanBootstrapEnvira))]
    public async Task BootstrapEnviraAsync()
    {
        if (SelectedMachine is not { } machine)
            return;
        IsLoading = true;
        StatusMessage = $"正在初始化 {machine} 上的用户级软件管理器…";
        try
        {
            var host = await _hostResolver(machine, _lifetime.Token).ConfigureAwait(false);
            if (!host.Supports(SoftwareProtocol.Capability))
            {
                SetUnsupportedHost(machine);
                return;
            }
            var ensured = await host.Software.EnsureAsync(installIfMissing: true, _lifetime.Token).ConfigureAwait(false);
            Dispatch(() =>
            {
                IsSupportedPlatform = ensured.PlatformSupported;
                IsEnviraAvailable = ensured.Available;
                StatusMessage = ensured.Available
                    ? $"软件管理器已就绪 ({ensured.ExecutablePath})。"
                    : ensured.Message ?? "初始化失败。";
            });
            if (ensured.Available)
                await LoadSnapshotAsync(refreshLatest: false).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Dispatch(() => StatusMessage = $"初始化失败: {error.Message}");
        }
        finally
        {
            Dispatch(() => IsLoading = false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExplain))]
    public async Task ExplainSelectedAsync()
    {
        if (SelectedMachine is not { } machine || SelectedItem is not { } item)
            return;
        try
        {
            var host = await _hostResolver(machine, _lifetime.Token).ConfigureAwait(false);
            if (!host.Supports(SoftwareProtocol.Capability))
                return;
            var explain = await host.Software.ExplainAsync(item.Id, _lifetime.Token).ConfigureAwait(false);
            Dispatch(() =>
            {
                SelectedExplain = explain;
                if (explain.Plan is not null)
                    ActivePlan = explain.Plan;
            });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Dispatch(() => StatusMessage = $"读取详情失败: {error.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanMutateSelected))]
    public Task InstallSelectedAsync()
        => SelectedItem is { } item ? RunOperationAsync("install", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanMutateSelected))]
    public Task UpdateSelectedAsync()
        => SelectedItem is { } item ? RunOperationAsync("update", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task InstallItemAsync(SoftwareItemViewModel? item)
        => item is not null ? RunOperationAsync("install", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task UpdateItemAsync(SoftwareItemViewModel? item)
        => item is not null ? RunOperationAsync("update", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task UpdateAllAsync() => RunOperationAsync("update", [], force: false);

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task RetryFailedAsync() => RunOperationAsync("retry", [], force: false);

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task InstallRecommendedBundleAsync() => RunOperationAsync("install", ["dsh-recommended"], force: false);

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public async Task CancelRunAsync()
    {
        if (_activeRun is { } cts)
            await cts.CancelAsync().ConfigureAwait(false);
        if (_activeRunId is { } runId && _activeRunMachine is { } machine)
        {
            try
            {
                var host = await _hostResolver(machine, CancellationToken.None).ConfigureAwait(false);
                if (host.Supports(SoftwareProtocol.Capability))
                    await host.Software.CancelAsync(runId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
            }
        }
    }

    private bool CanQuery() => !IsLoading && !IsRunning && SelectedMachine is not null;
    private bool CanExplain() => !IsLoading && IsEnviraAvailable && SelectedItem is not null;
    private bool CanRunBatch() => !IsLoading && !IsRunning && IsSupportedPlatform && SelectedMachine is not null;
    private bool CanMutateSelected() => CanRunBatch() && SelectedItem is not null;

    private async Task LoadSnapshotAsync(bool refreshLatest)
    {
        if (SelectedMachine is not { } machine)
            return;
        Dispatch(() =>
        {
            IsLoading = true;
            StatusMessage = refreshLatest ? $"正在检查 {machine} 的软件更新…" : $"正在加载 {machine} 的软件状态…";
        });
        try
        {
            var host = await _hostResolver(machine, _lifetime.Token).ConfigureAwait(false);
            if (!host.Supports(SoftwareProtocol.Capability))
            {
                SetUnsupportedHost(machine);
                return;
            }
            var snapshot = await host.Software.StatusAsync(refreshLatest, _lifetime.Token).ConfigureAwait(false);
            Dispatch(() => ApplySnapshot(machine, snapshot));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Dispatch(() => StatusMessage = $"加载软件状态失败: {error.Message}");
        }
        finally
        {
            Dispatch(() => IsLoading = false);
        }
    }

    private void ApplySnapshot(string machine, RemoteSoftwareSnapshot snapshot)
    {
        IsSupportedPlatform = snapshot.PlatformSupported;
        IsEnviraAvailable = snapshot.Available;
        EnviraVersion = snapshot.Version;
        _allItems.Clear();
        _allItems.AddRange(snapshot.Items.Select(item => new SoftwareItemViewModel(item)));

        var previousCategory = SelectedCategory;
        List<string> categories = [CategoryAll, CategoryRecommended];
        foreach (var category in _allItems
            .Select(item => item.Category)
            .Where(cat => !string.IsNullOrWhiteSpace(cat))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(cat => cat, StringComparer.OrdinalIgnoreCase))
        {
            categories.Add(category);
        }
        Categories.Clear();
        foreach (var category in categories)
            Categories.Add(category);
        SelectedCategory = Categories.Contains(previousCategory) ? previousCategory : CategoryAll;

        ApplyFilter();
        StatusMessage = !snapshot.PlatformSupported
            ? $"{machine} 为 Windows 主机：请添加或切换到 WSL 机器以管理 Linux 开发工具。"
            : snapshot.Available
                ? $"{machine}: 共 {_allItems.Count} 项，已安装 {_allItems.Count(item => item.Present)} 项。"
                : $"{machine} 尚未初始化用户级软件管理器，可点击下方按钮自动下载配置。";
    }

    private void ApplyFilter()
    {
        var previousId = SelectedItem?.Id;
        var query = SearchText.Trim();
        var filtered = _allItems.Where(item =>
        {
            if (OnlyMissing && item.Present)
                return false;
            if (SelectedCategory == CategoryRecommended && !item.IsRecommended)
                return false;
            if (SelectedCategory != CategoryAll && SelectedCategory != CategoryRecommended
                && !string.Equals(item.Category, SelectedCategory, StringComparison.OrdinalIgnoreCase))
                return false;
            if (query.Length > 0
                && !item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !item.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !(item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;
            return true;
        }).ToList();

        Items.Clear();
        foreach (var item in filtered)
            Items.Add(item);
        SelectedItem = previousId is not null
            ? Items.FirstOrDefault(item => item.Id == previousId) ?? Items.FirstOrDefault()
            : Items.FirstOrDefault();
    }

    private async Task RunOperationAsync(string operation, IReadOnlyList<string> items, bool force)
    {
        if (SelectedMachine is not { } machine || IsRunning)
            return;
        var runId = Guid.NewGuid().ToString("N");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _activeRun = linked;
        _activeRunId = runId;
        _activeRunMachine = machine;

        Dispatch(() =>
        {
            IsRunning = true;
            LogLines.Clear();
            OnPropertyChanged(nameof(LogText));
            StatusMessage = $"正在规划 {operation}…";
        });

        try
        {
            var host = await _hostResolver(machine, linked.Token).ConfigureAwait(false);
            if (!host.Supports(SoftwareProtocol.Capability))
            {
                SetUnsupportedHost(machine);
                return;
            }
            var plan = await host.Software.PlanAsync(operation, items, linked.Token).ConfigureAwait(false);
            Dispatch(() => ActivePlan = plan);
            if (plan.NeedsSudo)
            {
                Dispatch(() => StatusMessage = "计划需要管理员权限（sudo），用户级管理已拒绝执行。");
                return;
            }
            if (plan.Units.Count == 0)
            {
                Dispatch(() => StatusMessage = "无需更改（所选项目已满足或被跳过）。");
                return;
            }

            Dispatch(() => StatusMessage = $"正在执行 {operation}（共 {plan.Units.Count} 项）…");
            var result = await host.Software.RunAsync(
                runId,
                operation,
                items,
                force,
                ev => AppendLog(FormatEventLine(ev)),
                linked.Token).ConfigureAwait(false);

            Dispatch(() => StatusMessage = result.Succeeded
                ? $"{operation} 完成：成功 {result.Ok}/{result.Total}。"
                : $"{operation} 结束：成功 {result.Ok}，失败 {result.Failed}。");

            await LoadSnapshotAsync(refreshLatest: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Dispatch(() => StatusMessage = "操作已取消。");
        }
        catch (Exception error)
        {
            AppendLog($"error: {error.Message}");
            Dispatch(() => StatusMessage = $"执行失败: {error.Message}");
        }
        finally
        {
            _activeRun = null;
            _activeRunId = null;
            _activeRunMachine = null;
            Dispatch(() => IsRunning = false);
        }
    }

    private void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        Dispatch(() =>
        {
            if (LogLines.Count >= MaxLogLines)
                LogLines.RemoveAt(0);
            LogLines.Add(line);
            OnPropertyChanged(nameof(LogText));
        });
    }

    private static string? FormatEventLine(RemoteSoftwareEvent ev) => ev.Event switch
    {
        "unit_started" => $"==> {ev.Action ?? "run"} {ev.Id} ({ev.Via ?? "-"}, {ev.Scope ?? "-"})",
        "step_log" => ev.Line,
        "unit_finished" => $"<== {ev.Id}: {ev.Outcome} ({ev.Version ?? ev.Error ?? "done"})",
        "error" => $"ERROR [{ev.Code}]: {ev.Message}",
        "finished" => $"Finished: {ev.Ok}/{ev.Total} ok",
        _ => ev.Message ?? ev.Line,
    };

    private void SetUnsupportedHost(string machine)
        => Dispatch(() =>
        {
            IsSupportedPlatform = false;
            IsEnviraAvailable = false;
            StatusMessage = $"{machine} 未启用软件管理能力（software.manage）。";
        });

    private void NotifyCommandStates()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        BootstrapEnviraCommand.NotifyCanExecuteChanged();
        ExplainSelectedCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
        UpdateSelectedCommand.NotifyCanExecuteChanged();
        InstallItemCommand.NotifyCanExecuteChanged();
        UpdateItemCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        RetryFailedCommand.NotifyCanExecuteChanged();
        InstallRecommendedBundleCommand.NotifyCanExecuteChanged();
        CancelRunCommand.NotifyCanExecuteChanged();
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(action);
        else
            action();
    }

    private static Func<string, CancellationToken, Task<IWorkspaceHost>> ResolveFromFleet(FleetWorkspace? fleet)
        => async (machine, ct) =>
        {
            var connection = fleet?.Find(machine)
                ?? throw new InvalidOperationException($"Machine \"{machine}\" is unavailable.");
            var lease = await connection.WaitConnectedAsync(ct).ConfigureAwait(false);
            return lease.Client;
        };

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
