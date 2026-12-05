using System.IO.Abstractions;
using System.Text.RegularExpressions;
using Decluttr.Core.Registry;
using Microsoft.Win32;

namespace Decluttr.Core.Scanning;

/// <summary>
/// Finds an icon for a Win32 app when its registry entry has none, or names a file that no longer
/// exists. Tries, in order: the registered icon, the icon Windows Installer stored for MSI
/// products, Steam's cached game icon, a Squirrel-style <c>app.ico</c>, an .exe in the install
/// folder whose name matches the app, and the uninstaller if it isn't a generic one.
/// Read-only: only checks that files exist.
/// </summary>
public sealed partial class Win32IconResolver
{
    private static readonly string[] GenericExePrefixes =
        ["unins", "uninst", "update", "setup", "install", "crash", "helper", "elevate", "notification", "squirrel"];

    private readonly IFileSystem _fileSystem;
    private readonly IRegistryReader _registry;

    public Win32IconResolver(IFileSystem fileSystem, IRegistryReader registry)
    {
        _fileSystem = fileSystem;
        _registry = registry;
    }

    public (string? Path, int Index) Resolve(
        string name, string? displayIconPath, int displayIconIndex, string? productCode, string? installLocation, string? uninstallString)
    {
        if (displayIconPath is not null && FileExists(displayIconPath))
        {
            return (displayIconPath, displayIconIndex);
        }

        string? found = MsiProductIcon(productCode)
            ?? SteamIcon(uninstallString)
            ?? FolderIcon(name, installLocation)
            ?? UninstallerExe(uninstallString);

        return (found, 0);
    }

    /// <summary>
    /// Windows Installer's "packed" form of a product code: the first three groups reversed,
    /// the rest with each pair of hex digits swapped.
    /// </summary>
    public static string? PackGuid(string? productCode)
    {
        if (productCode is null || !Guid.TryParse(productCode, out Guid guid))
        {
            return null;
        }

        string g = guid.ToString("N").ToUpperInvariant();
        static string Reverse(string s) => new(s.Reverse().ToArray());
        static string SwapPairs(string s) => string.Concat(Enumerable.Range(0, s.Length / 2).Select(i => $"{s[(i * 2) + 1]}{s[i * 2]}"));

        return Reverse(g[..8]) + Reverse(g[8..12]) + Reverse(g[12..16]) + SwapPairs(g[16..]);
    }

    private string? MsiProductIcon(string? productCode)
    {
        if (PackGuid(productCode) is not string packed)
        {
            return null;
        }

        (RegistryHive Hive, string Path)[] places =
        [
            (RegistryHive.LocalMachine, @"SOFTWARE\Classes\Installer\Products\" + packed),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Installer\Products\" + packed),
        ];

        foreach ((RegistryHive hive, string path) in places)
        {
            if (_registry.GetValues(hive, RegistryView.Registry64, path) is { } values
                && values.TryGetValue("ProductIcon", out object? value)
                && value is string icon)
            {
                (string? iconPath, _) = Win32AppScanner.ParseIconLocation(icon);
                if (iconPath is not null && FileExists(iconPath))
                {
                    return iconPath;
                }
            }
        }

        return null;
    }

    /// <summary>Steam games uninstall via <c>steam.exe steam://uninstall/&lt;id&gt;</c>; Steam caches a small icon per game.</summary>
    private string? SteamIcon(string? uninstallString)
    {
        Match match = SteamUninstall().Match(uninstallString ?? string.Empty);
        if (!match.Success || ExecutableOf(uninstallString) is not string steamExe)
        {
            return null;
        }

        string? steamDir = _fileSystem.Path.GetDirectoryName(steamExe);
        if (steamDir is null)
        {
            return null;
        }

        string appId = match.Groups["id"].Value;
        string cache = _fileSystem.Path.Combine(steamDir, "appcache", "librarycache");

        // Older Steam: librarycache\<id>_icon.jpg. Newer: librarycache\<id>\<sha1>.jpg.
        string legacy = _fileSystem.Path.Combine(cache, appId + "_icon.jpg");
        if (FileExists(legacy))
        {
            return legacy;
        }

        return SafeFiles(_fileSystem.Path.Combine(cache, appId), "*.jpg")
            .FirstOrDefault(f => Sha1Name().IsMatch(_fileSystem.Path.GetFileNameWithoutExtension(f)));
    }

    private string? FolderIcon(string name, string? installLocation)
    {
        if (installLocation is null || installLocation.Length <= 3 || !DirectoryExists(installLocation))
        {
            return null;
        }

        // Squirrel installers (Discord, Slack, Teams classic…) put the app icon here.
        string appIco = _fileSystem.Path.Combine(installLocation, "app.ico");
        if (FileExists(appIco))
        {
            return appIco;
        }

        string appKey = InventoryService.NormalizeName(name);
        if (appKey.Length == 0)
        {
            return null;
        }

        // The install folder first, then one level down (e.g. "Acrobat DC\Acrobat\Acrobat.exe").
        IEnumerable<string> exes = SafeFiles(installLocation, "*.exe")
            .Concat(SafeDirectories(installLocation).SelectMany(d => SafeFiles(d, "*.exe")));

        return exes
            .Select(exe => (Exe: exe, Key: InventoryService.NormalizeName(_fileSystem.Path.GetFileNameWithoutExtension(exe))))
            .Where(x => x.Key.Length >= 3 && !IsGenericExe(x.Key) && (appKey.Contains(x.Key, StringComparison.Ordinal) || x.Key.Contains(appKey, StringComparison.Ordinal)))
            .Select(x => x.Exe)
            .FirstOrDefault();
    }

    private string? UninstallerExe(string? uninstallString)
    {
        if (ExecutableOf(uninstallString) is not string exe)
        {
            return null;
        }

        string fileName = _fileSystem.Path.GetFileNameWithoutExtension(exe);
        if (fileName.Equals("msiexec", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("rundll32", StringComparison.OrdinalIgnoreCase)
            || IsGenericExe(InventoryService.NormalizeName(fileName)))
        {
            return null;
        }

        return FileExists(exe) ? exe : null;
    }

    /// <summary>The program part of a command line: quoted, or up to the first ".exe".</summary>
    internal static string? ExecutableOf(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        string text = commandLine.Trim();
        if (text.StartsWith('"'))
        {
            int close = text.IndexOf('"', 1);
            return close > 1 ? text[1..close] : null;
        }

        int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : null;
    }

    private static bool IsGenericExe(string normalizedName) =>
        GenericExePrefixes.Any(p => normalizedName.StartsWith(p, StringComparison.Ordinal));

    private bool FileExists(string path)
    {
        try
        {
            return _fileSystem.File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private IEnumerable<string> SafeFiles(string directory, string pattern)
    {
        try
        {
            return _fileSystem.Directory.Exists(directory)
                ? _fileSystem.Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private IEnumerable<string> SafeDirectories(string directory)
    {
        try
        {
            return _fileSystem.Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"steam://uninstall/(?<id>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SteamUninstall();

    [GeneratedRegex(@"^[0-9a-fA-F]{40}$")]
    private static partial Regex Sha1Name();
}
