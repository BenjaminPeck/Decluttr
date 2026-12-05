using System.Globalization;
using System.IO.Abstractions;
using System.Text.RegularExpressions;
using Decluttr.Core.Formatting;
using Decluttr.Core.IO;
using Decluttr.Core.Logging;
using Decluttr.Core.Uninstall;

namespace Decluttr.Core.Leftovers;

public enum RemovalState
{
    Deleted,

    /// <summary>Some of it was deleted; locked files, unreadable folders or links were left.</summary>
    PartlyDeleted,

    /// <summary>It was already gone.</summary>
    AlreadyGone,

    /// <summary>Windows removed the Store package and will delete its remaining files itself.</summary>
    Finishing,

    /// <summary>Not touched: a safety check said no.</summary>
    Kept,

    Failed,
}

/// <summary><see cref="State"/> is null while the item is being deleted.</summary>
public sealed record RemovalUpdate(Leftover Leftover, RemovalState? State, string? Message = null);

public sealed record RemovalResult(Leftover Leftover, RemovalState State, string Message, long FreedBytes);

/// <summary>
/// Permanently deletes leftovers the user ticked and confirmed, and nothing else:
/// <list type="bullet">
/// <item>every item passes <see cref="LeftoverGuard"/> and the caller's re-check first;</item>
/// <item>links (symlinks, junctions) are never followed or deleted, so nothing outside the shown path is touched;</item>
/// <item>registry keys are exported to a .reg file first, and kept if the backup fails;</item>
/// <item>Store package files in WindowsApps are never deleted directly: the package is removed through Windows, which deletes them;</item>
/// <item>one failure never stops the rest, and everything is logged.</item>
/// </list>
/// </summary>
public sealed partial class LeftoverRemover
{
    private const int MaxReportedFailures = 3;

    private readonly IFileSystem _fileSystem;
    private readonly IRegistryEditor _registry;
    private readonly LeftoverGuard _guard;
    private readonly ActionLog _log;
    private readonly string _backupFolder;
    private readonly IStorePackageRemoval? _store;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, Task> _delay;

    public LeftoverRemover(
        IFileSystem fileSystem,
        IRegistryEditor registry,
        LeftoverGuard guard,
        ActionLog log,
        string backupFolder,
        Func<DateTimeOffset>? now = null,
        IStorePackageRemoval? store = null,
        Func<TimeSpan, Task>? delay = null)
    {
        _fileSystem = fileSystem;
        _registry = registry;
        _guard = guard;
        _log = log;
        _backupFolder = backupFolder;
        _store = store;
        _now = now ?? (() => DateTimeOffset.Now);
        _delay = delay ?? Task.Delay;
    }

    /// <param name="recheck">Asked just before each item: a reason to keep it now (e.g. it became shared), or null.</param>
    public async Task<IReadOnlyList<RemovalResult>> RemoveAsync(IReadOnlyList<Leftover> approved, Func<Leftover, string?>? recheck, IProgress<RemovalUpdate>? progress)
    {
        var results = new List<RemovalResult>();
        _log.Write("leftovers", $"Deleting {approved.Count} item(s), permanently.");

        // Files and shortcuts first, then folders deepest first, then the registry.
        IEnumerable<Leftover> ordered = approved
            .OrderBy(l => l.Kind switch { LeftoverKind.File or LeftoverKind.Shortcut => 0, LeftoverKind.Folder or LeftoverKind.StorePackage => 1, _ => 2 })
            .ThenByDescending(l => l.Path.Length);

        foreach (Leftover leftover in ordered)
        {
            progress?.Report(new RemovalUpdate(leftover, null));
            RemovalResult result = leftover.Kind == LeftoverKind.StorePackage
                ? await RemovePackageAsync(leftover, recheck).ConfigureAwait(false)
                : await Task.Run(() => RemoveOne(leftover, recheck)).ConfigureAwait(false);
            results.Add(result);
            progress?.Report(new RemovalUpdate(leftover, result.State, result.Message));
            _log.Write("leftovers", $"{result.State}: {leftover.Kind} {leftover.Path} ({leftover.ItemName}). {result.Message}");
        }

        long freed = results.Sum(r => r.FreedBytes);
        _log.Write("leftovers", $"Finished: {ByteSize.Format(freed)} freed. "
            + string.Join(", ", results.GroupBy(r => r.State).Select(g => $"{g.Count()} {g.Key}")));
        return results;
    }

