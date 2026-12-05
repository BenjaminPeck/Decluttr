namespace Decluttr.Core.Settings;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>User preferences, saved to <c>settings.json</c>.</summary>
public sealed record AppSettings
{
    public AppTheme Theme { get; init; } = AppTheme.System;

    /// <summary>Create a System Restore point before every removal. On by default.</summary>
    public bool CreateRestorePointBeforeRemoval { get; init; } = true;
}
