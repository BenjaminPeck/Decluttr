using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Formatting;
using Decluttr.Core.History;

namespace Decluttr.App.ViewModels;

public sealed record HistoryItemViewModel(HistoryItem Item)
{
    public string Name => Item.Name;

    public string Details => string.Join(" · ", new[] { Item.Detail, Item.Bytes is long b ? ByteSize.Format(b) : null }.Where(s => !string.IsNullOrEmpty(s)));

    public string Outcome => Item.Outcome;

    public string Glyph => Item.Succeeded ? "" : "";
}

public sealed record HistoryEntryViewModel(HistoryEntry Entry)
{
    public string Title => Entry.Title;

    public string When => Entry.Time.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);

    public string FreedText => Entry.FreedBytes > 0
        ? (Entry.FreedIsEstimate ? "about " : string.Empty) + ByteSize.Format(Entry.FreedBytes)
        : string.Empty;

    public string Summary
    {
        get
        {
            int ok = Entry.Items.Count(i => i.Succeeded);
            int problems = Entry.Items.Count - ok;
            return When + (problems > 0 ? $" · {problems} need{(problems == 1 ? "s" : string.Empty)} attention" : string.Empty);
        }
    }

    public string RestorePointText => Entry.RestorePoint ?? "No restore point (turned off in Settings).";

    public bool HasRestorePoint => Entry.RestorePoint is not null && !Entry.RestorePoint.StartsWith("No restore point", StringComparison.Ordinal);

    public string Glyph => Entry.Kind switch { HistoryKind.Uninstall => "\uE74D", HistoryKind.Cleaner => "\uEA99", _ => "\uE8B7" };

    public IReadOnlyList<HistoryItemViewModel> Items { get; } = Entry.Items.Select(i => new HistoryItemViewModel(i)).ToList();
}

public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly HistoryStore _store;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEntries), nameof(IsEmpty), nameof(TotalText))]
    private IReadOnlyList<HistoryEntryViewModel> _entries = [];

    [ObservableProperty]
    private string? _warning;

    public HistoryViewModel(HistoryStore store)
    {
        _store = store;
    }

    public bool HasEntries => Entries.Count > 0;

    public bool IsEmpty => Entries.Count == 0;

    public string TotalText
    {
        get
        {
            long freed = Entries.Sum(e => e.Entry.FreedBytes);
            string runs = Entries.Count == 1 ? "1 run" : $"{Entries.Count} runs";
            return freed > 0 ? $"About {ByteSize.Format(freed)} freed across {runs}." : $"{runs}.";
        }
    }

    public void Load()
    {
        Entries = _store.Load().Select(e => new HistoryEntryViewModel(e)).ToList();
        Warning = _store.SkippedLines > 0
            ? $"{_store.SkippedLines} damaged record(s) in the history file couldn't be read and are left out."
            : null;
    }

    public void Clear()
    {
        try
        {
            _store.Clear();
            App.Current.Log.Write("history", "History cleared.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warning = "Decluttr couldn't clear the history. " + ex.Message;
        }

        Load();
    }
}
