using System.Diagnostics;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using Decluttr.Core.Formatting;
using Decluttr.Core.IO;
using Decluttr.Core.Logging;
using Decluttr.Core.Safety;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Cleaner;

/// <summary>Whether a program is running. Behind an interface so the cleaner can be tested.</summary>
public interface IProcessChecker
{
    bool IsRunning(string processName);
}

public sealed class WindowsProcessChecker : IProcessChecker
{
    public bool IsRunning(string processName)
    {
        Process[] found = Process.GetProcessesByName(processName);
        foreach (Process p in found)
        {
            p.Dispose();
        }

        return found.Length > 0;
    }
}

/// <summary>The Recycle Bin, through Windows' own calls.</summary>
public interface IRecycleBin
{
    /// <summary>Bytes and item count across every drive.</summary>
    (long Bytes, long Items) Query();

    void Empty();
}

public sealed class WindowsRecycleBin : IRecycleBin
{
    public (long Bytes, long Items) Query()
    {
        var info = new ShQueryRbInfo { Size = Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = SHQueryRecycleBin(null, ref info);
        return hr == 0 ? (info.Bytes, info.Items) : (0, 0);
    }

    public void Empty()
    {
        // No confirmation, progress or sound: Decluttr has already asked.
        int hr = SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4);
        const int EmptyAlready = unchecked((int)0x8000FFFF); // E_UNEXPECTED when there's nothing to empty.
        if (hr != 0 && hr != EmptyAlready)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ShQueryRbInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref ShQueryRbInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr window, string? rootPath, int flags);
}

public sealed record CleanFile(string Path, long Bytes);

/// <summary>What a category would clean now.</summary>
public sealed record CategoryScan
{
    public required CleanCategory Category { get; init; }

    public IReadOnlyList<CleanFile> Files { get; init; } = [];

    public long TotalBytes { get; init; }

    /// <summary>For the Recycle Bin, which isn't listed file by file.</summary>
    public long ItemCount { get; init; }

    /// <summary>Files left alone because they changed recently.</summary>
    public int TooRecent { get; init; }

    /// <summary>Why it can't be cleaned now (e.g. the browser is open), or null.</summary>
    public string? Blocked { get; init; }
}

public enum CleanState
{
    Cleaned,
    PartlyCleaned,
    NothingToDo,
    Failed,
}

public sealed record CleanResult(CleanCategory Category, CleanState State, string Message, long FreedBytes, int Deleted, int Skipped);

/// <summary>
/// Finds and deletes what each <see cref="CleanCategory"/> covers. The rules, checked when scanning
/// and again for every file just before it's deleted:
/// <list type="bullet">
/// <item>the file must be strictly inside one of the category's folders, and that folder inside one of
/// the fixed <see cref="CleanCategories.AllowedRoots"/>;</item>
/// <item>links are never followed or deleted, and neither is anything reached through one;</item>
/// <item>only files are deleted, then empty folders inside the roots; the roots themselves stay;</item>
/// <item>files in use are skipped, never forced;</item>
/// <item>files newer than the category's minimum age are left alone.</item>
/// </list>
/// </summary>
public sealed class StorageCleaner
{
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;
    private readonly IProcessChecker _processes;
    private readonly IRecycleBin _recycleBin;
    private readonly ActionLog _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly IReadOnlyList<string> _allowedRoots;
    private readonly ProtectedFolders _protected;

    public StorageCleaner(IFileSystem fileSystem, ScanEnvironment environment, IProcessChecker processes, IRecycleBin recycleBin, ActionLog log, Func<DateTimeOffset>? now = null)
    {
        _fileSystem = fileSystem;
        _environment = environment;
        _processes = processes;
        _recycleBin = recycleBin;
        _log = log;
        _now = now ?? (() => DateTimeOffset.Now);
        _allowedRoots = CleanCategories.AllowedRoots(environment).Select(PathUtil.Normalize).ToList();
        _protected = new ProtectedFolders(environment);
    }

    /// <summary>Every category for this PC, with browser caches only for browsers that have them.</summary>
    public IReadOnlyList<CleanCategory> Categories() => CleanCategories.For(_environment, FindBrowserCaches());

