using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Decluttr.App.Services;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning;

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
    private List<AppItemViewModel> _all = [];
    private CancellationTokenSource? _scanCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList), nameof(ShowEmpty), nameof(ShowNoMatches), nameof(ShowError), nameof(IsBusy))]
    private bool _isLoading;

    /// <summary>The list is showing, but some sources are still being scanned.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty), nameof(IsBusy))]
    private bool _isScanningMore;

    public bool IsBusy => IsLoading || IsScanningMore;

    [ObservableProperty]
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

    public AppsViewModel(InventoryService inventory, IconCache icons)
    {
        _inventory = inventory;
        _icons = icons;
        _selectedSource = _sourceOptions[0];
    }

    public IReadOnlyList<string> SortOptions { get; } = ["Name", "Size", "Install date"];

    public bool HasScanned { get; private set; }

    public bool ShowList => !IsLoading && ErrorMessage is null && VisibleItems.Count > 0;

    public bool ShowEmpty => !IsLoading && !IsScanningMore && ErrorMessage is null && _all.Count == 0;

    public bool ShowNoMatches => !IsLoading && ErrorMessage is null && _all.Count > 0 && VisibleItems.Count == 0;

    public bool ShowError => !IsLoading && ErrorMessage is not null;

    public string SummaryText => _all.Count == 0
        ? "Everything installed on this PC, with how much space it really uses."
        : VisibleItems.Count == _all.Count
            ? $"{_all.Count} items installed"
            : $"Showing {VisibleItems.Count} of {_all.Count} items";

    public string SortDirectionGlyph => SortDescending ? "" : "";

    public string SortDirectionToolTip => SortDescending ? "Descending" : "Ascending";

    /// <summary>Scans once; later calls do nothing unless <paramref name="force"/> is set.</summary>
    public async Task EnsureLoadedAsync(bool force = false)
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
                added.Add(vm);
            }

            next.Add(vm);
        }

        _all = next;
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