    /// <summary>A reason not to touch it, from the review, the guard or the last-moment re-check.</summary>
    private string? Blocked(Leftover leftover, Func<Leftover, string?>? recheck)
    {
        if (leftover.KeepReason is string kept)
        {
            return kept;
        }

        if (_guard.Check(leftover) is string guard)
        {
            return "Kept: " + guard;
        }

        return recheck?.Invoke(leftover) is string now ? "Kept: " + now : null;
    }

    /// <summary>
    /// Removes the package for every account through Windows, then waits a little for Windows to
    /// delete its folder. Decluttr deletes nothing in WindowsApps itself.
    /// </summary>
    private async Task<RemovalResult> RemovePackageAsync(Leftover leftover, Func<Leftover, string?>? recheck)
    {
        try
        {
            if (Blocked(leftover, recheck) is string reason)
            {
                return new RemovalResult(leftover, RemovalState.Kept, reason, 0);
            }

            if (!_fileSystem.Directory.Exists(leftover.Path))
            {
                return new RemovalResult(leftover, RemovalState.AlreadyGone, "It was already gone.", 0);
            }

            string fullName = leftover.PackageFullName!;
            if (_store is null || StorePackageRemover.FamilyOf(fullName) is not string family)
            {
                return new RemovalResult(leftover, RemovalState.Kept, "Kept: Decluttr can't remove Store packages here.", 0);
            }

            await _store.RemoveEverywhereAsync(fullName, family).ConfigureAwait(false);

            for (int attempt = 0; attempt < 10 && _fileSystem.Directory.Exists(leftover.Path); attempt++)
            {
                await _delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }

            return _fileSystem.Directory.Exists(leftover.Path)
                ? new RemovalResult(leftover, RemovalState.Finishing,
                    "Windows removed the package for every account. It deletes the remaining files itself once nothing is using them; restarting Windows finishes it.", 0)
                : new RemovalResult(leftover, RemovalState.Deleted,
                    "Windows removed the package for every account and deleted its files.", leftover.SizeBytes ?? 0);
        }
        catch (Exception ex)
        {
            return new RemovalResult(leftover, RemovalState.Failed, "Windows couldn't remove the package: " + ex.Message, 0);
        }
    }

    private RemovalResult RemoveOne(Leftover leftover, Func<Leftover, string?>? recheck)
    {
        try
        {
            if (Blocked(leftover, recheck) is string reason)
            {
                return new RemovalResult(leftover, RemovalState.Kept, reason, 0);
            }

            return leftover.Kind switch
            {
                LeftoverKind.Folder => DeleteFolder(leftover),
                LeftoverKind.File or LeftoverKind.Shortcut => DeleteFile(leftover),
                LeftoverKind.RegistryKey or LeftoverKind.UninstallEntry => DeleteKey(leftover),
                _ => new RemovalResult(leftover, RemovalState.Kept, "Kept: Decluttr doesn't delete this kind of item directly.", 0),
            };
        }
        catch (Exception ex)
        {
            return new RemovalResult(leftover, RemovalState.Failed, "Couldn't delete it: " + ex.Message, 0);
        }
    }

    private RemovalResult DeleteFile(Leftover leftover)
    {
        string path = leftover.Path;
        if (_fileSystem.Directory.Exists(path))
        {
            return new RemovalResult(leftover, RemovalState.Kept, "Kept: it's a folder now, not a file.", 0);
        }

        if (!_fileSystem.File.Exists(path))
        {
            return new RemovalResult(leftover, RemovalState.AlreadyGone, "It was already gone.", 0);
        }

        IFileInfo file = _fileSystem.FileInfo.New(path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new RemovalResult(leftover, RemovalState.Kept, "Kept: it's a link. Decluttr never follows links.", 0);
        }

        long size = file.Length;
        ClearReadOnly(file);
        file.Delete();
        return new RemovalResult(leftover, RemovalState.Deleted, "Deleted.", size);
    }