    public CategoryScan Scan(CleanCategory category, CancellationToken token = default)
    {
        if (category.Kind == CleanKind.RecycleBin)
        {
            (long bytes, long items) = _recycleBin.Query();
            return new CategoryScan { Category = category, TotalBytes = bytes, ItemCount = items };
        }

        var files = new List<CleanFile>();
        int tooRecent = 0;
        DateTimeOffset cutoff = _now() - category.MinimumAge;
        foreach (string root in category.Roots)
        {
            if (CheckRoot(root) is not null || !_fileSystem.Directory.Exists(root))
            {
                continue;
            }

            IDirectoryInfo rootInfo = _fileSystem.DirectoryInfo.New(root);
            if (rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            foreach (IFileInfo file in Walk(rootInfo, category, token))
            {
                if (category.MinimumAge > TimeSpan.Zero && LastTouched(file) > cutoff)
                {
                    tooRecent++;
                    continue;
                }

                files.Add(new CleanFile(file.FullName, SafeLength(file)));
            }
        }

        return new CategoryScan
        {
            Category = category,
            Files = files,
            TotalBytes = files.Sum(f => f.Bytes),
            TooRecent = tooRecent,
            Blocked = BlockedBy(category),
        };
    }

    /// <summary>Why <paramref name="path"/> must not be deleted for <paramref name="category"/>, or null if it may be.</summary>
    public string? Check(CleanCategory category, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return "Not a local path.";
        }

        string? root = category.Roots.FirstOrDefault(r => PathUtil.IsStrictlyUnder(path, r));
        if (root is null)
        {
            return "Outside this category's folders.";
        }

        if (CheckRoot(root) is string problem)
        {
            return problem;
        }

        if (_protected.Roots.Any(r => PathUtil.AreSame(path, r)))
        {
            return "A protected folder.";
        }

        // Nothing between the root and the file may be a link.
        string normalizedRoot = PathUtil.Normalize(root);
        for (string? current = PathUtil.Normalize(path); current is not null && current.Length > normalizedRoot.Length; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (_fileSystem.File.Exists(current) || _fileSystem.Directory.Exists(current))
                {
                    if (_fileSystem.File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    {
                        return "A link, or inside one. Decluttr never follows links.";
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "Couldn't check it: " + ex.Message;
            }
        }

        return null;
    }

    /// <summary>Cleans each scan the user ticked. One category failing doesn't stop the others.</summary>
    public async Task<IReadOnlyList<CleanResult>> CleanAsync(IReadOnlyList<CategoryScan> ticked, IProgress<CleanCategory>? progress = null, CancellationToken token = default)
    {
        var results = new List<CleanResult>();
        foreach (CategoryScan scan in ticked)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(scan.Category);
            CleanResult result;
            try
            {
                result = await Task.Run(() => CleanOne(scan, token), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new CleanResult(scan.Category, CleanState.Failed, "Couldn't clean it: " + ex.Message, 0, 0, 0);
            }

            _log.Write("cleaner", $"{scan.Category.Name}: {result.Message}");
            results.Add(result);
        }

        return results;
    }

    private CleanResult CleanOne(CategoryScan scan, CancellationToken token)
    {
        CleanCategory category = scan.Category;
        if (BlockedBy(category) is string blocked)
        {
            return new CleanResult(category, CleanState.Failed, blocked, 0, 0, 0);
        }

        if (category.Kind == CleanKind.RecycleBin)
        {
            (long bytes, long items) = _recycleBin.Query();
            if (items == 0)
            {
                return new CleanResult(category, CleanState.NothingToDo, "It was already empty.", 0, 0, 0);
            }

            _recycleBin.Empty();
            return new CleanResult(category, CleanState.Cleaned, $"Emptied ({items:N0} items, {ByteSize.Format(bytes)}).", bytes, (int)Math.Min(items, int.MaxValue), 0);
        }

        if (scan.Files.Count == 0)
        {
            return new CleanResult(category, CleanState.NothingToDo, "Nothing to clean.", 0, 0, 0);
        }

        DateTimeOffset cutoff = _now() - category.MinimumAge;
        long freed = 0;
        int deleted = 0, skipped = 0;
        foreach (CleanFile file in scan.Files)
        {
            token.ThrowIfCancellationRequested();
            if (Check(category, file.Path) is string problem)
            {
                skipped++;
                _log.Write("cleaner", $"Kept {file.Path}: {problem}");
                continue;
            }

            try
            {
                IFileInfo info = _fileSystem.FileInfo.New(file.Path);
                if (!info.Exists)
                {
                    continue; // Already gone.
                }

                if (category.MinimumAge > TimeSpan.Zero && LastTouched(info) > cutoff)
                {
                    skipped++; // Used again since the scan.
                    continue;
                }

                long bytes = info.Length;
                if (info.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    info.Attributes &= ~FileAttributes.ReadOnly;
                }

                info.Delete();
                freed += bytes;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++; // In use or locked: skipped, never forced.
            }
        }

        if (!category.TopLevelOnly)
        {
            foreach (string root in category.Roots)
            {
                RemoveEmptyFolders(category, root);
            }
        }

        string skippedText = skipped > 0 ? $" {skipped:N0} in use or changed since the scan, so skipped." : string.Empty;
        string message = $"Deleted {deleted:N0} files, {ByteSize.Format(freed)}.{skippedText}";
        CleanState state = deleted == 0 ? (skipped > 0 ? CleanState.PartlyCleaned : CleanState.NothingToDo)
            : skipped > 0 ? CleanState.PartlyCleaned : CleanState.Cleaned;
        return new CleanResult(category, state, message, freed, deleted, skipped);
    }

    /// <summary>Empty folders inside the root, deepest first. The root itself always stays.</summary>
    private void RemoveEmptyFolders(CleanCategory category, string root)
    {
        if (CheckRoot(root) is not null || !_fileSystem.Directory.Exists(root))
        {
            return;
        }

        List<IDirectoryInfo> folders = [];
        CollectFolders(_fileSystem.DirectoryInfo.New(root), folders);
        foreach (IDirectoryInfo folder in folders.OrderByDescending(f => f.FullName.Length))
        {
            try
            {
                if (Check(category, folder.FullName) is null && !folder.EnumerateFileSystemInfos().Any())
                {
                    folder.Delete(recursive: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use, or something appeared in it: leave it.
            }
        }
    }

    private static void CollectFolders(IDirectoryInfo folder, List<IDirectoryInfo> into)
    {
        IDirectoryInfo[] subs;
        try
        {
            subs = folder.GetDirectories();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (IDirectoryInfo sub in subs)
        {
            if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            into.Add(sub);
            CollectFolders(sub, into);
        }
    }

    private IEnumerable<IFileInfo> Walk(IDirectoryInfo root, CleanCategory category, CancellationToken token)
    {
        var pending = new Stack<IDirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            IDirectoryInfo folder = pending.Pop();
            IFileSystemInfo[] entries;
            try
            {
                entries = folder.GetFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (IFileSystemInfo entry in entries)
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue; // Never followed, never deleted.
                }

                if (entry is IDirectoryInfo sub)
                {
                    if (!category.TopLevelOnly)
                    {
                        pending.Push(sub);
                    }

                    continue;
                }

                if (entry is IFileInfo file && Matches(category, file.Name))
                {
                    yield return file;
                }
            }
        }
    }

    private static bool Matches(CleanCategory category, string name) =>
        category.Patterns.Count == 0
        || category.Patterns.Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));

    private string? CheckRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || PathUtil.IsVolumeRoot(root))
        {
            return "A drive root.";
        }

