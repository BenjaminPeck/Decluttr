using System.Globalization;
using System.Text.RegularExpressions;
using Decluttr.Core.Models;
using Decluttr.Core.Registry;
using Microsoft.Win32;

namespace Decluttr.Core.Scanning;

/// <summary>
/// Finds desktop (Win32) apps from the registry uninstall keys, using the same rules as
/// Windows' "Programs and Features": entries need a name and a way to uninstall, and system
/// components, updates and patches are left out.
/// </summary>
public sealed partial class Win32AppScanner : IAppScanner
{
    public const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Where apps register, in priority order (used to pick a winner for duplicates).</summary>
    internal static readonly (RegistryHive Hive, RegistryView View)[] Locations =
    [
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32), // HKLM\SOFTWARE\WOW6432Node
        (RegistryHive.CurrentUser, RegistryView.Default),
    ];

    private static readonly string[] DateFormats =
        ["yyyyMMdd", "yyyy-MM-dd", "yyyy/MM/dd", "M/d/yyyy", "MM/dd/yyyy", "d/M/yyyy", "dd.MM.yyyy"];

    private readonly IRegistryReader _registry;
    private readonly Func<DateOnly> _today;
    private readonly Win32IconResolver? _icons;

    /// <param name="icons">Finds icons for entries without a usable DisplayIcon; <c>null</c> uses DisplayIcon only.</param>
    public Win32AppScanner(IRegistryReader registry, Func<DateOnly>? today = null, Win32IconResolver? icons = null)
    {
        _registry = registry;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _icons = icons;
    }

    public string Name => "Win32 registry";

    public Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Scan(cancellationToken), cancellationToken);

    internal IReadOnlyList<InstalledItem> Scan(CancellationToken cancellationToken)
    {
        var results = new List<InstalledItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((RegistryHive hive, RegistryView view) in Locations)
        {
            foreach (string keyName in _registry.GetSubKeyNames(hive, view, UninstallPath))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string keyPath = UninstallPath + "\\" + keyName;
                IReadOnlyDictionary<string, object?>? values = _registry.GetValues(hive, view, keyPath);
                if (values is null)
                {
                    continue;
                }

                InstalledItem? item = TryCreateItem(hive, view, keyName, keyPath, values);
                if (item is null)
                {
                    continue;
                }

                // The same app can be registered in more than one place (e.g. both registry views).
                string identity = $"{item.Name}|{item.Version}|{item.Publisher}";
                if (seen.Add(identity))
                {
                    results.Add(item);
                }
            }
        }

        return results;
    }

    internal InstalledItem? TryCreateItem(
        RegistryHive hive, RegistryView view, string keyName, string keyPath, IReadOnlyDictionary<string, object?> values)
    {
        string? name = GetString(values, "DisplayName");
        if (name is null)
        {
            return null;
        }

        // Hidden from Programs and Features on purpose: system components, updates and patches.
        if (GetInt(values, "SystemComponent") == 1
            || GetString(values, "ParentKeyName") is not null
            || GetString(values, "ReleaseType") is { } releaseType && IsUpdateReleaseType(releaseType)
            || HotfixKeyName().IsMatch(keyName))
        {
            return null;
        }

        string? uninstallString = GetString(values, "UninstallString");
        bool isWindowsInstaller = GetInt(values, "WindowsInstaller") == 1;
        if (uninstallString is null && !isWindowsInstaller)
        {
            return null; // Nothing to uninstall it with.
        }

        string? productCode = ProductCodeKeyName().IsMatch(keyName) ? keyName.ToUpperInvariant() : null;
        (string? iconPath, int iconIndex) = ParseIconLocation(GetString(values, "DisplayIcon"));
        string? installLocation = NormalizeFolder(GetString(values, "InstallLocation"));
        if (_icons is not null)
        {
            (iconPath, iconIndex) = _icons.Resolve(name, iconPath, iconIndex, productCode, installLocation, uninstallString);
        }

        return new InstalledItem
        {
            Id = $"win32:{HiveShortName(hive)}:{ViewShortName(view)}:{keyName}",
            Name = name,
            Source = InstallSource.Win32,
            Publisher = GetString(values, "Publisher"),
            Version = GetString(values, "DisplayVersion"),
            InstallDate = ParseInstallDate(GetString(values, "InstallDate"), _today()),
            InstallLocation = installLocation,
            EstimatedSizeBytes = GetInt(values, "EstimatedSize") is int kb and > 0 ? kb * 1024L : null,
            IconPath = iconPath,
            IconIndex = iconIndex,
            Win32 = new Win32Registration
            {
                Hive = hive,
                View = view,
                KeyPath = keyPath,
                KeyName = keyName,
                UninstallString = uninstallString,
                QuietUninstallString = GetString(values, "QuietUninstallString"),
                IsWindowsInstaller = isWindowsInstaller,
                ProductCode = productCode,
                NoRemove = GetInt(values, "NoRemove") == 1,
            },
        };
    }

    /// <summary>Parses registry InstallDate values; rejects dates before 1990 or in the future.</summary>
    internal static DateOnly? ParseInstallDate(string? value, DateOnly today)
    {
        if (value is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(value.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date)
            && date.Year >= 1990
            && date <= today.AddDays(1))
        {
            return date;
        }

        return null;
    }

    /// <summary>
    /// Splits a DisplayIcon value such as <c>"C:\App\app.exe",0</c>, <c>C:\App\app.exe,-101</c>
    /// or <c>C:\App\app.ico</c> into a path and an icon index.
    /// </summary>
    internal static (string? Path, int Index) ParseIconLocation(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return (null, 0);
        }

        string text = value.Trim();
        string path;
        string? rest;

        if (text.StartsWith('"'))
        {
            int close = text.IndexOf('"', 1);
            path = close > 0 ? text[1..close] : text.Trim('"');
            rest = close > 0 ? text[(close + 1)..].TrimStart(' ', ',') : null;
        }
        else
        {
            int comma = text.LastIndexOf(',');
            if (comma > 0 && int.TryParse(text[(comma + 1)..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            {
                path = text[..comma];
                rest = text[(comma + 1)..];
            }
            else
            {
                path = text;
                rest = null;
            }
        }

        int index = int.TryParse(rest?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        path = Environment.ExpandEnvironmentVariables(path.Trim());
        return (path.Length == 0 ? null : path, index);
    }

    /// <summary>Removes surrounding quotes and a trailing backslash (except on drive roots like <c>C:\</c>).</summary>
    internal static string? NormalizeFolder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"').Trim());
        while (path.Length > 3 && (path.EndsWith('\\') || path.EndsWith('/')))
        {
            path = path[..^1];
        }

        return path.Length == 0 ? null : path;
    }

    private static bool IsUpdateReleaseType(string releaseType) =>
        releaseType.Contains("Update", StringComparison.OrdinalIgnoreCase)
        || releaseType.Contains("Hotfix", StringComparison.OrdinalIgnoreCase);

    private static string? GetString(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!values.TryGetValue(name, out object? value) || value is null)
        {
            return null;
        }

        string? text = value switch
        {
            string s => s,
            string[] lines => string.Join(' ', lines),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };

        text = text?.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static int? GetInt(IReadOnlyDictionary<string, object?> values, string name)
    {
        if (!values.TryGetValue(name, out object? value) || value is null)
        {
            return null;
        }

        return value switch
        {
            int i => i,
            long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
            string s when int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => null,
        };
    }

    private static string HiveShortName(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => "HKLM",
        RegistryHive.CurrentUser => "HKCU",
        _ => hive.ToString(),
    };

    private static string ViewShortName(RegistryView view) => view switch
    {
        RegistryView.Registry64 => "64",
        RegistryView.Registry32 => "32",
        _ => "default",
    };

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex ProductCodeKeyName();

    [GeneratedRegex(@"^KB\d{5,}", RegexOptions.IgnoreCase)]
    private static partial Regex HotfixKeyName();
}
