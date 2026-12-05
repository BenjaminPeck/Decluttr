using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Models;
using Decluttr.Core.Restore;
using Decluttr.Core.Uninstall;

namespace Decluttr.Core.History;

public enum HistoryKind
{
    Uninstall,
    Leftovers,
    Cleaner,
}

/// <summary>One thing in a run: an app uninstalled, or a leftover deleted.</summary>
public sealed record HistoryItem
{
    public required string Name { get; init; }

    /// <summary>e.g. the source ("Win32") or the item a leftover belonged to.</summary>
    public string? Detail { get; init; }

    /// <summary>What happened, in words ("Removed.", "Deleted. Backed up to …").</summary>
    public required string Outcome { get; init; }

    public required bool Succeeded { get; init; }

    /// <summary>Space freed, or (for an uninstall) its measured size beforehand.</summary>
    public long? Bytes { get; init; }
}

/// <summary>One uninstall run or one leftover clean-up.</summary>
public sealed record HistoryEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DateTimeOffset Time { get; init; }

    public required HistoryKind Kind { get; init; }

    public required string Title { get; init; }

    /// <summary>The restore point that covers this run, in words; null if none was made.</summary>
    public string? RestorePoint { get; init; }

    public required IReadOnlyList<HistoryItem> Items { get; init; }

    /// <summary>For uninstalls this is the measured size of what was removed, so it's approximate.</summary>
    public long FreedBytes { get; init; }

    public bool FreedIsEstimate { get; init; }

    public static HistoryEntry FromQueue(IReadOnlyList<QueueResult> results, Func<string, long?> sizeOf, RestorePointResult? restorePoint, DateTimeOffset time)
    {
        List<HistoryItem> items = results.Select(r => new HistoryItem
        {
            Name = r.Item.Name,
            Detail = r.Item.Source.DisplayName(),
            Outcome = r.Message,
            Succeeded = r.State == QueueItemState.Removed,
            Bytes = r.State == QueueItemState.Removed ? sizeOf(r.Item.Id) : null,
        }).ToList();

        int removed = items.Count(i => i.Succeeded);
        return new HistoryEntry
        {
            Time = time,
            Kind = HistoryKind.Uninstall,
            Title = removed == results.Count
                ? $"Uninstalled {Count(removed, "app")}"
                : $"Uninstalled {removed} of {Count(results.Count, "app")}",
            RestorePoint = Describe(restorePoint),
            Items = items,
            FreedBytes = items.Sum(i => i.Bytes ?? 0),
            FreedIsEstimate = true,
        };
    }

    public static HistoryEntry FromRemoval(IReadOnlyList<RemovalResult> results, RestorePointResult? restorePoint, DateTimeOffset time)
    {
        List<HistoryItem> items = results.Select(r => new HistoryItem
        {
            Name = r.Leftover.Path,
            Detail = r.Leftover.ItemName,
            Outcome = r.Message,
            Succeeded = r.State is RemovalState.Deleted or RemovalState.AlreadyGone or RemovalState.Finishing,
            Bytes = r.FreedBytes > 0 ? r.FreedBytes : null,
        }).ToList();

        string[] apps = results.Select(r => r.Leftover.ItemName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new HistoryEntry
        {
            Time = time,
            Kind = HistoryKind.Leftovers,
            Title = apps.Length == 1 ? $"Cleaned up leftovers of {apps[0]}" : $"Cleaned up leftovers of {apps.Length} apps",
            RestorePoint = Describe(restorePoint),
            Items = items,
            FreedBytes = results.Sum(r => r.FreedBytes),
        };
    }

    public static HistoryEntry FromCleaning(IReadOnlyList<Cleaner.CleanResult> results, RestorePointResult? restorePoint, DateTimeOffset time)
    {
        List<HistoryItem> items = results.Select(r => new HistoryItem
        {
            Name = r.Category.Name,
            Outcome = r.Message,
            Succeeded = r.State is not Cleaner.CleanState.Failed,
            Bytes = r.FreedBytes > 0 ? r.FreedBytes : null,
        }).ToList();

        return new HistoryEntry
        {
            Time = time,
            Kind = HistoryKind.Cleaner,
            Title = results.Count == 1 ? $"Cleaned {results[0].Category.Name}" : $"Cleaned {results.Count} kinds of junk",
            RestorePoint = Describe(restorePoint),
            Items = items,
            FreedBytes = results.Sum(r => r.FreedBytes),
        };
    }

    private static string? Describe(RestorePointResult? result) => result switch
    {
        null => null,
        { IsCovered: true } => result.Message,
        _ => "No restore point: " + result.Message,
    };

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
}

/// <summary>
/// Saves each run as one JSON line in <c>%LocalAppData%\Decluttr\history.jsonl</c>. Appending
/// never rewrites earlier runs, and a damaged line is skipped rather than losing the rest.
/// Records stay until the user clears them.
/// </summary>
public sealed class HistoryStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IFileSystem _fileSystem;
    private readonly string _file;
    private readonly object _lock = new();

    public HistoryStore(IFileSystem fileSystem, string file)
    {
        _fileSystem = fileSystem;
        _file = file;
    }

    /// <summary>Raised after a run is added or the history is cleared.</summary>
    public event EventHandler? Changed;

    /// <summary>Lines that couldn't be read at the last <see cref="Load"/>.</summary>
    public int SkippedLines { get; private set; }

    /// <summary>Adds a run. Returns false (and changes nothing) if it couldn't be saved.</summary>
    public bool Append(HistoryEntry entry)
    {
        string line = JsonSerializer.Serialize(entry, Json) + "\n";
        lock (_lock)
        {
            try
            {
                string? folder = _fileSystem.Path.GetDirectoryName(_file);
                if (!string.IsNullOrEmpty(folder))
                {
                    _fileSystem.Directory.CreateDirectory(folder);
                }

                _fileSystem.File.AppendAllText(_file, line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>All runs, newest first.</summary>
    public IReadOnlyList<HistoryEntry> Load()
    {
        string[] lines;
        lock (_lock)
        {
            try
            {
                lines = _fileSystem.File.Exists(_file) ? _fileSystem.File.ReadAllLines(_file) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lines = [];
            }
        }

        var entries = new List<HistoryEntry>();
        int skipped = 0;
        foreach (string line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            try
            {
                if (JsonSerializer.Deserialize<HistoryEntry>(line, Json) is { Items: not null, Title: not null } entry)
                {
                    entries.Add(entry);
                }
                else
                {
                    skipped++;
                }
            }
            catch (JsonException)
            {
                skipped++;
            }
        }

        SkippedLines = skipped;
        return entries.OrderByDescending(e => e.Time).ToList();
    }

    /// <summary>Deletes the history file. Logs and registry backups are not touched.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_fileSystem.File.Exists(_file))
            {
                _fileSystem.File.Delete(_file);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
