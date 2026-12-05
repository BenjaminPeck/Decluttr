using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Protection;

public enum ProtectionKind
{
    /// <summary>Decided by Decluttr (Windows parts, drivers, runtimes…). Can't be turned off.</summary>
    BuiltIn,

    /// <summary>Added by the user.</summary>
    User,
}

/// <summary>Why an item can't be removed.</summary>
public sealed record ItemProtection(ProtectionKind Kind, string Reason);

/// <summary>An item the user protected.</summary>
public sealed record ProtectedEntry
{
    public required string ItemId { get; init; }

    public required string Name { get; init; }

    public required InstallSource Source { get; init; }

    public DateTimeOffset AddedAt { get; init; }
}

/// <summary>
/// Items Decluttr never offers to remove, whatever the user's list says: Decluttr itself, hardware
/// drivers, runtimes other apps depend on, core Windows apps, and the package managers themselves.
/// An app's own "NoRemove" flag isn't one of these: it only hides the button in Settings, so those
/// apps are removable with a warning (see <see cref="Uninstall.UninstallPlan.Warning"/>).
/// </summary>
public static partial class BuiltInProtections
{
    public const string EdgeUpdate = "Keeps the WebView2 runtime up to date, which other apps need.";
    public const string Driver = "Hardware driver. Removing it can stop a device from working.";
    public const string Runtime = "Shared runtime that other apps need to run.";
    public const string WindowsPart = "Part of Windows. Other things depend on it.";
    public const string Self = "This is Decluttr.";
    public const string PackageManager = "The package manager itself. Removing it breaks managing its other packages.";

