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

/// <summary>The Apps page: scans every source, then searches, filters and sorts the results.</summary>
public sealed partial class AppsViewModel : ObservableObject
{
    private readonly IReadOnlyList<IAppScanner> _scanners;
    private readonly IconCache _icons;
    private List<AppItemViewModel> _all = [];
    private CancellationTokenSource? _scanCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList), nameof(ShowEmpty), nameof(ShowNoMatches), nameof(ShowError))]
    private bool _isLoading;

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

    /// <summary>Non-fatal problems, e.g. one scanner failed but others worked.</summary>
    [ObservableProperty]
    private string? _warningMessage;

    public AppsViewModel(IReadOnlyList<IAppScanner> scanners, IconCache icons)
    {
        _scanners = scanners;
        _icons = icons;
        _selectedSource = _sourceOptions[0];
    }

    public IReadOnlyList<string> SortOptions { get; } = ["Name", "Size", "Install date"];

    public bool HasScanned { get; private set; }

    public bool ShowList => !IsLoading && ErrorMessage is null && VisibleItems.Count > 0;

    public bool ShowEmpty => !IsLoading && ErrorMessage is null && _all.Count == 0;

    public bool ShowNoMatches => !IsLoading && ErrorMessage is null && _all.Count > 0 && VisibleItems.Count == 0;

    public bool ShowError => !IsLoading && ErrorMessage is not null;

    public string SummaryText => _all.Count == 0
        ? "Everything installed on this PC, with how much space it really uses."
        : VisibleItems.Count == _all.Count
            ? $"{_all.Count} apps installed"
            : $"Showing {VisibleItems.Count} of {_all.Count} apps";

    public string SortDirectionGlyph => SortDescending ? "" : "";

    public string SortDirectionToolTip => SortDescending ? "Descending" : "Ascending";

    /// <summary>Scans once; later calls do nothing unless <paramref name="force"/> is set.</summary>
    public async Task EnsureLoadedAsync(bool force = false)
    {
        if (IsLoading || (HasScanned && !force))
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        CancellationToken token = _scanCts.Token;

        IsLoading = true;
        ErrorMessage = null;
        WarningMessage = null;

        try
        {
            var items = new List<InstalledItem>();
            var failures = new List<string>();

            foreach (IAppScanner scanner in _scanners)
            {
                try
                {
                    items.AddRange(await scanner.ScanAsync(token));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add($"{scanner.Name}: {ex.Message}");
                }
            }

            if (failures.Count == _scanners.Count && _scanners.Count > 0)
            {
                ErrorMessage = "Decluttr couldn't read the list of installed apps. " + string.Join(" ", failures);
                return;
            }

            WarningMessage = failures.Count > 0 ? "Some apps may be missing. " + string.Join(" ", failures) : null;

            _all = items.Select(i => new AppItemViewModel(i)).ToList();
            HasScanned = true;
            UpdateSourceOptions();
            ApplyQuery();
            _ = LoadIconsAsync(_all, token);
        }
        catch (OperationCanceledException)
        {
            // A newer scan replaced this one.
        }
        finally
        {
            IsLoading = false;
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