    private RemovalResult DeleteFolder(Leftover leftover)
    {
        string root = PathUtil.Normalize(leftover.Path);
        if (_fileSystem.File.Exists(root))
        {
            return new RemovalResult(leftover, RemovalState.Kept, "Kept: it's a file now, not a folder.", 0);
        }

        if (!_fileSystem.Directory.Exists(root))
        {
            return new RemovalResult(leftover, RemovalState.AlreadyGone, "It was already gone.", 0);
        }

        IDirectoryInfo rootInfo = _fileSystem.DirectoryInfo.New(root);
        if (rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new RemovalResult(leftover, RemovalState.Kept, "Kept: it's a link. Decluttr never follows links.", 0);
        }

        var tally = new Tally();
        DeleteContents(rootInfo, tally);

        bool rootGone = TryDeleteEmptyFolder(rootInfo, tally);
        if (rootGone && tally.Problems.Count == 0)
        {
            return new RemovalResult(leftover, RemovalState.Deleted, $"Deleted ({tally.Files} files).", tally.Bytes);
        }

        var message = new List<string> { $"Deleted {tally.Files} files ({ByteSize.Format(tally.Bytes)})." };
        if (tally.Links > 0)
        {
            message.Add($"{tally.Links} link(s) left in place.");
        }

        message.AddRange(tally.Problems.Take(MaxReportedFailures));
        if (tally.Problems.Count > MaxReportedFailures)
        {
            message.Add($"…and {tally.Problems.Count - MaxReportedFailures} more.");
        }

        if (tally.InUse)
        {
            message.Add("Files in use can be deleted once the program using them closes, or after a restart.");
        }

        RemovalState state = tally.Files > 0 || tally.Problems.Count == 0 ? RemovalState.PartlyDeleted : RemovalState.Failed;
        return new RemovalResult(leftover, state, string.Join(" ", message), tally.Bytes);
    }

    /// <summary>Deletes everything inside <paramref name="folder"/> except links, depth first. Never follows a link.</summary>
    private void DeleteContents(IDirectoryInfo folder, Tally tally)
    {
        IFileSystemInfo[] entries;
        try
        {
            entries = folder.GetFileSystemInfos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tally.Problems.Add($"Couldn't read {folder.FullName}: {ex.Message}");
            return;
        }

        foreach (IFileSystemInfo entry in entries)
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                tally.Links++; // Left exactly as it is: deleting through it could reach anywhere.
                continue;
            }

            if (entry is IDirectoryInfo sub)
            {
                DeleteContents(sub, tally);
                TryDeleteEmptyFolder(sub, tally);
                continue;
            }

            if (entry is IFileInfo file)
            {
                try
                {
                    long size = file.Length;
                    ClearReadOnly(file);
                    file.Delete();
                    tally.Files++;
                    tally.Bytes += size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    tally.Problems.Add($"Couldn't delete {file.FullName}: {ex.Message}");
                    tally.InUse |= ex is IOException;
                }
            }
        }
    }

    /// <summary>Removes the folder only if nothing is left in it (never recursively).</summary>
    private bool TryDeleteEmptyFolder(IDirectoryInfo folder, Tally tally)
    {
        try
        {
            folder.Refresh();
            if (!folder.Exists)
            {
                return true;
            }

            if (folder.EnumerateFileSystemInfos().Any())
            {
                return false; // Something was kept; its reason is already recorded.
            }

            if (folder.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                folder.Attributes &= ~FileAttributes.ReadOnly;
            }

            folder.Delete(recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tally.Problems.Add($"Couldn't remove the folder {folder.FullName}: {ex.Message}");
            return false;
        }
    }

    private RemovalResult DeleteKey(Leftover leftover)
    {
        RegistryLocation location = leftover.Registry ?? throw new InvalidOperationException("No registry location.");
        if (!_registry.KeyExists(location))
        {
            return new RemovalResult(leftover, RemovalState.AlreadyGone, "It was already gone.", 0);
        }

        _fileSystem.Directory.CreateDirectory(_backupFolder);
        string backup = BackupPath(location);
        try
        {
            _registry.Export(location, backup);
        }
        catch (Exception ex)
        {
            return new RemovalResult(leftover, RemovalState.Kept, "Kept: the backup failed, so it wasn't deleted. " + ex.Message, 0);
        }

        _registry.DeleteTree(location);
        return new RemovalResult(leftover, RemovalState.Deleted, $"Deleted. Backed up to {backup} (double-click it to restore).", 0);
    }

    private string BackupPath(RegistryLocation location)
    {
        string name = Unsafe().Replace(location.Display, "_");
        if (name.Length > 120)
        {
            name = name[..120];
        }

        string stamp = _now().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string path = Path.Combine(_backupFolder, $"{stamp} {name}.reg");
        for (int i = 2; _fileSystem.File.Exists(path); i++)
        {
            path = Path.Combine(_backupFolder, $"{stamp} {name} ({i}).reg");
        }

        return path;
    }

    private static void ClearReadOnly(IFileInfo file)
    {
        if (file.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            file.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    [GeneratedRegex(@"[^A-Za-z0-9 ._()-]+")]
    private static partial Regex Unsafe();

    private sealed class Tally
    {
        public int Files { get; set; }

        public long Bytes { get; set; }

        public int Links { get; set; }

        /// <summary>A file couldn't be deleted because something had it open (not a permissions problem).</summary>
        public bool InUse { get; set; }

        public List<string> Problems { get; } = [];
    }
}
