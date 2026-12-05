using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Decluttr.App.Services;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Restore;
using Decluttr.Core.Scanning;
using Decluttr.Core.Formatting;
using Decluttr.Core.History;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Sizing;
using Decluttr.Core.Uninstall;

namespace Decluttr.App.ViewModels;

public sealed record SourceOption(string Label, InstallSource? Source)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Apps page: runs the inventory (results appear as each source finishes), then searches,
/// filters and sorts them.
/// </summary>
public sealed partial class AppsViewModel : ObservableObject
{
    private readonly InventoryService _inventory;
    private readonly IconCache _icons;
    private readonly SizeService _sizes;
    private readonly ProtectionService _protection;
    private readonly UninstallPlanner _planner;
    private readonly HistoryStore _history;
    private readonly HashSet<string> _measuring = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sizeRequested = new(StringComparer.Ordinal);
    private List<AppItemViewModel> _all = [];
    private Dictionary<string, AppItemViewModel> _byId = new(StringComparer.Ordinal);
    private CancellationTokenSource? _scanCts;
    private IProgress<SizeUpdate>? _sizeProgress;
    private bool _forceSizes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList), nameof(ShowEmpty), nameof(ShowNoMatches), nameof(ShowError), nameof(IsBusy), nameof(CanRefresh))]
    private bool _isLoading;

    /// <summary>The list is showing, but some sources are still being scanned.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty), nameof(IsBusy), nameof(CanRefresh), nameof(ShowActivity), nameof(ActivityText))]
    private bool _isScanningMore;

    /// <summary>Items queued or being measured.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActivity), nameof(ActivityText))]
    private int _sizesRemaining;

    /// <summary>The small "still working" indicator in the toolbar.</summary>
    public bool ShowActivity => IsScanningMore || SizesRemaining > 0;

    public string ActivityText => IsScanningMore
        ? PendingText
        : SizesRemaining > 0 ? $"Measuring sizes… {SizesRemaining} left" : string.Empty;

    public bool IsBusy => IsLoading || IsScanningMore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivityText))]
    private string _pendingText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList), nameof(ShowEmpty), nameof(ShowNoMatches), nameof(ShowError))]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList), nameof(ShowEmpty), nameof(ShowNoMatches), nameof(SummaryText))]
    private IReadOnlyList<AppItemViewModel> _visibleItems = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<SourceOption> _sourceOptions = [new("All sources", null)];

    [ObservableProperty]
    private SourceOption? _selectedSource;

    [ObservableProperty]
    private int _sortIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortDirectionGlyph), nameof(SortDirectionToolTip))]
    private bool _sortDescending;

    /// <summary>Non-fatal problems, e.g. one source failed but others worked.</summary>
    [ObservableProperty]
    private string? _warningMessage;

    /// <summary>Items ticked for uninstalling.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ShowSelectionBar), nameof(SelectionText))]
    private int _selectedCount;

    public bool HasSelection => SelectedCount > 0;

    public bool ShowSelectionBar => HasSelection && !IsPanelOpen;

    public string SelectionText
    {
        get
        {
            List<AppItemViewModel> selected = SelectedItems();
            long known = selected.Sum(vm => vm.SizeBytes ?? 0);
            return $"{selected.Count} selected" + (known > 0 ? $" · about {ByteSize.Format(known)}" : string.Empty);
        }
    }

    public AppsViewModel(InventoryService inventory, IconCache icons, SizeService sizes, ProtectionService protection, UninstallPlanner planner, QueueViewModel queue, LeftoverReviewViewModel leftovers, HistoryStore history)
    {
        _inventory = inventory;
        _icons = icons;
        _sizes = sizes;
        _protection = protection;
        _planner = planner;
        _history = history;
        Queue = queue;
        Leftovers = leftovers;
        Leftovers.Closed += async (_, deleted) =>
        {
            if (deleted)
            {
                await EnsureLoadedAsync(force: true, remeasure: false);
            }
        };
        Leftovers.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LeftoverReviewViewModel.IsVisible) or nameof(LeftoverReviewViewModel.IsDeleting))
            {
                OnPanelChanged();
            }
        };
        Queue.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(QueueViewModel.IsVisible) or nameof(QueueViewModel.IsRunning))
            {
                OnPanelChanged();
            }
        };


        // The list can also change from Settings; keep the shields in step. Changes come from the UI thread.
        _protection.UserList.Changed += (_, _) => RefreshProtection();
        _selectedSource = _sourceOptions[0];
    }

    public IReadOnlyList<string> SortOptions { get; } = ["Name", "Size", "Install date"];

    public bool HasScanned { get; private set; }

    /// <summary>Every scanned item, whatever the search and filter. Read-only; used by the dashboard.</summary>
    public IReadOnlyList<AppItemViewModel> AllItems => _all;

    /// <summary>Clears the filters and searches for one app, so it's the one shown on the Apps page.</summary>
    public void Show(string id)
    {
        if (_byId.TryGetValue(id, out AppItemViewModel? vm))
        {
            SelectedSource = SourceOptions.FirstOrDefault();
            SearchText = vm.Name;
        }
    }

    /// <summary>The uninstall progress panel, shown in place of the list while it's open.</summary>
    public QueueViewModel Queue { get; }

    /// <summary>Finds and deletes leftovers, shown in place of the list while it's open.</summary>
    public LeftoverReviewViewModel Leftovers { get; }

    /// <summary>The queue or the leftovers review is showing in place of the list.</summary>
    public bool IsPanelOpen => Queue.IsVisible || Leftovers.IsVisible;

    public bool ShowList => !IsPanelOpen && !IsLoading && ErrorMessage is null && VisibleItems.Count > 0;

    public bool CanRefresh => !IsBusy && !Queue.IsRunning && !Leftovers.IsDeleting;

    private void OnPanelChanged()
    {
        OnPropertyChanged(nameof(IsPanelOpen));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(ShowNoMatches));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(ShowSelectionBar));
    }

    public bool ShowEmpty => !IsPanelOpen && !IsLoading && !IsScanningMore && ErrorMessage is null && _all.Count == 0;

    public bool ShowNoMatches => !IsPanelOpen && !IsLoading && ErrorMessage is null && _all.Count > 0 && VisibleItems.Count == 0;

    public bool ShowError => !IsLoading && ErrorMessage is not null;

    public string SummaryText => _all.Count == 0
        ? "Everything installed on this PC, with how much space it really uses."
        : VisibleItems.Count == _all.Count
            ? $"{_all.Count} items installed"
            : $"Showing {VisibleItems.Count} of {_all.Count} items";

    public string SortDirectionGlyph => SortDescending ? "" : "";

    public string SortDirectionToolTip => SortDescending ? "Descending" : "Ascending";

    /// <summary>Scans once; later calls do nothing unless <paramref name="force"/> is set.</summary>
    /// <param name="remeasure">Measure sizes again rather than reusing recent ones. Defaults to <paramref name="force"/>.</param>
    public async Task EnsureLoadedAsync(bool force = false, bool? remeasure = null)
    {
        if (IsLoading || IsScanningMore || (HasScanned && !force))
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        CancellationToken token = _scanCts.Token;

        IsLoading = true;
        ErrorMessage = null;
        WarningMessage = null;

        // Re-measure everything on Refresh; on the first scan, recent cached sizes are reused.
        _forceSizes = (remeasure ?? force) && HasScanned;
        _sizeRequested.Clear();
        _measuring.Clear();
        SizesRemaining = 0;
        _sizeProgress = new Progress<SizeUpdate>(update =>
        {
            if (!token.IsCancellationRequested)
            {
                OnSizeUpdate(update);
            }
        });

        // Progress<T> was created on the UI thread, so snapshots arrive on the UI thread.
        var progress = new Progress<InventorySnapshot>(snapshot =>
        {
            if (!token.IsCancellationRequested)
            {
                Apply(snapshot, token);
            }
        });

        try
        {
            InventorySnapshot final = await _inventory.ScanAsync(progress, token);
            if (final.Items.Count == 0 && final.Failures.Count > 0)
            {
                ErrorMessage = "Decluttr couldn't read the list of installed apps. "
                    + string.Join(" ", final.Failures.Select(f => $"{f.Scanner}: {f.Message}"));
            }

            HasScanned = true;
        }
        catch (OperationCanceledException)
        {
            // A newer scan replaced this one.
        }
        finally
        {
            IsLoading = false;
            IsScanningMore = false;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => EnsureLoadedAsync(force: true);

    [RelayCommand]
    private void ToggleSortDirection() => SortDescending = !SortDescending;

    partial void OnSearchTextChanged(string value) => ApplyQuery();

    partial void OnSelectedSourceChanged(SourceOption? value) => ApplyQuery();

    partial void OnSortIndexChanged(int value)
    {
        // Biggest and newest first are the useful defaults; A to Z for names.
        SortDescending = value != 0;
        ApplyQuery();
    }

    partial void OnSortDescendingChanged(bool value) => ApplyQuery();

    private void Apply(InventorySnapshot snapshot, CancellationToken token)
    {
        // Reuse row view models across snapshots so loaded icons stay put.
        var existing = _all.ToDictionary(vm => vm.Item.Id);
        var next = new List<AppItemViewModel>(snapshot.Items.Count);
        var added = new List<AppItemViewModel>();

        foreach (InstalledItem item in snapshot.Items)
        {
            if (existing.TryGetValue(item.Id, out AppItemViewModel? vm))
            {
                vm.Update(item);
            }
            else
            {
                vm = new AppItemViewModel(item);
                vm.PropertyChanged += Row_PropertyChanged;
                added.Add(vm);
            }

            vm.Protection = _protection.Check(vm.Item);
            vm.Uninstall = _planner.Plan(vm.Item);
            next.Add(vm);
        }

        var kept = next.ToHashSet();
        foreach (AppItemViewModel gone in _all.Where(vm => !kept.Contains(vm)))
        {
            gone.PropertyChanged -= Row_PropertyChanged;
            gone.IsSelected = false;
        }

        _all = next;
        _byId = next.ToDictionary(vm => vm.Item.Id, StringComparer.Ordinal);
        UpdateSelection();
        WarningMessage = snapshot.Failures.Count > 0
            ? "Some items may be missing. " + string.Join(" ", snapshot.Failures.Select(f => $"{f.Scanner}: {f.Message}"))
            : null;

        if (_all.Count > 0 || snapshot.IsComplete)
        {
            IsLoading = false;
        }

        IsScanningMore = !snapshot.IsComplete;
        PendingText = snapshot.Pending.Count > 0 ? "Still checking " + string.Join(", ", snapshot.Pending) + "…" : string.Empty;

        UpdateSourceOptions();
        ApplyQuery();
        _ = LoadIconsAsync(added, token);

        // Measure items this scan hasn't asked about yet (all of them on the first snapshot).
        List<InstalledItem> toMeasure = snapshot.Items.Where(i => _sizeRequested.Add(i.Id)).ToList();
        if (toMeasure.Count > 0)
        {
            _ = MeasureSizesAsync(toMeasure, snapshot.Items, token);
        }
    }

    private async Task MeasureSizesAsync(IReadOnlyList<InstalledItem> items, IReadOnlyList<InstalledItem> all, CancellationToken token)
    {
        try
        {
            await _sizes.MeasureAsync(items, all, _forceSizes, _sizeProgress, token);
        }
        catch (OperationCanceledException)
        {
            // A newer scan replaced this one.
        }
        catch (Exception ex)
        {
            WarningMessage = "Decluttr couldn't measure some sizes. " + ex.Message;
        }
    }

    private void OnSizeUpdate(SizeUpdate update)
    {
        if (!_byId.TryGetValue(update.ItemId, out AppItemViewModel? vm))
        {
            return;
        }

        switch (update.State)
        {
            case SizeState.Queued:
                vm.Measured = update.Size ?? vm.Measured;
                vm.IsMeasuring = true;
                _measuring.Add(update.ItemId);
                break;
            case SizeState.Measured:
                vm.Measured = update.Size;
                vm.IsMeasuring = false;
                _measuring.Remove(update.ItemId);
                break;
            case SizeState.NotMeasurable:
                vm.MissingFolder = update.MissingFolder;
                vm.IsMeasuring = false;
                _measuring.Remove(update.ItemId);
                break;
        }

        SizesRemaining = _measuring.Count;

        // When sorted by size, re-sort once things settle rather than on every result,
        // so the list doesn't jump while you read it.
        if (SortIndex == 1 && SizesRemaining == 0 && !_resortQueued)
        {
            _resortQueued = true;
            _ = ResortSoonAsync();
        }
    }

    private bool _resortQueued;

    private async Task ResortSoonAsync()
    {
        await Task.Delay(300); // Lets a burst of cached results arrive first.
        _resortQueued = false;
        ApplyQuery();
    }

    /// <summary>Protects the item, or removes the user's protection. Built-in protection can't be removed.</summary>
    public void ToggleProtection(AppItemViewModel vm)
    {
        if (vm.Protection?.Kind == ProtectionKind.BuiltIn)
        {
            return;
        }

        try
        {
            if (vm.Protection is null)
            {
                _protection.UserList.Add(vm.Item);
                App.Current.Log.Write("protection", $"Protected: {vm.Item.Name} ({vm.Item.Id})");
            }
            else
            {
                _protection.UserList.Remove(vm.Item);
                App.Current.Log.Write("protection", $"Removed protection: {vm.Item.Name} ({vm.Item.Id})");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WarningMessage = "Decluttr couldn't save the protected list. " + ex.Message;
        }
    }

    private void RefreshProtection()
    {
        foreach (AppItemViewModel vm in _all)
        {
            vm.Protection = _protection.Check(vm.Item);
            vm.Uninstall = _planner.Plan(vm.Item); // Protecting an item unticks it.
        }
    }

    private void Row_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppItemViewModel.IsSelected))
        {
            UpdateSelection();
        }
        else if (e.PropertyName is nameof(AppItemViewModel.SizeBytes) && sender is AppItemViewModel { IsSelected: true })
        {
            OnPropertyChanged(nameof(SelectionText));
        }
    }

    private void UpdateSelection()
    {
        SelectedCount = _all.Count(vm => vm.IsSelected);
        OnPropertyChanged(nameof(SelectionText));
    }

    /// <summary>Ticked items, in list order.</summary>
    public List<AppItemViewModel> SelectedItems() => _all.Where(vm => vm.IsSelected).ToList();

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (AppItemViewModel vm in _all)
        {
            vm.IsSelected = false;
        }
    }

    /// <summary>
    /// Plans each ticked item again (things may have changed since it was ticked) and returns what
    /// can run, plus the names of any that no longer can.
    /// </summary>
    public (List<QueueRowViewModel> Rows, List<string> Dropped) PrepareUninstall()
    {
        var rows = new List<QueueRowViewModel>();
        var dropped = new List<string>();
        foreach (AppItemViewModel vm in SelectedItems())
        {
            vm.Uninstall = _planner.Plan(vm.Item, forConfirmation: true);
            if (vm.Uninstall.Plan is { } plan)
            {
                rows.Add(new QueueRowViewModel(plan, vm.Icon));
            }
            else
            {
                dropped.Add($"{vm.Name}: {vm.Uninstall.NotPossibleReason}");
            }
        }

        return (rows, dropped);
    }

    /// <summary>Opens the review for what the finished queue removed.</summary>
    public async Task ReviewLeftoversAfterQueueAsync()
    {
        List<InstalledItem> removed = Queue.RemovedItems();
        if (removed.Count == 0 || Queue.IsRunning)
        {
            return;
        }

        Queue.CloseCommand.Execute(null);
        await Leftovers.OpenAsync(removed.Select(i => new LeftoverTarget(i, LeftoverSearch.AfterUninstall)).ToList(), InstalledNow());
    }

    /// <summary>What the right-click menu can offer for leftovers, or null.</summary>
    public LeftoverSearch? LeftoverSearchFor(AppItemViewModel vm)
    {
        if (vm.Protection is not null)
        {
            return null; // Protected means never removed, leftovers included.
        }

        if (vm.Item.Source == InstallSource.Path)
        {
            return LeftoverSearch.PathProgram;
        }

        return vm.Item.Source == InstallSource.Win32 && vm.MissingFolder is not null ? LeftoverSearch.OrphanedEntry : null;
    }

    /// <summary>Opens the review for one PATH program or orphaned entry.</summary>
    public async Task ReviewLeftoversForAsync(AppItemViewModel vm)
    {
        if (IsPanelOpen || LeftoverSearchFor(vm) is not LeftoverSearch search)
        {
            return;
        }

        await Leftovers.OpenAsync([new LeftoverTarget(vm.Item, search)], InstalledNow());
    }

    private List<InstalledItem> InstalledNow() => _all.Select(vm => vm.Item).ToList();

    /// <summary>Runs the confirmed rows, then scans again so the list shows what's really left.</summary>
    /// <param name="restorePoint">The restore point made beforehand, or null if they're turned off.</param>
    public async Task UninstallAsync(List<QueueRowViewModel> rows, RestorePointResult? restorePoint)
    {
        // Sizes as measured before removal, for History (the rescan afterwards drops removed rows).
        var sizes = rows.ToDictionary(r => r.Plan.Item.Id, r => _byId.TryGetValue(r.Plan.Item.Id, out AppItemViewModel? vm) ? vm.SizeBytes : null, StringComparer.Ordinal);
        ClearSelection();
        try
        {
            IReadOnlyList<QueueResult> results = await Queue.RunAsync(rows);
            if (!_history.Append(HistoryEntry.FromQueue(results, id => sizes.GetValueOrDefault(id), restorePoint, DateTimeOffset.Now)))
            {
                WarningMessage = "Decluttr couldn't save this to History. The log has the details.";
            }
        }
        catch (Exception ex)
        {
            WarningMessage = "The uninstall queue stopped unexpectedly. " + ex.Message;
        }

        // Sizes of what's left haven't changed, so reuse them.
        await EnsureLoadedAsync(force: true, remeasure: false);
    }

    private void ApplyQuery()
    {
        var sortKey = SortIndex switch
        {
            1 => AppSortKey.Size,
            2 => AppSortKey.InstallDate,
            _ => AppSortKey.Name,
        };

        VisibleItems = InstalledItemQuery.Apply(
            _all, vm => vm.Item, SearchText, SelectedSource?.Source, sortKey, SortDescending, vm => vm.SizeBytes);
    }

    private void UpdateSourceOptions()
    {
        InstallSource? current = SelectedSource?.Source;
        var options = new List<SourceOption> { new("All sources", null) };
        options.AddRange(_all
            .Select(vm => vm.Item.Source)
            .Distinct()
            .Order()
            .Select(s => new SourceOption(s.DisplayName(), s)));

        if (options.Select(o => o.Source).SequenceEqual(SourceOptions.Select(o => o.Source)))
        {
            return; // Unchanged; don't disturb the ComboBox.
        }

        SourceOptions = options;
        SelectedSource = options.FirstOrDefault(o => o.Source == current) ?? options[0];
    }

    private async Task LoadIconsAsync(IReadOnlyList<AppItemViewModel> items, CancellationToken token)
    {
        IEnumerable<Task> loads = items
            .Where(vm => vm.Item.IconPath is not null)
            .Select(vm => _icons.LoadAsync(vm.Item.IconPath, vm.Item.IconIndex, icon => vm.Icon = icon, token));

        try
        {
            await Task.WhenAll(loads);
        }
        catch (Exception)
        {
            // Icons are cosmetic; a failure just leaves the default icon.
        }
    }
}
