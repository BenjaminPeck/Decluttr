using Microsoft.Win32;

namespace Decluttr.Core.Leftovers;

public enum LeftoverKind
{
    /// <summary>A folder, deleted with everything in it except links.</summary>
    Folder,

    /// <summary>A single file, e.g. a program found on PATH.</summary>
    File,

    /// <summary>A Start menu or desktop shortcut.</summary>
    Shortcut,

    /// <summary>A registry key with its subkeys (backed up to a .reg file first).</summary>
    RegistryKey,

    /// <summary>An uninstall entry in the registry that no longer has an app behind it.</summary>
    UninstallEntry,

    /// <summary>
    /// A Store package's files in WindowsApps. Never deleted directly: Windows removes the package
    /// for every account and deletes the folder itself.
    /// </summary>
    StorePackage,
}

public enum LeftoverConfidence
{
    /// <summary>Only the name matches. Starts unticked.</summary>
    Medium,

    /// <summary>Clearly this app's: its install folder, its Store data, Publisher\App, or a shortcut into its folder. Starts ticked.</summary>
    High,
}

/// <summary>Where a registry leftover lives.</summary>
public sealed record RegistryLocation(RegistryHive Hive, RegistryView View, string KeyPath)
{
    /// <summary>e.g. <c>HKLM\SOFTWARE\Vendor\App (32-bit)</c>.</summary>
    public string Display
    {
        get
        {
            string hive = Hive switch
            {
                RegistryHive.CurrentUser => "HKCU",
                RegistryHive.LocalMachine => "HKLM",
                _ => Hive.ToString(),
            };
            return $"{hive}\\{KeyPath}" + (Hive == RegistryHive.LocalMachine && View == RegistryView.Registry32 ? " (32-bit)" : string.Empty);
        }
    }
}

/// <summary>Something an app left behind, as shown on the review screen.</summary>
public sealed record Leftover
{
    public required string ItemId { get; init; }

    public required string ItemName { get; init; }

    public required LeftoverKind Kind { get; init; }

    /// <summary>The full path of the file or folder, or the registry key as text.</summary>
    public required string Path { get; init; }

    /// <summary>Why Decluttr thinks it belongs to the app, e.g. "Folder in AppData named after the app".</summary>
    public required string Reason { get; init; }

    public required LeftoverConfidence Confidence { get; init; }

    /// <summary>Set for registry kinds.</summary>
    public RegistryLocation? Registry { get; init; }

    /// <summary>Set for <see cref="LeftoverKind.StorePackage"/>: the package the folder holds.</summary>
    public string? PackageFullName { get; init; }

    /// <summary>Measured size of a file or folder (links not counted).</summary>
    public long? SizeBytes { get; init; }

    /// <summary>
    /// Why it must be kept, e.g. it's shared with another app or is a link. When set, it can't be ticked.
    /// </summary>
    public string? KeepReason { get; init; }

    public bool CanRemove => KeepReason is null;

    /// <summary>Starts ticked on the review screen.</summary>
    public bool StartsTicked => CanRemove && Confidence == LeftoverConfidence.High;
}
