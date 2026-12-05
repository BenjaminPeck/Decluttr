using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Dashboard;
using Decluttr.Core.Formatting;
using Decluttr.Core.History;
using Microsoft.UI.Dispatching;

namespace Decluttr.App.ViewModels;

public sealed record DriveViewModel(DriveSpace Drive)
{
    public string Title => Drive.Label is null ? $"Local Disk ({Drive.Name})" : $"{Drive.Label} ({Drive.Name})";

    public double UsedPercent => Drive.UsedFraction * 100;

    public string Detail => $"{ByteSize.Format(Drive.FreeBytes)} free of {ByteSize.Format(Drive.TotalBytes)}";

    /// <summary>Under 10% free shows as a warning.</summary>
    public bool IsLow => Drive.TotalBytes > 0 && Drive.FreeBytes < Drive.TotalBytes / 10;
}

public sealed record BigAppViewModel(BigApp App, long Largest)
{
    public string Name => App.Name;

    public string Size => ByteSize.Format(App.Bytes);

    public double Percent => Largest <= 0 ? 0 : App.Bytes * 100.0 / Largest;
}

/// <summary>
/// The Home page: a read-only overview built from the Apps scan, History and the drives.
/// Nothing here deletes anything; every action takes you to the page where it happens.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly AppsViewModel _apps;
    private readonly HistoryStore _history;
    private readonly IDriveSource _drives;
    private readonly DispatcherQueue _dispatcher;
    private bool _refreshQueued;
    private IReadOnlyList<HistoryEntry>? _entries; // Re-read only when History changes, not on every size update.

    [ObservableProperty]
    private IReadOnlyList<DriveViewModel> _drivesList = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppsCountText), nameof(AppsBreakdownText), nameof(AppsSizeText), nameof(HasBiggest),
        nameof(FreedText), nameof(FreedDetailText), nameof(HasRecent), nameof(NoRecent), nameof(RestorePointText))]
    private DashboardSummary _summary = DashboardSummary.Build([], []);

    [ObservableProperty]
    private IReadOnlyList<BigAppViewModel> _biggest = [];

    [ObservableProperty]
    private IReadOnlyList<HistoryEntryViewModel> _recent = [];

    public DashboardViewModel(AppsViewModel apps, HistoryStore history, IDriveSource drives)
    {
        _apps = apps;
        _history = history;
        _drives = drives;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _apps.PropertyChanged += Apps_PropertyChanged;
        _history.Changed += History_Changed;
    }

    public bool IsScanning => _apps.IsBusy;

    public bool IsMeasuring => !_apps.IsBusy && _apps.SizesRemaining > 0;

    public string AppsCountText => !_apps.HasScanned && Summary.TotalApps == 0
        ? (_apps.IsBusy ? "Scanning…" : "Not scanned yet")
        : Summary.TotalApps.ToString("N0", CultureInfo.CurrentCulture);

    public string AppsBreakdownText => Summary.TotalApps == 0
        ? "Scan to see what's installed."
        : string.Join(" · ", new[]
        {
            Part(Summary.DesktopApps, "desktop app"),
            Part(Summary.StoreApps, "Store app"),
            Part(Summary.PackageTools, "package tool"),
            Part(Summary.OtherApps, "loose program"),
        }.Where(s => s.Length > 0));

    public string AppsSizeText => Summary.SizesKnown == 0
        ? (IsMeasuring ? "Measuring sizes…" : string.Empty)
        : $"{ByteSize.Format(Summary.KnownSizeBytes)} in total"
            + (_apps.SizesRemaining > 0 ? $" so far ({_apps.SizesRemaining} still being measured)" : string.Empty);

    public bool HasBiggest => Summary.Biggest.Count > 0;

    public string FreedText => ByteSize.Format(Summary.FreedBytes);

    public string FreedDetailText => Summary.ItemsRemoved == 0
        ? "Nothing removed yet."
        : $"{Summary.ItemsRemoved:N0} item{(Summary.ItemsRemoved == 1 ? string.Empty : "s")} removed across {Summary_RunCount()}.";

    public bool HasRecent => Recent.Count > 0;

    public bool NoRecent => Recent.Count == 0;

    public string RestorePointText
    {
        get
        {
            string setting = App.Current.Settings.CreateRestorePointBeforeRemoval
                ? "Made before every removal."
                : "Turned off in Settings, so none are made before removals.";
            return Summary.LastRestorePoint is { } point
                ? $"Last: {point.Description}, {point.Time.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture)}. {setting}"
                : "None made by Decluttr yet. " + setting;
        }
    }

    private int _runCount;

    private string Summary_RunCount() => _runCount == 1 ? "1 run" : $"{_runCount:N0} runs";

    /// <summary>Reads History and the drives (drives off the UI thread) and recomputes everything.</summary>
    public async Task LoadAsync()
    {
        _entries = null;
        Refresh();
        try
        {
            IReadOnlyList<DriveSpace> drives = await Task.Run(_drives.FixedDrives);
            DrivesList = drives.Select(d => new DriveViewModel(d)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DrivesList = [];
        }
    }

    public void Refresh()
    {
        _refreshQueued = false;
        IReadOnlyList<HistoryEntry> entries = _entries ??= LoadHistory();

        _runCount = entries.Count;
        DashboardSummary summary = DashboardSummary.Build(
            _apps.AllItems.Select(vm => new SizedApp(vm.Item, vm.SizeBytes)),
            entries);

        long largest = summary.Biggest.Count > 0 ? summary.Biggest[0].Bytes : 0;
        Biggest = summary.Biggest.Select(b => new BigAppViewModel(b, largest)).ToList();
        Recent = summary.Recent.Select(e => new HistoryEntryViewModel(e)).ToList();
        Summary = summary;
        OnPropertyChanged(nameof(IsScanning));
        OnPropertyChanged(nameof(IsMeasuring));
    }

    public void Dispose()
    {
        _apps.PropertyChanged -= Apps_PropertyChanged;
        _history.Changed -= History_Changed;
    }

    private IReadOnlyList<HistoryEntry> LoadHistory()
    {
        try
        {
            return _history.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Part(int count, string noun) => count switch
    {
        0 => string.Empty,
        1 => "1 " + noun,
        _ => $"{count:N0} {noun}s",
    };

    private void Apps_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppsViewModel.VisibleItems) or nameof(AppsViewModel.SizesRemaining)
            or nameof(AppsViewModel.IsLoading) or nameof(AppsViewModel.IsScanningMore))
        {
            QueueRefresh();
        }
    }

    private void History_Changed(object? sender, EventArgs e)
    {
        _dispatcher.TryEnqueue(() =>
        {
            _entries = null;
            QueueRefresh();
        });
    }

    /// <summary>Size updates arrive one app at a time, so several are folded into one refresh.</summary>
    private void QueueRefresh()
    {
        if (_refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Refresh);
    }
}
