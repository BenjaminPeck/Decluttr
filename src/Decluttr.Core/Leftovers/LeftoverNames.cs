using System.Text.RegularExpressions;
using Decluttr.Core.Models;

namespace Decluttr.Core.Leftovers;

/// <summary>
/// Name matching for leftovers. Deliberately strict: names are compared whole (ignoring case,
/// spaces and punctuation), never as "contains", and generic names never match.
/// </summary>
public static partial class LeftoverNames
{
    /// <summary>Folder and key names too general to ever belong to one app.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.Ordinal)
    {
        "microsoft", "windows", "common", "commonfiles", "temp", "tmp", "programs", "programfiles", "programdata",
        "packages", "packagecache", "installer", "installers", "setup", "apps", "app", "application", "applications",
        "applicationdata", "appdata", "update", "updater", "updates", "cache", "caches", "data", "logs", "log",
        "config", "settings", "users", "user", "default", "public", "system", "system32", "drivers", "driver",
        "tools", "bin", "lib", "runtime", "local", "roaming", "locallow", "desktop", "documents", "downloads",
        "startmenu", "crashdumps", "crashreports", "d3dscache", "nvidia", "nvidiacorporation", "intel", "amd",
        "google", "mozilla", "adobe", "apple", "oracle", "realtek", "dell", "hp", "lenovo", "asus", "classes",
        "policies", "wow6432node", "clients", "registeredapplications", "odbc", "khronos", "partner", "description",
        "hardware", "sam", "security", "appdatalow", "software", "uninstall", "shared", "sharedfiles", "plugins",
        "fonts", "help", "support", "service", "services", "launcher", "client", "helper", "x64", "x86", "64bit", "32bit",
    };

    /// <summary>Lower-case letters and digits only: "Notepad++ (64-bit)" becomes "notepad64bit".</summary>
    public static string Compact(string name) =>
        new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static bool IsGeneric(string name)
    {
        string compact = Compact(name);
        return compact.Length < 3 || Generic.Contains(compact);
    }

    /// <summary>Whole-name match, ignoring case, spaces and punctuation.</summary>
    public static bool Same(string a, string b)
    {
        string ca = Compact(a);
        return ca.Length > 0 && ca == Compact(b);
    }

    /// <summary>
    /// Names the app's own folders and keys might have: its name, its name without a version or
    /// architecture suffix, and its install folder's name. Generic names are left out.
    /// </summary>
    public static IReadOnlyList<string> AppNames(InstalledItem item)
    {
        var names = new List<string> { item.Name };

        string stripped = item.Name;
        for (int i = 0; i < 4; i++)
        {
            string next = Suffix().Replace(stripped, string.Empty).Trim();
            if (next == stripped || next.Length == 0)
            {
                break;
            }

            stripped = next;
        }

        names.Add(stripped);

        if (item.InstallLocation is { Length: > 3 } location)
        {
            names.Add(Path.GetFileName(location.TrimEnd('\\')));
        }

        return names
            .Where(n => !string.IsNullOrWhiteSpace(n) && !IsGeneric(n))
            .DistinctBy(Compact)
            .ToList();
    }

    /// <summary>The publisher without company suffixes ("Vendor, Inc." becomes "Vendor"), or null if it's missing or generic.</summary>
    public static string? Publisher(InstalledItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Publisher))
        {
            return null;
        }

        string name = CompanySuffix().Replace(item.Publisher.Trim(), string.Empty).Trim().TrimEnd(',', '.').Trim();
        return name.Length == 0 || IsGeneric(name) ? null : name;
    }

    /// <summary>
    /// The publisher as written and without its company suffix ("Acme Co" and "Acme"), since
    /// folders and keys use either. Generic forms are left out.
    /// </summary>
    public static IReadOnlyList<string> Publishers(InstalledItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Publisher))
        {
            return [];
        }

        string full = item.Publisher.Trim().TrimEnd(',', '.').Trim();
        return new[] { full, Publisher(item) }
            .Where(p => !string.IsNullOrWhiteSpace(p) && !IsGeneric(p!))
            .Select(p => p!)
            .DistinctBy(Compact)
            .ToList();
    }

    // " 1.2.3", " v2", " (x64)", " 64-bit", " - 2024" and similar at the end of a name.
    [GeneratedRegex(@"(\s*[-–]\s*|\s+)(v?\d+(\.\d+)*[a-z]?|\(?(x64|x86|amd64|arm64|64[- ]?bit|32[- ]?bit)\)?|\([^)]*\))$", RegexOptions.IgnoreCase)]
    private static partial Regex Suffix();

    [GeneratedRegex(@"[,\s]+(inc|incorporated|ltd|limited|llc|gmbh|corp|corporation|co|company|s\.?r\.?o|ab|b\.?v|ag|sa|pty|plc|oy)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex CompanySuffix();
}
