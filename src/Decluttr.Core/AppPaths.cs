namespace Decluttr.Core;

/// <summary>
/// Locations where Decluttr keeps its own data. Everything lives under
/// <c>%LocalAppData%\Decluttr</c>.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        DataRoot = dataRoot;
    }

    /// <summary>The default location: <c>%LocalAppData%\Decluttr</c>.</summary>
    public static AppPaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Decluttr"));

    public string DataRoot { get; }

    public string LogsDirectory => Path.Combine(DataRoot, "logs");

    /// <summary>Registry keys are exported here (as .reg files) before Decluttr deletes them.</summary>
    public string BackupsDirectory => Path.Combine(DataRoot, "backups");

    /// <summary>One line per uninstall run or clean-up, shown on the History page.</summary>
    public string HistoryFile => Path.Combine(DataRoot, "history.jsonl");

    public string SettingsFile => Path.Combine(DataRoot, "settings.json");

    /// <summary>Settings saved while Edge's uninstaller runs unlocked; present only until they're put back.</summary>
    public string EdgeUnlockFile => Path.Combine(DataRoot, "edge-unlock.json");

    public string ProtectedListFile => Path.Combine(DataRoot, "protected.json");

    public string CacheDirectory => Path.Combine(DataRoot, "cache");

    public string SizeCacheFile => Path.Combine(CacheDirectory, "sizes.json");
}
