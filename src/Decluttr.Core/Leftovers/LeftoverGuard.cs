using System.Text.RegularExpressions;
using Decluttr.Core.IO;
using Decluttr.Core.Safety;
using Decluttr.Core.Scanning;
using Microsoft.Win32;

namespace Decluttr.Core.Leftovers;

/// <summary>
/// The hard rules every leftover must pass, both when it's found and again just before it's
/// deleted. Returns why something must not be deleted, or null if it may be.
/// These rules don't depend on what's installed: they stop a bad match from ever reaching
/// Windows, Program Files, the AppData roots, Microsoft's folders or the wider registry.
/// </summary>
public sealed partial class LeftoverGuard
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
    private const string UninstallKey32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\";

    private readonly ScanEnvironment _environment;
    private readonly ProtectedFolders _protected;
    private readonly IReadOnlyList<string> _folderRoots;
    private readonly IReadOnlyList<string> _shortcutRoots;
    private readonly string _packages;
    private readonly string _windowsApps;

    public LeftoverGuard(ScanEnvironment environment)
    {
        _environment = environment;
        _protected = new ProtectedFolders(environment);
        _packages = PathUtil.Normalize(Path.Combine(environment.LocalAppData, "Packages"));
        _windowsApps = PathUtil.Normalize(Path.Combine(environment.ProgramFiles, "WindowsApps"));
        _shortcutRoots = new[] { environment.StartMenuPrograms, environment.CommonStartMenuPrograms, environment.Desktop, environment.CommonDesktop }
            .Select(PathUtil.Normalize)
            .ToList();

        // Folders may only be deleted from inside these, never the roots themselves.
        _folderRoots = new[]
        {
            environment.ProgramFiles,
            environment.ProgramFilesX86,
            environment.ProgramData,
            environment.AppData,
            environment.LocalAppData,
            environment.LocalLow,
            Path.Combine(environment.LocalAppData, "Programs"),
            Path.Combine(environment.LocalAppData, "Packages"),
            environment.StartMenuPrograms,
            environment.CommonStartMenuPrograms,
        }
        .Select(PathUtil.Normalize)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    }

    public ProtectedFolders ProtectedFolders => _protected;

    /// <summary>Why <paramref name="leftover"/> must not be deleted, or null if it may be.</summary>
    public string? Check(Leftover leftover) => leftover.Kind switch
    {
        LeftoverKind.Folder => CheckFolder(leftover.Path),
        LeftoverKind.File => CheckFile(leftover.Path),
        LeftoverKind.Shortcut => CheckShortcut(leftover.Path),
        LeftoverKind.RegistryKey => leftover.Registry is { } r ? CheckSoftwareKey(r) : "No registry location.",
        LeftoverKind.UninstallEntry => leftover.Registry is { } u ? CheckUninstallEntry(u) : "No registry location.",
        LeftoverKind.StorePackage => CheckStorePackage(leftover.Path, leftover.PackageFullName),
        _ => "Unknown kind of leftover.",
    };

    /// <summary>A Store package folder: directly inside WindowsApps and named exactly as its package.</summary>
    public string? CheckStorePackage(string path, string? packageFullName)
    {
        if (CheckLocalPath(path) is string problem)
        {
            return problem;
        }

        string normalized = PathUtil.Normalize(path);
        if (!PathUtil.AreSame(Path.GetDirectoryName(normalized) ?? string.Empty, _windowsApps))
        {
            return "It's not a package folder directly inside WindowsApps.";
        }

        string leaf = Path.GetFileName(normalized);
        return packageFullName is not null
            && leaf.Equals(packageFullName, StringComparison.OrdinalIgnoreCase)
            && Uninstall.StorePackageRemover.IsPackageFullName(packageFullName)
                ? null
                : "Its name isn't a Store package's name.";
    }

    public string? CheckFolder(string path)
    {
        if (CheckLocalPath(path) is string problem)
        {
            return problem;
        }

        // The most specific root the folder is inside.
        string? root = _folderRoots
            .Where(r => PathUtil.IsStrictlyUnder(path, r))
            .OrderByDescending(r => r.Length)
            .FirstOrDefault();
        if (root is null)
        {
            return "It's not inside Program Files, ProgramData, AppData or the Start menu.";
        }

        if (PathUtil.IsSameOrUnder(path, _windowsApps))
        {
            return "Windows manages WindowsApps. Decluttr removes these files by removing the app's package instead.";
        }

        if (PathUtil.AreSame(root, _packages) && !PathUtil.AreSame(Path.GetDirectoryName(PathUtil.Normalize(path)) ?? string.Empty, _packages))
        {
            return "Only a whole Store app data folder can be removed from Packages.";
        }

        if (!IsShortcutRoot(root) && HasMicrosoftSegment(path, root))
        {
            return "It's inside a Microsoft folder.";
        }

        return null;
    }

    public string? CheckFile(string path)
    {
        if (CheckLocalPath(path) is string problem)
        {
            return problem;
        }

        string? parent = Path.GetDirectoryName(PathUtil.Normalize(path));
        if (parent is null || PathUtil.IsVolumeRoot(parent))
        {
            return "It's at the top of a drive.";
        }

        if (_protected.IsProtected(parent))
        {
            return "It's directly inside a system folder.";
        }

        if (PathUtil.Normalize(path).Split('\\').Any(s => s.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)))
        {
            return "It's inside a Microsoft folder.";
        }

        return null;
    }

    public string? CheckShortcut(string path)
    {
        if (CheckLocalPath(path) is string problem)
        {
            return problem;
        }

        string extension = Path.GetExtension(path);
        if (!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
        {
            return "It isn't a shortcut.";
        }

        return _shortcutRoots.Any(r => PathUtil.IsStrictlyUnder(path, r))
            ? null
            : "It's not in the Start menu or on a desktop.";
    }

    public string? CheckSoftwareKey(RegistryLocation location)
    {
        if (CheckHive(location) is string problem)
        {
            return problem;
        }

        string[] parts = location.KeyPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase))
        {
            return "Only keys inside SOFTWARE can be removed.";
        }

        if (location.KeyPath.Contains("\\\\", StringComparison.Ordinal) || location.KeyPath.StartsWith('\\'))
        {
            return "The key path isn't valid.";
        }

        if (LeftoverNames.IsGeneric(parts[1]))
        {
            return $"SOFTWARE\\{parts[1]} is shared by many programs.";
        }

        return null;
    }

    public string? CheckUninstallEntry(RegistryLocation location)
    {
        if (CheckHive(location) is string problem)
        {
            return problem;
        }

        string path = location.KeyPath;
        string? name = path.StartsWith(UninstallKey, StringComparison.OrdinalIgnoreCase) ? path[UninstallKey.Length..]
            : path.StartsWith(UninstallKey32, StringComparison.OrdinalIgnoreCase) ? path[UninstallKey32.Length..]
            : null;

        return name is null || name.Length == 0 || name.Contains('\\')
            ? "It isn't an app's uninstall entry."
            : null;
    }

    private static string? CheckHive(RegistryLocation location) =>
        location.Hive is RegistryHive.CurrentUser or RegistryHive.LocalMachine
            ? null
            : "Only HKCU and HKLM keys can be removed.";

    private string? CheckLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !LocalPath().IsMatch(path))
        {
            return "It isn't a full path on a local drive.";
        }

        if (path.Contains("\\..", StringComparison.Ordinal) || path.Contains("\\.\\", StringComparison.Ordinal) || path.Contains('*') || path.Contains('?'))
        {
            return "The path isn't valid.";
        }

        if (_protected.IsProtected(path))
        {
            return "It's a system folder Decluttr never deletes.";
        }

        if (PathUtil.IsSameOrUnder(path, _environment.WindowsDirectory))
        {
            return "It's inside Windows.";
        }

        return null;
    }

    private bool IsShortcutRoot(string root) => _shortcutRoots.Any(r => PathUtil.AreSame(r, root));

    private static bool HasMicrosoftSegment(string path, string root)
    {
        string relative = PathUtil.Normalize(path)[(PathUtil.Normalize(root).Length + 1)..];
        return relative.Split('\\').Any(s => s.Equals("Microsoft", StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^[A-Za-z]:\\[^\\]")]
    private static partial Regex LocalPath();
}
