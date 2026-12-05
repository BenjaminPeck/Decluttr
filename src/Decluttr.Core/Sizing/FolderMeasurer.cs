using System.IO.Abstractions;
using Decluttr.Core.IO;

namespace Decluttr.Core.Sizing;

/// <summary>Bytes found, how many files, and how many folders or files couldn't be read.</summary>
public sealed record MeasureResult(long Bytes, int Files, int Unreadable)
{
    public static MeasureResult Empty { get; } = new(0, 0, 0);

    public static MeasureResult operator +(MeasureResult a, MeasureResult b) =>
        new(a.Bytes + b.Bytes, a.Files + b.Files, a.Unreadable + b.Unreadable);
}

/// <summary>
/// Adds up file sizes. Read-only. Never follows junctions or symbolic links (a linked folder's
/// contents live somewhere else and are not this folder's), and counts cloud-only placeholder
/// files (e.g. OneDrive "online-only") as zero because they take no space on this PC.
/// </summary>
public sealed class FolderMeasurer
{
    // Not in every FileAttributes enum version: "data lives in the cloud until opened".
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes NotLocal = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    private readonly IFileSystem _fileSystem;

    public FolderMeasurer(IFileSystem fileSystem)
    {
        _fileSystem = fileSystem;
    }

    /// <summary>Total size of everything under <paramref name="folder"/>, skipping the <paramref name="excluded"/> subfolders.</summary>
    public MeasureResult MeasureFolder(string folder, IEnumerable<string> excluded, CancellationToken cancellationToken)
    {
        IDirectoryInfo root = _fileSystem.DirectoryInfo.New(PathUtil.Normalize(folder));
        if (!SafeExists(root))
        {
            return MeasureResult.Empty;
        }

        if (IsLink(root))
        {
            return MeasureResult.Empty; // The folder itself is a junction/symlink: its contents are elsewhere.
        }

        var skip = new HashSet<string>(excluded.Select(PathUtil.Normalize), StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<IDirectoryInfo>();
        pending.Push(root);
        long bytes = 0;
        int files = 0;
        int unreadable = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IDirectoryInfo directory = pending.Pop();

            List<IFileSystemInfo> entries;
            try
            {
                entries = directory.EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                unreadable++;
                continue;
            }

            foreach (IFileSystemInfo entry in entries)
            {
                FileAttributes attributes;
                try
                {
                    attributes = entry.Attributes;
                }
                catch (Exception ex) when (IsReadFailure(ex))
                {
                    unreadable++;
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue; // Never follow links.
                }

                if (entry is IDirectoryInfo subfolder)
                {
                    if (!skip.Contains(PathUtil.Normalize(subfolder.FullName)))
                    {
                        pending.Push(subfolder);
                    }
                }
                else if (entry is IFileInfo file && (attributes & NotLocal) == 0)
                {
                    try
                    {
                        bytes += file.Length;
                        files++;
                    }
                    catch (Exception ex) when (IsReadFailure(ex))
                    {
                        unreadable++;
                    }
                }
            }
        }

        return new MeasureResult(bytes, files, unreadable);
    }

    /// <summary>Size of one file; links and cloud-only files count as zero.</summary>
    public MeasureResult MeasureFile(string path)
    {
        try
        {
            IFileInfo file = _fileSystem.FileInfo.New(PathUtil.Normalize(path));
            if (!file.Exists)
            {
                return MeasureResult.Empty;
            }

            return (file.Attributes & (FileAttributes.ReparsePoint | NotLocal)) != 0
                ? MeasureResult.Empty
                : new MeasureResult(file.Length, 1, 0);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return new MeasureResult(0, 0, 1);
        }
    }

    /// <summary>
    /// Size of the files a pip package installed, as listed in its <c>*.dist-info\RECORD</c> file.
    /// Paths in RECORD are relative to site-packages (and may point to e.g. <c>..\..\Scripts\tool.exe</c>).
    /// </summary>
    public MeasureResult MeasurePipRecord(string distInfoFolder, CancellationToken cancellationToken)
    {
        string recordFile = _fileSystem.Path.Combine(distInfoFolder, "RECORD");
        string? sitePackages = _fileSystem.Path.GetDirectoryName(PathUtil.Normalize(distInfoFolder));
        if (sitePackages is null)
        {
            return MeasureResult.Empty;
        }

        string[] lines;
        try
        {
            if (!_fileSystem.File.Exists(recordFile))
            {
                return new MeasureResult(0, 0, 1);
            }

            lines = _fileSystem.File.ReadAllLines(recordFile);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return new MeasureResult(0, 0, 1);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        MeasureResult total = MeasureResult.Empty;

        foreach (string line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RecordPath(line) is not string relative)
            {
                continue;
            }

            string full;
            try
            {
                full = _fileSystem.Path.GetFullPath(_fileSystem.Path.Combine(sitePackages, relative.Replace('/', '\\')));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (seen.Add(full))
            {
                total += MeasureFile(full);
            }
        }

        return total;
    }

    /// <summary>The first CSV field of a RECORD line; quoted when the path contains a comma.</summary>
    internal static string? RecordPath(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        if (line.StartsWith('"'))
        {
            int close = line.IndexOf('"', 1);
            while (close > 0 && close + 1 < line.Length && line[close + 1] == '"')
            {
                close = line.IndexOf('"', close + 2); // "" is an escaped quote.
            }

            return close > 1 ? line[1..close].Replace("\"\"", "\"", StringComparison.Ordinal) : null;
        }

        int comma = line.IndexOf(',');
        string path = comma >= 0 ? line[..comma] : line;
        return path.Length == 0 ? null : path;
    }

    private static bool SafeExists(IDirectoryInfo directory)
    {
        try
        {
            return directory.Exists;
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return false;
        }
    }

    private static bool IsLink(IFileSystemInfo info)
    {
        try
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return true; // Can't tell: treat as a link and don't go in.
        }
    }

    private static bool IsReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;
}
