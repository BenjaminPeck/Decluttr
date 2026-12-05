using System.IO.Abstractions;
using Decluttr.Core.IO;
using Decluttr.Core.Models;
using Decluttr.Core.Registry;
using Decluttr.Core.Scanning;
using Decluttr.Core.Sizing;
using Microsoft.Win32;

namespace Decluttr.Core.Leftovers;

public enum LeftoverSearch
{
    /// <summary>The app was just uninstalled: look for everything it left behind.</summary>
    AfterUninstall,

    /// <summary>The app's install folder is gone but its entry is still listed: include the entry itself.</summary>
    OrphanedEntry,

    /// <summary>A program found on PATH: just its file.</summary>
    PathProgram,
}

public sealed record LeftoverTarget(InstalledItem Item, LeftoverSearch Search);

/// <summary>
/// Finds what apps left behind. Read-only. Anything shared with an app that's still installed,
/// any link, and anything the <see cref="LeftoverGuard"/> rejects comes back with a
/// <see cref="Leftover.KeepReason"/> (or isn't listed at all), so it can't be ticked.
/// </summary>
public sealed class LeftoverFinder
{
    private static readonly (RegistryHive Hive, RegistryView View)[] RegistryViews =
    [
        (RegistryHive.CurrentUser, RegistryView.Default),
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32),
    ];

    private readonly IFileSystem _fileSystem;
    private readonly IRegistryReader _registry;
    private readonly IShortcutReader _shortcuts;
    private readonly ScanEnvironment _environment;
    private readonly LeftoverGuard _guard;
    private readonly FolderMeasurer _measurer;

    public LeftoverFinder(IFileSystem fileSystem, IRegistryReader registry, IShortcutReader shortcuts, ScanEnvironment environment, LeftoverGuard guard)
    {
        _fileSystem = fileSystem;
        _registry = registry;
        _shortcuts = shortcuts;
        _environment = environment;
        _guard = guard;
        _measurer = new FolderMeasurer(fileSystem);
    }

    /// <param name="installed">Everything installed now. The targets themselves are ignored in it.</param>
    public IReadOnlyList<Leftover> Find(IReadOnlyList<LeftoverTarget> targets, IReadOnlyList<InstalledItem> installed, CancellationToken cancellationToken)
    {
        var targetIds = targets.Select(t => t.Item.Id).ToHashSet(StringComparer.Ordinal);
        List<InstalledItem> others = installed.Where(i => !targetIds.Contains(i.Id)).ToList();
        IReadOnlyList<(string Shortcut, string? Target)> shortcutIndex = IndexShortcuts();

        var found = new List<Leftover>();
        foreach (LeftoverTarget target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            found.AddRange(Candidates(target, shortcutIndex));
        }

        List<Leftover> unique = found
            .GroupBy(l => l.Registry?.Display ?? PathUtil.Normalize(l.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(l => l.Confidence).First())
            .ToList();

        var candidatePaths = unique.Select(l => PathUtil.Normalize(l.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checkedLeftovers = new List<Leftover>();
        foreach (Leftover leftover in unique)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A guard reason found earlier wins; otherwise check for links and sharing.
            string? keep = leftover.KeepReason ?? KeepReason(leftover, others, shortcutIndex, candidatePaths);
            checkedLeftovers.Add(leftover with { KeepReason = keep, SizeBytes = Measure(leftover, cancellationToken) });
        }

        // A folder that will be removed anyway covers what's inside it.
        List<Leftover> folders = checkedLeftovers.Where(l => l.Kind == LeftoverKind.Folder && l.CanRemove).ToList();
        return checkedLeftovers
            .Where(l => l.Registry is not null || !folders.Any(f => f != l && f.Confidence >= l.Confidence && PathUtil.IsStrictlyUnder(l.Path, f.Path)))
            .OrderBy(l => l.ItemName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(l => KindOrder(l.Kind))
            .ThenByDescending(l => l.Confidence)
            .ThenBy(l => l.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Checked again just before deleting, against what's installed then: why the leftover must
    /// now be kept, or null.
    /// </summary>
    public string? Recheck(Leftover leftover, IReadOnlyList<InstalledItem> installed, IReadOnlyCollection<Leftover> approved)
    {
        if (_guard.Check(leftover) is string guard)
        {
            return guard;
        }

        if (IsLink(leftover))
        {
            return "It's a link to somewhere else. Decluttr never follows links.";
        }

        var approvedIds = approved.Select(a => a.ItemId).ToHashSet(StringComparer.Ordinal);
        List<InstalledItem> others = installed.Where(i => !approvedIds.Contains(i.Id)).ToList();
        var candidatePaths = approved.Select(a => PathUtil.Normalize(a.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return SharedReason(leftover, others, IndexShortcuts(), candidatePaths);
    }

    private IEnumerable<Leftover> Candidates(LeftoverTarget target, IReadOnlyList<(string Shortcut, string? Target)> shortcutIndex)
    {
        InstalledItem item = target.Item;
        Leftover Make(LeftoverKind kind, string path, string reason, LeftoverConfidence confidence, RegistryLocation? registry = null) => new()
        {
            ItemId = item.Id,
            ItemName = item.Name,
            Kind = kind,
            Path = registry?.Display ?? path,
            Reason = reason,
            Confidence = confidence,
            Registry = registry,
        };

        if (target.Search == LeftoverSearch.PathProgram)
        {
            if (item.ExecutablePath is string exe && _fileSystem.File.Exists(exe))
            {
                Leftover file = Make(LeftoverKind.File, PathUtil.Normalize(exe), "The program file found on PATH.", LeftoverConfidence.High);
                yield return file with { KeepReason = _guard.Check(file) };
            }

            yield break;
        }

        string? installFolder = InstallFolder(item);
        if (installFolder is not null && _fileSystem.Directory.Exists(installFolder))
        {
            yield return InstallFolderLeftover(installFolder, Make);
        }

        if (item.Store?.PackageFamilyName is string family)
        {
            string data = Path.Combine(_environment.LocalAppData, "Packages", family);
            if (_fileSystem.Directory.Exists(data))
            {
                Leftover folder = Make(LeftoverKind.Folder, data, "Its Store app data.", LeftoverConfidence.High);
                yield return folder with { KeepReason = _guard.Check(folder) };
            }
        }

        if (target.Search == LeftoverSearch.OrphanedEntry && item.Win32 is { } win32
            && _registry.KeyExists(win32.Hive, win32.View, win32.KeyPath))
        {
            Leftover entry = Make(LeftoverKind.UninstallEntry, string.Empty, "Its entry in Installed apps, left behind after the app's files went.",
                LeftoverConfidence.High, new RegistryLocation(win32.Hive, win32.View, win32.KeyPath));
            yield return entry with { KeepReason = _guard.Check(entry) };
        }

        if (item.Source != InstallSource.Win32)
        {
            yield break; // Name searches are only reliable for classic desktop apps.
        }

        IReadOnlyList<string> names = LeftoverNames.AppNames(item);
        IReadOnlyList<string> publishers = LeftoverNames.Publishers(item);
        if (names.Count == 0)
        {
            yield break;
        }

        foreach ((string root, string label) in NameSearchRoots())
        {
            foreach (string folder in SubFolders(root))
            {
                string leaf = Path.GetFileName(folder);
                if (names.Any(n => LeftoverNames.Same(n, leaf)))
                {
                    Leftover candidate = Make(LeftoverKind.Folder, folder, $"Folder in {label} with the app's name.", LeftoverConfidence.Medium);
                    if (_guard.Check(candidate) is null)
                    {
                        yield return candidate;
                    }
                }

                if (publishers.Any(p => LeftoverNames.Same(p, leaf)))
                {
                    foreach (string inner in SubFolders(folder))
                    {
                        if (names.Any(n => LeftoverNames.Same(n, Path.GetFileName(inner))))
                        {
                            Leftover candidate = Make(LeftoverKind.Folder, inner, $"Folder in {label} under the publisher's name.", LeftoverConfidence.High);
                            if (_guard.Check(candidate) is null)
                            {
                                yield return candidate;
                            }
                        }
                    }
                }
            }
        }

        foreach ((string shortcut, string? linkTarget) in shortcutIndex)
        {
            Leftover? candidate = null;
            if (installFolder is not null && linkTarget is not null && PathUtil.IsSameOrUnder(linkTarget, installFolder))
            {
                candidate = Make(LeftoverKind.Shortcut, shortcut, "Shortcut into its install folder.", LeftoverConfidence.High);
            }
            else if (names.Any(n => LeftoverNames.Same(n, Path.GetFileNameWithoutExtension(shortcut))) && (linkTarget is null || !Exists(linkTarget)))
            {
                candidate = Make(LeftoverKind.Shortcut, shortcut, "Shortcut with the app's name that no longer opens anything.", LeftoverConfidence.Medium);
            }

            if (candidate is not null && _guard.Check(candidate) is null)
            {
                yield return candidate;
            }
        }

        foreach ((RegistryHive hive, RegistryView view) in RegistryViews)
        {
            foreach (string key in _registry.GetSubKeyNames(hive, view, "SOFTWARE"))
            {
                if (names.Any(n => LeftoverNames.Same(n, key)))
                {
                    var location = new RegistryLocation(hive, view, $@"SOFTWARE\{key}");
                    Leftover candidate = Make(LeftoverKind.RegistryKey, string.Empty, "Registry key with the app's name.", LeftoverConfidence.Medium, location);
                    if (_guard.Check(candidate) is null)
                    {
                        yield return candidate;
                    }
                }

                if (publishers.Any(p => LeftoverNames.Same(p, key)))
                {
                    foreach (string inner in _registry.GetSubKeyNames(hive, view, $@"SOFTWARE\{key}"))
                    {
                        if (names.Any(n => LeftoverNames.Same(n, inner)))
                        {
                            var location = new RegistryLocation(hive, view, $@"SOFTWARE\{key}\{inner}");
                            Leftover candidate = Make(LeftoverKind.RegistryKey, string.Empty, "Registry key under the publisher's name.", LeftoverConfidence.High, location);
                            if (_guard.Check(candidate) is null)
                            {
                                yield return candidate;
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The install folder. A Store package's folder in WindowsApps is removed through its package,
    /// so Windows deletes it; anything else in WindowsApps is left to Windows.
    /// </summary>
    private Leftover InstallFolderLeftover(string installFolder, Func<LeftoverKind, string, string, LeftoverConfidence, RegistryLocation?, Leftover> make)
    {
        string leaf = Path.GetFileName(PathUtil.Normalize(installFolder));
        string windowsApps = Path.Combine(_environment.ProgramFiles, "WindowsApps");
        if (PathUtil.IsStrictlyUnder(installFolder, windowsApps) && Uninstall.StorePackageRemover.IsPackageFullName(leaf))
        {
            Leftover package = make(LeftoverKind.StorePackage, installFolder,
                "Its package files. Windows keeps them until the app is removed for every account, then deletes them itself.",
                LeftoverConfidence.High, null) with { PackageFullName = leaf };
            return package with { KeepReason = _guard.Check(package) };
        }

        Leftover folder = make(LeftoverKind.Folder, installFolder, "What's left of its install folder.", LeftoverConfidence.High, null);
        return folder with { KeepReason = _guard.Check(folder) };
    }

    private string? KeepReason(Leftover leftover, IReadOnlyList<InstalledItem> others, IReadOnlyList<(string Shortcut, string? Target)> shortcutIndex, IReadOnlySet<string> candidatePaths)
    {
        if (IsLink(leftover))
        {
            return "It's a link to somewhere else. Decluttr never follows links.";
        }

        return SharedReason(leftover, others, shortcutIndex, candidatePaths);
    }

    /// <summary>Why the leftover is shared with something still installed, or null.</summary>
    private string? SharedReason(Leftover leftover, IReadOnlyList<InstalledItem> others, IReadOnlyList<(string Shortcut, string? Target)> shortcutIndex, IReadOnlySet<string> candidatePaths)
    {
        switch (leftover.Kind)
        {
            case LeftoverKind.StorePackage:
            {
                string? family = leftover.PackageFullName is { } name ? Uninstall.StorePackageRemover.FamilyOf(name) : null;
                InstalledItem? user = others.FirstOrDefault(o => family is not null
                    && string.Equals(o.Store?.PackageFamilyName, family, StringComparison.OrdinalIgnoreCase));
                return user is null ? null : $"Still installed: {user.Name} uses this package. Uninstall it from the list instead.";
            }

            case LeftoverKind.Folder:
            {
                string leaf = Path.GetFileName(PathUtil.Normalize(leftover.Path));
                foreach (InstalledItem other in others)
                {
                    foreach (string location in Locations(other))
                    {
                        if (PathUtil.IsSameOrUnder(location, leftover.Path))
                        {
                            return $"Shared: {other.Name} is installed in it.";
                        }

                        if (PathUtil.IsStrictlyUnder(leftover.Path, location))
                        {
                            return $"Shared: it's inside {other.Name}'s folder.";
                        }
                    }

                    if (LeftoverNames.AppNames(other).Any(n => LeftoverNames.Same(n, leaf)))
                    {
                        return $"Shared: {other.Name} has the same name.";
                    }
                }

                foreach (string sub in SubFolders(leftover.Path))
                {
                    string subLeaf = Path.GetFileName(sub);
                    if (others.FirstOrDefault(o => LeftoverNames.AppNames(o).Any(n => LeftoverNames.Same(n, subLeaf))) is { } owner)
                    {
                        return $"Shared: it holds a folder for {owner.Name}.";
                    }
                }

                foreach ((string shortcut, string? target) in shortcutIndex)
                {
                    if (target is not null
                        && PathUtil.IsSameOrUnder(target, leftover.Path)
                        && !PathUtil.IsStrictlyUnder(shortcut, leftover.Path)
                        && !candidatePaths.Contains(PathUtil.Normalize(shortcut))
                        && Exists(target))
                    {
                        return $"Shared: the shortcut \"{Path.GetFileNameWithoutExtension(shortcut)}\" still opens something in it.";
                    }
                }

                return null;
            }

            case LeftoverKind.File:
                foreach (InstalledItem other in others)
                {
                    if (other.ExecutablePath is string exe && PathUtil.AreSame(exe, leftover.Path))
                    {
                        return $"Shared: {other.Name} uses it.";
                    }

                    if (Locations(other).Any(l => PathUtil.IsStrictlyUnder(leftover.Path, l)))
                    {
                        return $"Shared: it's part of {other.Name}.";
                    }
                }

                return null;

            case LeftoverKind.Shortcut:
            {
                string? target = _shortcuts.GetTarget(leftover.Path);
                if (target is not null && others.FirstOrDefault(o => Locations(o).Any(l => PathUtil.IsSameOrUnder(target, l))) is { } opens)
                {
                    return $"Shared: it opens {opens.Name}.";
                }

                return null;
            }

            case LeftoverKind.RegistryKey:
            {
                string leaf = leftover.Registry!.KeyPath.Split('\\')[^1];
                foreach (InstalledItem other in others)
                {
                    if (LeftoverNames.AppNames(other).Any(n => LeftoverNames.Same(n, leaf))
                        || LeftoverNames.Publishers(other).Any(p => LeftoverNames.Same(p, leaf)))
                    {
                        return $"Shared: {other.Name} may use it.";
                    }
                }

                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>Folders and files an installed item uses, other than system folders.</summary>
    private IEnumerable<string> Locations(InstalledItem item)
    {
        IEnumerable<string?> raw =
        [
            item.InstallLocation,
            item.ExecutablePath is string exe ? Path.GetDirectoryName(exe) : null,
            item.Package?.SharedLocation,
            item.Package?.ToolPath is string tool ? Path.GetDirectoryName(tool) : null,
            item.Store?.PackageFamilyName is string family ? Path.Combine(_environment.LocalAppData, "Packages", family) : null,
        ];

        return raw
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => PathUtil.Normalize(p!))
            .Where(p => !_guard.ProtectedFolders.IsProtected(p));
    }

    private string? InstallFolder(InstalledItem item)
    {
        if (item.InstallLocation is not { Length: > 3 } location || item.Package?.SharedLocation is not null)
        {
            return null;
        }

        string folder = PathUtil.Normalize(location);
        return _guard.ProtectedFolders.IsProtected(folder) ? null : folder;
    }

    private IEnumerable<(string Root, string Label)> NameSearchRoots() =>
    [
        (_environment.AppData, @"AppData\Roaming"),
        (_environment.LocalAppData, @"AppData\Local"),
        (_environment.LocalLow, @"AppData\LocalLow"),
        (Path.Combine(_environment.LocalAppData, "Programs"), @"AppData\Local\Programs"),
        (_environment.ProgramData, "ProgramData"),
        (_environment.ProgramFiles, "Program Files"),
        (_environment.ProgramFilesX86, "Program Files (x86)"),
        (_environment.StartMenuPrograms, "the Start menu"),
        (_environment.CommonStartMenuPrograms, "the Start menu"),
    ];

    /// <summary>Every shortcut in the Start menu (all levels) and on the desktops (top level), with its target.</summary>
    private IReadOnlyList<(string Shortcut, string? Target)> IndexShortcuts()
    {
        var shortcuts = new List<string>();
        foreach (string root in new[] { _environment.StartMenuPrograms, _environment.CommonStartMenuPrograms })
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string folder = pending.Pop();
                shortcuts.AddRange(Files(folder, "*.lnk"));
                foreach (string sub in SubFolders(folder))
                {
                    pending.Push(sub);
                }
            }
        }

        foreach (string desktop in new[] { _environment.Desktop, _environment.CommonDesktop })
        {
            shortcuts.AddRange(Files(desktop, "*.lnk"));
        }

        return shortcuts
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s => (s, _shortcuts.GetTarget(s) is string t ? PathUtil.Normalize(t) : null))
            .ToList();
    }

    /// <summary>Subfolders, skipping links. Empty if the folder can't be read.</summary>
    private IEnumerable<string> SubFolders(string folder)
    {
        try
        {
            if (!_fileSystem.Directory.Exists(folder))
            {
                return [];
            }

            return _fileSystem.DirectoryInfo.New(folder).GetDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => PathUtil.Normalize(d.FullName))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private IEnumerable<string> Files(string folder, string pattern)
    {
        try
        {
            return _fileSystem.Directory.Exists(folder)
                ? _fileSystem.Directory.GetFiles(folder, pattern, SearchOption.TopDirectoryOnly)
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private bool Exists(string path) => _fileSystem.File.Exists(path) || _fileSystem.Directory.Exists(path);

    private bool IsLink(Leftover leftover)
    {
        if (leftover.Registry is not null)
        {
            return false;
        }

        try
        {
            return Exists(leftover.Path) && _fileSystem.File.GetAttributes(leftover.Path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private long? Measure(Leftover leftover, CancellationToken cancellationToken) => leftover.Kind switch
    {
        LeftoverKind.Folder or LeftoverKind.StorePackage when !IsLink(leftover) => _measurer.MeasureFolder(leftover.Path, [], cancellationToken).Bytes,
        LeftoverKind.File or LeftoverKind.Shortcut => _measurer.MeasureFile(leftover.Path).Bytes,
        _ => null,
    };

    private static int KindOrder(LeftoverKind kind) => kind switch
    {
        LeftoverKind.Folder or LeftoverKind.StorePackage => 0,
        LeftoverKind.File => 1,
        LeftoverKind.Shortcut => 2,
        LeftoverKind.UninstallEntry => 3,
        _ => 4,
    };
}
