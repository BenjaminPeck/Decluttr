using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Text.Json;
using Decluttr.Core.Models;

namespace Decluttr.Core.Sizing;

public sealed record PartSize(string Label, string Path, long Bytes);

/// <summary>A measured size: the total, what it's made of, and what was left out or couldn't be read.</summary>
public sealed record ItemSize(
    long Bytes,
    IReadOnlyList<PartSize> Parts,
    IReadOnlyList<string> Excluded,
    int Unreadable,
    DateTimeOffset MeasuredAt)
{
    public bool IsPartial => Unreadable > 0;
}

public enum SizeState
{
    /// <summary>Waiting to be measured. <see cref="SizeUpdate.Size"/> may hold an older measurement.</summary>
    Queued,

    Measured,

    /// <summary>Nothing on disk is known to belong to this item, so there is nothing to measure.</summary>
    NotMeasurable,
}

/// <param name="MissingFolder">For <see cref="SizeState.NotMeasurable"/>: the registered install folder, if it no longer exists.</param>
public sealed record SizeUpdate(string ItemId, SizeState State, ItemSize? Size, string? MissingFolder = null);

/// <summary>
/// Measures how much disk space items use, a few at a time in the background. Results are cached
/// on disk and reused for a while; a cached size is only reused when the item's paths are unchanged
/// and every file could be read.
/// </summary>
public sealed class SizeService
{
    private readonly FootprintBuilder _footprints;
    private readonly FolderMeasurer _measurer;
    private readonly SizeCache _cache;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _maxAge;
    private readonly Func<DateTimeOffset> _now;

    public SizeService(
        FootprintBuilder footprints,
        FolderMeasurer measurer,
        SizeCache cache,
        int maxParallel = 3,
        TimeSpan? maxAge = null,
        Func<DateTimeOffset>? now = null)
    {
        _footprints = footprints;
        _measurer = measurer;
        _cache = cache;
        _slots = new SemaphoreSlim(maxParallel);
        _maxAge = maxAge ?? TimeSpan.FromDays(1);
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>
    /// Reports a size for each of <paramref name="items"/>: from the cache if it's recent, otherwise by
    /// measuring. <paramref name="allItems"/> is the whole list, used to leave out folders that belong
    /// to other items. <paramref name="force"/> ignores the cache.
    /// </summary>
    public async Task MeasureAsync(
        IReadOnlyList<InstalledItem> items,
        IReadOnlyList<InstalledItem> allItems,
        bool force,
        IProgress<SizeUpdate>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, Footprint> footprints =
            await Task.Run(() => _footprints.BuildAll(allItems), cancellationToken).ConfigureAwait(false);

        var work = new List<(string Id, Footprint Footprint)>();
        foreach (InstalledItem item in items)
        {
            Footprint footprint = footprints.TryGetValue(item.Id, out Footprint? f) ? f : Footprint.None;
            if (footprint.Parts.Count == 0)
            {
                progress?.Report(new SizeUpdate(item.Id, SizeState.NotMeasurable, null, footprint.MissingFolder));
                continue;
            }

            ItemSize? cached = _cache.Get(item.Id, footprint.Key);
            if (!force && cached is not null && !cached.IsPartial && _now() - cached.MeasuredAt < _maxAge)
            {
                progress?.Report(new SizeUpdate(item.Id, SizeState.Measured, cached));
                continue;
            }

            progress?.Report(new SizeUpdate(item.Id, SizeState.Queued, cached));
            work.Add((item.Id, footprint));
        }

        try
        {
            await Task.WhenAll(work.Select(w => MeasureOneAsync(w.Id, w.Footprint, progress, cancellationToken))).ConfigureAwait(false);
        }
        finally
        {
            if (work.Count > 0)
            {
                await _cache.SaveAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task MeasureOneAsync(string id, Footprint footprint, IProgress<SizeUpdate>? progress, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ItemSize size = await Task.Run(() => Measure(footprint, cancellationToken), cancellationToken).ConfigureAwait(false);
            _cache.Set(id, footprint.Key, size);
            progress?.Report(new SizeUpdate(id, SizeState.Measured, size));
        }
        finally
        {
            _slots.Release();
        }
    }

    internal ItemSize Measure(Footprint footprint, CancellationToken cancellationToken)
    {
        var parts = new List<PartSize>();
        int unreadable = 0;

        foreach (FootprintPart part in footprint.Parts)
        {
            MeasureResult result = part.Kind switch
            {
                FootprintKind.Folder => _measurer.MeasureFolder(part.Path, footprint.Excluded, cancellationToken),
                FootprintKind.File => _measurer.MeasureFile(part.Path),
                FootprintKind.PipRecord => _measurer.MeasurePipRecord(part.Path, cancellationToken),
                _ => MeasureResult.Empty,
            };

            parts.Add(new PartSize(part.Label, part.Path, result.Bytes));
            unreadable += result.Unreadable;
        }

        return new ItemSize(parts.Sum(p => p.Bytes), parts, footprint.Excluded, unreadable, _now());
    }
}

/// <summary>Measured sizes saved between runs, in <c>%LocalAppData%\Decluttr\cache\sizes.json</c>.</summary>
public sealed class SizeCache
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly IFileSystem _fileSystem;
    private readonly string _file;
    private readonly ConcurrentDictionary<string, Entry> _entries;
    private readonly SemaphoreSlim _saveLock = new(1);

    public SizeCache(IFileSystem fileSystem, string file)
    {
        _fileSystem = fileSystem;
        _file = file;
        _entries = new ConcurrentDictionary<string, Entry>(Load(), StringComparer.Ordinal);
    }

    public ItemSize? Get(string itemId, string footprintKey) =>
        _entries.TryGetValue(itemId, out Entry? entry) && entry.Key == footprintKey ? entry.Size : null;

    public void Set(string itemId, string footprintKey, ItemSize size) => _entries[itemId] = new Entry(footprintKey, size);

    public async Task SaveAsync()
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string? folder = _fileSystem.Path.GetDirectoryName(_file);
            if (folder is not null)
            {
                _fileSystem.Directory.CreateDirectory(folder);
            }

            string temp = _file + ".tmp";
            string json = JsonSerializer.Serialize(new Dictionary<string, Entry>(_entries), JsonOptions);
            await _fileSystem.File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
            _fileSystem.File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The cache is only a speed-up; failing to save it just means measuring again next time.
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private Dictionary<string, Entry> Load()
    {
        try
        {
            if (_fileSystem.File.Exists(_file))
            {
                return JsonSerializer.Deserialize<Dictionary<string, Entry>>(_fileSystem.File.ReadAllText(_file), JsonOptions)
                    ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Missing or damaged cache: start empty.
        }

        return [];
    }

    public sealed record Entry(string Key, ItemSize Size);
}
