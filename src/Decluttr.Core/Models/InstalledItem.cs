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
