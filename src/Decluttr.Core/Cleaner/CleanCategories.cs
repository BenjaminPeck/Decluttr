using Decluttr.Core.Scanning;

namespace Decluttr.Core.Cleaner;

public enum CleanKind
{
    /// <summary>Files inside the category's folders; the folders themselves stay.</summary>
    FolderContents,

    /// <summary>Emptied through Windows' own Recycle Bin call.</summary>
    RecycleBin,
}

/// <summary>One thing the Storage Cleaner can clean. Its folders are fixed in code, never user input.</summary>
public sealed record CleanCategory
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Description { get; init; }

    public required string Glyph { get; init; }

    public CleanKind Kind { get; init; } = CleanKind.FolderContents;

    /// <summary>Only files inside these are deleted. Each must be in <see cref="CleanCategories.AllowedRoots"/>.</summary>
    public IReadOnlyList<string> Roots { get; init; } = [];

    /// <summary>File name patterns, e.g. <c>thumbcache_*.db</c>. Empty means every file.</summary>
    public IReadOnlyList<string> Patterns { get; init; } = [];

    /// <summary>Only look directly inside the roots, not in subfolders.</summary>
    public bool TopLevelOnly { get; init; }

    /// <summary>Files changed more recently than this are left alone (something may be using them).</summary>
    public TimeSpan MinimumAge { get; init; }

    public bool TickedByDefault { get; init; }

    /// <summary>Process names (without .exe) that must be closed first, e.g. a browser for its cache.</summary>
    public IReadOnlyList<string> MustBeClosed { get; init; } = [];
}

/// <summary>The fixed list of cleanable things, worked out from this PC's folders.</summary>
public static class CleanCategories
{
    public static readonly TimeSpan TempAge = TimeSpan.FromHours(24);

    public static IReadOnlyList<CleanCategory> For(ScanEnvironment env, IEnumerable<BrowserCache> browserCaches)
    {
        string local = env.LocalAppData;
        string windows = env.WindowsDirectory;
        var list = new List<CleanCategory>
        {
            new()
            {
                Id = "user-temp",
                Name = "Your temporary files",
                Description = "Files apps left in your temp folder. Only ones untouched for 24 hours.",
                Glyph = "",
                Roots = [Path.Combine(local, "Temp")],
                MinimumAge = TempAge,
                TickedByDefault = true,
            },
            new()
            {
                Id = "windows-temp",
                Name = "Windows temporary files",
                Description = "Files Windows and installers left in its temp folder. Only ones untouched for 24 hours.",
                Glyph = "",
                Roots = [Path.Combine(windows, "Temp")],
                MinimumAge = TempAge,
                TickedByDefault = true,
            },
            new()
            {
                Id = "windows-update",
                Name = "Windows Update downloads",
                Description = "Update files Windows has already downloaded. Windows downloads them again if it still needs them.",
                Glyph = "",
                Roots = [Path.Combine(windows, "SoftwareDistribution", "Download")],
                MinimumAge = TempAge,
                TickedByDefault = true,
            },
            new()
            {
                Id = "crash-reports",
                Name = "Crash dumps and error reports",
                Description = "Memory dumps and reports saved when apps crashed.",
                Glyph = "",
                Roots =
                [
                    Path.Combine(local, "CrashDumps"),
                    Path.Combine(local, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(local, "Microsoft", "Windows", "WER", "ReportQueue"),
                    Path.Combine(env.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(env.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue"),
                ],
                TickedByDefault = true,
            },
            new()
            {
                Id = "recycle-bin",
                Name = "Recycle Bin",
                Description = "Everything in the Recycle Bin, on every drive. It can't be restored afterwards.",
                Glyph = "",
                Kind = CleanKind.RecycleBin,
                TickedByDefault = true,
            },
            new()
            {
                Id = "thumbnails",
                Name = "Thumbnail and icon cache",
                Description = "Pictures Explorer keeps of your files and icons. It makes them again as you browse; ones in use are skipped.",
                Glyph = "",
                Roots = [Path.Combine(local, "Microsoft", "Windows", "Explorer")],
                Patterns = ["thumbcache_*.db", "iconcache_*.db"],
                TopLevelOnly = true,
            },
        };

        list.AddRange(browserCaches.Where(b => b.Folders.Count > 0).Select(BrowserCategory));
        return list;
    }

    /// <summary>
    /// Every folder a category may clean inside. Deletion refuses anything not under one of these,
    /// even if a category somehow named it.
    /// </summary>
    public static IReadOnlyList<string> AllowedRoots(ScanEnvironment env) =>
    [
        Path.Combine(env.LocalAppData, "Temp"),
        Path.Combine(env.WindowsDirectory, "Temp"),
        Path.Combine(env.WindowsDirectory, "SoftwareDistribution", "Download"),
        Path.Combine(env.LocalAppData, "CrashDumps"),
        Path.Combine(env.LocalAppData, "Microsoft", "Windows", "WER"),
        Path.Combine(env.ProgramData, "Microsoft", "Windows", "WER"),
        Path.Combine(env.LocalAppData, "Microsoft", "Windows", "Explorer"),
        Path.Combine(env.LocalAppData, "Google", "Chrome", "User Data"),
        Path.Combine(env.LocalAppData, "BraveSoftware", "Brave-Browser", "User Data"),
        Path.Combine(env.LocalAppData, "Microsoft", "Edge", "User Data"),
        Path.Combine(env.LocalAppData, "Mozilla", "Firefox", "Profiles"),
    ];

    /// <summary>The browsers Decluttr knows, where their profiles live, and which cache folders it clears.</summary>
    public static IReadOnlyList<Browser> Browsers(ScanEnvironment env) =>
    [
        new("chrome", "Chrome", Path.Combine(env.LocalAppData, "Google", "Chrome", "User Data"), ["chrome"], ChromiumCaches),
        new("brave", "Brave", Path.Combine(env.LocalAppData, "BraveSoftware", "Brave-Browser", "User Data"), ["brave"], ChromiumCaches),
        new("edge", "Edge", Path.Combine(env.LocalAppData, "Microsoft", "Edge", "User Data"), ["msedge"], ChromiumCaches),
        new("firefox", "Firefox", Path.Combine(env.LocalAppData, "Mozilla", "Firefox", "Profiles"), ["firefox"], ["cache2", "startupCache"]),
    ];

    /// <summary>Chromium cache folders inside each profile. Never cookies, history, passwords or settings.</summary>
    private static readonly string[] ChromiumCaches = ["Cache", "Code Cache", "GPUCache"];

    private static CleanCategory BrowserCategory(BrowserCache cache) => new()
    {
        Id = "browser-" + cache.Browser.Id,
        Name = cache.Browser.Name + " cache",
        Description = $"Web pages and images {cache.Browser.Name} saved to load sites faster. Your history, cookies, passwords and bookmarks are kept.",
        Glyph = "",
        Roots = cache.Folders,
        MustBeClosed = cache.Browser.Processes,
    };
}
public sealed record Browser(string Id, string Name, string UserData, IReadOnlyList<string> Processes, IReadOnlyList<string> CacheFolders);

/// <summary>A browser's cache folders found on this PC.</summary>
public sealed record BrowserCache(Browser Browser, IReadOnlyList<string> Folders);