        return _allowedRoots.Any(a => PathUtil.IsSameOrUnder(root, a)) ? null : "Not one of the folders Decluttr cleans.";
    }

    private string? BlockedBy(CleanCategory category)
    {
        foreach (string process in category.MustBeClosed)
        {
            if (_processes.IsRunning(process))
            {
                string name = category.Name.EndsWith(" cache", StringComparison.Ordinal) ? category.Name[..^6] : category.Name;
                return $"Close {name} to clean its cache.";
            }
        }

        return null;
    }

    private List<BrowserCache> FindBrowserCaches()
    {
        var found = new List<BrowserCache>();
        foreach (Browser browser in CleanCategories.Browsers(_environment))
        {
            if (!_fileSystem.Directory.Exists(browser.UserData))
            {
                continue;
            }

            var folders = new List<string>();
            IEnumerable<string> profiles;
            try
            {
                profiles = _fileSystem.Directory.GetDirectories(browser.UserData);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string profile in profiles)
            {
                string name = Path.GetFileName(profile);
                bool isProfile = browser.Id == "firefox"
                    || name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);
                if (!isProfile)
                {
                    continue;
                }

                foreach (string cache in browser.CacheFolders)
                {
                    string folder = Path.Combine(profile, cache);
                    if (_fileSystem.Directory.Exists(folder))
                    {
                        folders.Add(folder);
                    }
                }
            }

            // Firefox keeps its cache under Local; its profiles (bookmarks etc.) are under Roaming and never touched.
            found.Add(new BrowserCache(browser, folders));
        }

        return found;
    }

    private static DateTimeOffset LastTouched(IFileInfo file)
    {
        DateTime latest = file.LastWriteTimeUtc > file.CreationTimeUtc ? file.LastWriteTimeUtc : file.CreationTimeUtc;
        return new DateTimeOffset(latest, TimeSpan.Zero);
    }

    private static long SafeLength(IFileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
