using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Cleaner;
using Decluttr.Core.Formatting;
using Decluttr.Core.History;
using Decluttr.Core.Restore;

namespace Decluttr.App.ViewModels;

public sealed partial class CleanCategoryViewModel : ObservableObject
{
    /// <summary>How many paths the expanded list shows; the rest are counted.</summary>
    public const int PreviewLimit = 200;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(DetailText), nameof(FilesText), nameof(CanTick), nameof(HasFiles))]
    private CategoryScan? _scan;

    [ObservableProperty]
    private bool _isTicked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText))]
    private bool _isScanning = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string? _result;

    public bool HasResult => Result is not null;

    public CleanCategoryViewModel(CleanCategory category)
    {
        Category = category;
        _isTicked = category.TickedByDefault;
    }

    public CleanCategory Category { get; }

    public string Name => Category.Name;

    public string Description => Category.Description;

    public string Glyph => Category.Glyph;

    public string FoldersText => Category.Kind == CleanKind.RecycleBin
        ? "The Recycle Bin on every drive"
        : string.Join("\n", Category.Roots);

    public string SizeText => IsScanning ? "Checking…" : Scan is null ? "—" : ByteSize.Format(Scan.TotalBytes);

    public bool CanTick => Scan is { Blocked: null };

    public bool HasFiles => Scan is { Files.Count: > 0 };

    public string DetailText
    {
        get
        {
            if (Scan is null)
            {
                return string.Empty;
            }

            if (Scan.Blocked is string blocked)
            {
                return blocked;
            }

            string count = Category.Kind == CleanKind.RecycleBin
                ? (Scan.ItemCount == 1 ? "1 item" : $"{Scan.ItemCount:N0} items")
                : (Scan.Files.Count == 1 ? "1 file" : $"{Scan.Files.Count:N0} files");
            return Scan.TooRecent > 0 ? $"{count} · {Scan.TooRecent:N0} newer than 24 hours left alone" : count;
        }
    }

    public string FilesText
    {
        get
        {
            if (Scan is null || Scan.Files.Count == 0)
            {
                return string.Empty;
            }

            IEnumerable<string> lines = Scan.Files.Take(PreviewLimit).Select(f => $"{f.Path}  ({ByteSize.Format(f.Bytes)})");
            string more = Scan.Files.Count > PreviewLimit ? $"\n…and {Scan.Files.Count - PreviewLimit:N0} more in the folders above" : string.Empty;
            return string.Join("\n", lines) + more;
        }
    }

    /// <summary>Ticked, cleanable and with something to clean.</summary>
    public bool WillClean => IsTicked && CanTick && Scan is { } s && (s.Files.Count > 0 || s.ItemCount > 0);
}

/// <summary>
/// The Storage Cleaner page. Scanning only reads; nothing is deleted until the user ticks
/// categories, presses Clean and confirms.
/// </summary>
public sealed partial class CleanerViewModel : ObservableObject
{
    private readonly StorageCleaner _cleaner;
    private readonly HistoryStore _history;
    private readonly Dictionary<string, string> _lastResults = new(StringComparer.Ordinal);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClean), nameof(CanScan))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClean), nameof(CanScan))]
    private bool _isCleaning;

    [ObservableProperty]
    private string _cleaningText = string.Empty;

    [ObservableProperty]
    private string? _resultText;

    [ObservableProperty]
    private IReadOnlyList<CleanCategoryViewModel> _categories = [];

    public CleanerViewModel(StorageCleaner cleaner, HistoryStore history)
    {
        _cleaner = cleaner;
        _history = history;
    }

    public bool CanScan => !IsScanning && !IsCleaning;

    public bool CanClean => !IsScanning && !IsCleaning && Ticked().Count > 0;

    public string TotalText
    {
        get
        {
            List<CleanCategoryViewModel> ticked = Ticked();
            return ticked.Count == 0
                ? "Nothing ticked."
                : $"{ByteSize.Format(ticked.Sum(c => c.Scan!.TotalBytes))} ticked to clean, in {ticked.Count} categor{(ticked.Count == 1 ? "y" : "ies")}.";
        }
    }

    public List<CleanCategoryViewModel> Ticked() => Categories.Where(c => c.WillClean).ToList();

    /// <summary>Reads what each category would clean. Keeps the user's ticks across rescans.</summary>
    public async Task ScanAsync()
    {
        if (!CanScan)
        {
            return;
        }

        IsScanning = true;
        try
        {
            Dictionary<string, bool> ticks = Categories.ToDictionary(c => c.Category.Id, c => c.IsTicked);
            IReadOnlyList<CleanCategory> found = await Task.Run(_cleaner.Categories);
            var rows = found.Select(c =>
            {
                var vm = new CleanCategoryViewModel(c) { Result = _lastResults.GetValueOrDefault(c.Id) };
                if (ticks.TryGetValue(c.Id, out bool ticked))
                {
                    vm.IsTicked = ticked;
                }

                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(CleanCategoryViewModel.IsTicked))
                    {
                        Totals();
                    }
                };
                return vm;
            }).ToList();
            Categories = rows;
            Totals();

            foreach (CleanCategoryViewModel row in rows)
            {
                try
                {
                    row.Scan = await Task.Run(() => _cleaner.Scan(row.Category));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    row.Scan = new CategoryScan { Category = row.Category, Blocked = "Couldn't read it: " + ex.Message };
                }

                row.IsScanning = false;
                Totals();
            }
        }
        finally
        {
            IsScanning = false;
            Totals();
        }
    }

    /// <summary>Cleans exactly what's ticked. The page has already confirmed and handled the restore point.</summary>
    public async Task CleanAsync(RestorePointResult? restorePoint)
    {
        List<CleanCategoryViewModel> ticked = Ticked();
        if (ticked.Count == 0 || IsCleaning)
        {
            return;
        }

        IsCleaning = true;
        ResultText = null;
        try
        {
            var progress = new Progress<CleanCategory>(c => CleaningText = $"Cleaning {c.Name}…");
            IReadOnlyList<CleanResult> results = await _cleaner.CleanAsync(ticked.Select(t => t.Scan!).ToList(), progress);
            _lastResults.Clear();
            foreach (CleanResult result in results)
            {
                _lastResults[result.Category.Id] = result.Message;
            }

            try
            {
                _history.Append(HistoryEntry.FromCleaning(results, restorePoint, DateTimeOffset.Now));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Current.Log.Write("history", "Couldn't save the clean-up to History: " + ex.Message);
            }

            long freed = results.Sum(r => r.FreedBytes);
            int failed = results.Count(r => r.State == CleanState.Failed);
            ResultText = $"Freed {ByteSize.Format(freed)}." + (failed > 0 ? $" {failed} categor{(failed == 1 ? "y" : "ies")} couldn't be cleaned; see below." : string.Empty);
        }
        finally
        {
            IsCleaning = false;
            CleaningText = string.Empty;
        }

        await ScanAsync();
    }

    private void Totals()
    {
        OnPropertyChanged(nameof(TotalText));
        OnPropertyChanged(nameof(CanClean));
    }
}
