using Microsoft.Win32;

namespace Decluttr.Core.Models;

/// <summary>Where an installed item came from.</summary>
public enum InstallSource
{
    Win32,
    Store,
    Winget,
    Scoop,
    Chocolatey,
    Npm,
    Pip,
    DotnetTool,
    Path,
}

public static class InstallSourceExtensions
{
    /// <summary>Short label shown in the UI, e.g. "Win32", "npm".</summary>
    public static string DisplayName(this InstallSource source) => source switch
    {
        InstallSource.Win32 => "Win32",
        InstallSource.Store => "Store",
        InstallSource.Winget => "winget",
        InstallSource.Scoop => "Scoop",
        InstallSource.Chocolatey => "Chocolatey",
        InstallSource.Npm => "npm",
        InstallSource.Pip => "pip",
        InstallSource.DotnetTool => ".NET tool",
        InstallSource.Path => "PATH",
        _ => source.ToString(),
    };
}

/// <summary>One thing installed on the PC, from any source.</summary>
public sealed record InstalledItem
{
    /// <summary>Stable unique id, e.g. <c>win32:HKLM:64:{GUID}</c>.</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required InstallSource Source { get; init; }

    public string? Publisher { get; init; }

    public string? Version { get; init; }

    public DateOnly? InstallDate { get; init; }

    /// <summary>Install folder, without quotes or a trailing backslash.</summary>
    public string? InstallLocation { get; init; }

    /// <summary>Size the installer reported (registry EstimatedSize). Not measured; may be missing or wrong.</summary>
    public long? EstimatedSizeBytes { get; init; }

    /// <summary>File holding the icon (exe, dll or ico), if known.</summary>
    public string? IconPath { get; init; }

    /// <summary>Icon index inside <see cref="IconPath"/> (negative values are resource ids).</summary>
    public int IconIndex { get; init; }

    /// <summary>Registry details; set for <see cref="InstallSource.Win32"/> items.</summary>
    public Win32Registration? Win32 { get; init; }

    /// <summary>Package details; set for <see cref="InstallSource.Store"/> items.</summary>
    public StoreRegistration? Store { get; init; }

    /// <summary>The package-manager package this item is, for winget, Scoop, Chocolatey, npm, pip and .NET tools.</summary>
    public PackageRef? Package { get; init; }

    /// <summary>
    /// Package managers that also know this Win32 or Store app (e.g. a winget id), found by matching names.
    /// Lets removal use the package manager when that's cleaner.
    /// </summary>
    public IReadOnlyList<PackageRef> AlsoManagedBy { get; init; } = [];

    /// <summary>Full path of the file, for standalone executables found on PATH.</summary>
    public string? ExecutablePath { get; init; }
}

/// <summary>A Microsoft Store / MSIX / AppX package.</summary>
public sealed record StoreRegistration
{
    /// <summary>e.g. <c>Microsoft.WindowsCalculator_11.2405.2.0_x64__8wekyb3d8bbwe</c>.</summary>
    public required string PackageFullName { get; init; }

    /// <summary>e.g. <c>Microsoft.WindowsCalculator_8wekyb3d8bbwe</c>.</summary>
    public required string PackageFamilyName { get; init; }

    /// <summary>Provisioned: installed automatically for every new user account.</summary>
    public bool IsProvisioned { get; init; }

    /// <summary>False when the package is only provisioned and not installed for the current user.</summary>
    public bool IsInstalledForUser { get; init; } = true;
}

/// <summary>A package as a package manager knows it, e.g. winget <c>Git.Git</c> or pip <c>requests</c>.</summary>
public sealed record PackageRef
{
    public required InstallSource Manager { get; init; }

    public required string PackageId { get; init; }

    /// <summary>"user", "global" or "system", where the manager has more than one install scope.</summary>
    public string? Scope { get; init; }

    /// <summary>The program that manages it, e.g. the python.exe a pip package belongs to.</summary>
    public string? ToolPath { get; init; }

    /// <summary>
    /// The folder the manager installed into, shared with its other packages (e.g. pip's
    /// site-packages). Never this package's own folder: nothing here may be removed as a whole.
    /// </summary>
    public string? SharedLocation { get; init; }
}

/// <summary>Where a Win32 app is registered and how to uninstall it.</summary>
public sealed record Win32Registration
{
    public required RegistryHive Hive { get; init; }

    public required RegistryView View { get; init; }

    /// <summary>Full key path under the hive, e.g. <c>SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Foo</c>.</summary>
    public required string KeyPath { get; init; }

    /// <summary>The uninstall subkey name (an MSI product code for Windows Installer apps).</summary>
    public required string KeyName { get; init; }

    public string? UninstallString { get; init; }

    public string? QuietUninstallString { get; init; }

    public bool IsWindowsInstaller { get; init; }

    /// <summary>MSI product code like <c>{XXXXXXXX-...}</c>, when this is a Windows Installer package.</summary>
    public string? ProductCode { get; init; }

    /// <summary>The app asked Windows to hide its Uninstall button (registry <c>NoRemove = 1</c>).</summary>
    public bool NoRemove { get; init; }
}
