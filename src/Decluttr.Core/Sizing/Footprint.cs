using System.IO.Abstractions;
using System.Text.RegularExpressions;
using Decluttr.Core.IO;
using Decluttr.Core.Models;
using Decluttr.Core.Safety;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Sizing;

public enum FootprintKind
{
    /// <summary>A whole folder, minus <see cref="Footprint.Excluded"/> subfolders.</summary>
    Folder,

    /// <summary>One file.</summary>
    File,

    /// <summary>The files listed in a pip package's <c>*.dist-info\RECORD</c>; the path is the dist-info folder.</summary>
    PipRecord,
}

public sealed record FootprintPart(FootprintKind Kind, string Label, string Path);

/// <summary>
/// What counts towards an item's size: its parts, minus subfolders that belong to other items
/// in the list (so a launcher's folder doesn't also count the games installed inside it).
/// </summary>
public sealed record Footprint(IReadOnlyList<FootprintPart> Parts, IReadOnlyList<string> Excluded)
{
    public static Footprint None { get; } = new([], []);

    /// <summary>
    /// The install folder the item's registration names, when that folder doesn't exist
    /// (the app was probably removed or moved and its entry left behind).
    /// </summary>
    public string? MissingFolder { get; init; }

    /// <summary>Identifies the footprint, so a cached size is only reused for the same paths.</summary>
    public string Key => string.Join("|", Parts.Select(p => $"{p.Kind}:{PathUtil.Normalize(p.Path).ToLowerInvariant()}"))
        + "#" + string.Join("|", Excluded.Select(e => PathUtil.Normalize(e).ToLowerInvariant()).Order(StringComparer.Ordinal));
}

/// <summary>Works out which paths belong to an item. Read-only.</summary>
public sealed partial class FootprintBuilder
{
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;
    private readonly ProtectedFolders _protected;

    public FootprintBuilder(IFileSystem fileSystem, ScanEnvironment environment)
    {
        _fileSystem = fileSystem;
        _environment = environment;
        _protected = new ProtectedFolders(environment);
    }

    /// <summary>Footprints for every item, keyed by item id. Folders inside another item's folder are left out of it.</summary>
    public IReadOnlyDictionary<string, Footprint> BuildAll(IReadOnlyList<InstalledItem> items)
    {
        var ownFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (InstalledItem item in items)
        {
            if (OwnFolder(item) is string folder)
            {
                ownFolders[item.Id] = folder;
            }
        }

        var result = new Dictionary<string, Footprint>(StringComparer.Ordinal);
        foreach (InstalledItem item in items)
        {
            result[item.Id] = Build(item, ownFolders.TryGetValue(item.Id, out string? own) ? own : null, ownFolders);
        }

        return result;
    }

    private Footprint Build(InstalledItem item, string? ownFolder, IReadOnlyDictionary<string, string> ownFolders)
    {
        var parts = new List<FootprintPart>();

        switch (item.Source)
        {
            case InstallSource.Path:
                if (item.ExecutablePath is string exe && FileExists(exe))
                {
                    parts.Add(new FootprintPart(FootprintKind.File, "Program", exe));
                }

                break;

            case InstallSource.Pip:
                if (FindDistInfo(item) is string distInfo)
                {
                    parts.Add(new FootprintPart(FootprintKind.PipRecord, "Package files", distInfo));
                }

                break;

            default:
                if (ownFolder is string folder)
                {
                    parts.Add(new FootprintPart(FootprintKind.Folder, "Install folder", folder));
                }

                if (item.Store?.PackageFamilyName is string family)
                {
                    string data = Path.Combine(_environment.LocalAppData, "Packages", family);
                    if (DirectoryExists(data))
                    {
                        parts.Add(new FootprintPart(FootprintKind.Folder, "App data", data));
                    }
                }

                break;
        }

        if (parts.Count == 0)
        {
            return MissingInstallFolder(item) is string missing ? Footprint.None with { MissingFolder = missing } : Footprint.None;
        }

        List<string> folders = parts.Where(p => p.Kind == FootprintKind.Folder).Select(p => p.Path).ToList();
        List<string> excluded = ownFolders
            .Where(kv => kv.Key != item.Id)
            .Select(kv => kv.Value)
            .Where(other => folders.Any(f => PathUtil.IsStrictlyUnder(other, f)))
            .Select(PathUtil.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new Footprint(parts, excluded);
    }

    /// <summary>The item's install folder, if it has one that exists and isn't a protected system root.</summary>
    private string? OwnFolder(InstalledItem item)
    {
        if (item.Source is InstallSource.Path or InstallSource.Pip || item.InstallLocation is not string location)
        {
            return null;
        }

        string folder = PathUtil.Normalize(location);
        return _protected.IsProtected(folder) || !DirectoryExists(folder) ? null : folder;
    }

    private string? MissingInstallFolder(InstalledItem item)
    {
        if (item.Source is InstallSource.Path or InstallSource.Pip || item.InstallLocation is not string location)
        {
            return null;
        }

        string folder = PathUtil.Normalize(location);
        return !_protected.IsProtected(folder) && !DirectoryExists(folder) && !FileExists(folder) ? folder : null;
    }

    /// <summary>Finds <c>name-version.dist-info</c> in the package's site-packages folder.</summary>
    private string? FindDistInfo(InstalledItem item)
    {
        if (item.Package?.SharedLocation is not string sitePackages || !DirectoryExists(sitePackages))
        {
            return null;
        }

        string wanted = NormalizePipName(item.Name);
        List<string> matches;
        try
        {
            matches = _fileSystem.Directory.EnumerateDirectories(sitePackages, "*.dist-info")
                .Where(d =>
                {
                    string stem = _fileSystem.Path.GetFileName(d)[..^".dist-info".Length];
                    int dash = stem.LastIndexOf('-');
                    if (dash <= 0)
                    {
                        return false;
                    }

                    return NormalizePipName(stem[..dash]) == wanted
                        && (item.Version is null || string.Equals(stem[(dash + 1)..], item.Version, StringComparison.OrdinalIgnoreCase));
                })
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>PEP 503 name normalisation: case-insensitive, with runs of <c>-_.</c> treated as one.</summary>
    internal static string NormalizePipName(string name) => PipSeparators().Replace(name, "_").ToLowerInvariant();

    private bool FileExists(string path)
    {
        try
        {
            return _fileSystem.File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private bool DirectoryExists(string path)
    {
        try
        {
            return _fileSystem.Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    [GeneratedRegex("[-_.]+")]
    private static partial Regex PipSeparators();
}