    /// <summary>Store package identity names (the part of the family name before <c>_</c>).</summary>
    private static readonly Dictionary<string, string> StorePackages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.WindowsStore"] = WindowsPart,
        ["Microsoft.StorePurchaseApp"] = WindowsPart,
        ["Microsoft.DesktopAppInstaller"] = "Provides winget and installs app packages. " + WindowsPart,
        ["Microsoft.SecHealthUI"] = "Windows Security. " + WindowsPart,
        ["Microsoft.MicrosoftEdge.Stable"] = WindowsPart,
        ["Microsoft.WindowsAppRuntime"] = Runtime,
        ["MicrosoftCorporationII.WinAppRuntime"] = Runtime,
        ["Microsoft.WinAppRuntime"] = Runtime,
        ["Microsoft.VCLibs"] = Runtime,
        ["Microsoft.UI.Xaml"] = Runtime,
        ["Microsoft.NET.Native"] = Runtime,
    };

    /// <summary>Package-manager packages that are the manager itself.</summary>
    private static readonly HashSet<(InstallSource, string)> Managers =
    [
        (InstallSource.Pip, "pip"),
        (InstallSource.Npm, "npm"),
        (InstallSource.Npm, "corepack"),
        (InstallSource.Scoop, "scoop"),
        (InstallSource.Chocolatey, "chocolatey"),
    ];

    public static ItemProtection? Check(InstalledItem item)
    {
        string? reason = Reason(item);
        return reason is null ? null : new ItemProtection(ProtectionKind.BuiltIn, reason);
    }

    private static string? Reason(InstalledItem item)
    {
        if (item.Name.Equals("Decluttr", StringComparison.OrdinalIgnoreCase)
            || item.Name.StartsWith("Decluttr ", StringComparison.OrdinalIgnoreCase))
        {
            return Self;
        }

        if (item.Package is { } package && Managers.Contains((package.Manager, package.PackageId.ToLowerInvariant())))
        {
            return PackageManager;
        }

        if (item.Store is { } store)
        {
            string identity = store.PackageFamilyName.Split('_')[0];
            foreach ((string prefix, string why) in StorePackages)
            {
                if (identity.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || identity.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                {
                    return why;
                }
            }
        }

        if (item.Source != InstallSource.Win32)
        {
            return null;
        }


        if (RuntimeName().IsMatch(item.Name))
        {
            return Runtime;
        }

        if (EdgeUpdateName().IsMatch(item.Name))
        {
            return EdgeUpdate;
        }

        if (WindowsPartName().IsMatch(item.Name))
        {
            return WindowsPart;
        }

        return DriverName().IsMatch(item.Name) ? Driver : null;
    }

    [GeneratedRegex(
        @"^Microsoft Visual C\+\+ .*(Redistributable|Runtime)"
        + @"|^Microsoft \.NET .*(Runtime|Host|Targeting Pack|Shared Framework)"
        + @"|^Microsoft Windows Desktop Runtime"
        + @"|^Microsoft ASP\.NET Core .*(Runtime|Shared Framework|Hosting Bundle)"
        + @"|^Microsoft Edge WebView2 Runtime"
        + @"|^Windows App Runtime"
        + @"|^Microsoft Windows App Runtime"
        + @"|DirectX",
        RegexOptions.IgnoreCase)]
    private static partial Regex RuntimeName();

    [GeneratedRegex(@"^Microsoft Update Health Tools|^Update for Windows", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsPartName();

    [GeneratedRegex(@"^Microsoft Edge Update$", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeUpdateName();

    [GeneratedRegex(@"\bdrivers?\b|\bchipset\b", RegexOptions.IgnoreCase)]
    private static partial Regex DriverName();
}

/// <summary>
/// The user's protected items, saved in <c>%LocalAppData%\Decluttr\protected.json</c>.
/// Matching leans towards protecting: an entry matches its item id, and also any item from the
/// same source with the same name (ids can change when an app updates).
/// </summary>
public sealed class ProtectedList
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IFileSystem _fileSystem;
    private readonly string _file;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();
    private List<ProtectedEntry> _entries;

    public ProtectedList(IFileSystem fileSystem, string file, Func<DateTimeOffset>? now = null)
    {
        _fileSystem = fileSystem;
        _file = file;
        _now = now ?? (() => DateTimeOffset.Now);
        _entries = Load();
    }

    /// <summary>Raised after the list changes.</summary>
    public event EventHandler? Changed;

    /// <summary>True if the saved file couldn't be read. The list then starts empty and isn't saved over the damaged file.</summary>
    public bool LoadFailed { get; private set; }

    public IReadOnlyList<ProtectedEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }
    }

    public ProtectedEntry? Find(InstalledItem item)
    {
        string name = InventoryService.NormalizeName(item.Name);
        lock (_lock)
        {
            return _entries.FirstOrDefault(e => e.ItemId == item.Id)
                ?? _entries.FirstOrDefault(e => e.Source == item.Source
                    && name.Length > 0
                    && InventoryService.NormalizeName(e.Name) == name);
        }
    }

    public void Add(InstalledItem item)
    {
        lock (_lock)
        {
            if (_entries.Any(e => e.ItemId == item.Id))
            {
                return;
            }

            _entries = [.. _entries, new ProtectedEntry { ItemId = item.Id, Name = item.Name, Source = item.Source, AddedAt = _now() }];
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes the entry protecting <paramref name="item"/> (by id, or by matching name).</summary>
    public void Remove(InstalledItem item)
    {
        if (Find(item) is { } entry)
        {
            Remove(entry.ItemId);
        }
    }

    public void Remove(string itemId)
    {
        lock (_lock)
        {
            int before = _entries.Count;
            _entries = _entries.Where(e => e.ItemId != itemId).ToList();
            if (_entries.Count == before)
            {
                return;
            }

            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<ProtectedEntry> Load()
    {
        try
        {
            if (!_fileSystem.File.Exists(_file))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<ProtectedEntry>>(_fileSystem.File.ReadAllText(_file), JsonOptions)?
                .Where(e => !string.IsNullOrWhiteSpace(e.ItemId))
                .ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            LoadFailed = true;
            return [];
        }
    }

    private void Save()
    {
        if (LoadFailed)
        {
            // Keep the damaged file: it may still hold the user's list. Write beside it instead.
            string backup = _file + ".damaged";
            if (_fileSystem.File.Exists(_file) && !_fileSystem.File.Exists(backup))
            {
                _fileSystem.File.Copy(_file, backup);
            }

            LoadFailed = false;
        }

        string? folder = _fileSystem.Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(folder))
        {
            _fileSystem.Directory.CreateDirectory(folder);
        }

        string temp = _file + ".tmp";
        _fileSystem.File.WriteAllText(temp, JsonSerializer.Serialize(_entries, JsonOptions));
        _fileSystem.File.Move(temp, _file, overwrite: true);
    }
}

/// <summary>Answers "can this item be removed?": built-in protections first, then the user's list.</summary>
public sealed class ProtectionService
{
    public ProtectionService(ProtectedList userList)
    {
        UserList = userList;
    }

    public ProtectedList UserList { get; }

    public ItemProtection? Check(InstalledItem item) =>
        BuiltInProtections.Check(item)
        ?? (UserList.Find(item) is not null ? new ItemProtection(ProtectionKind.User, "You protected this.") : null);

    public bool IsProtected(InstalledItem item) => Check(item) is not null;
}
