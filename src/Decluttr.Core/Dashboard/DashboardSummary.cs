using Decluttr.Core.History;
using Decluttr.Core.Models;

namespace Decluttr.Core.Dashboard;

/// <summary>One fixed drive's space, e.g. "C:" with its label.</summary>
public sealed record DriveSpace(string Name, string? Label, long TotalBytes, long FreeBytes)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);

    /// <summary>0 to 1.</summary>
    public double UsedFraction => TotalBytes <= 0 ? 0 : Math.Clamp((double)UsedBytes / TotalBytes, 0, 1);
}

/// <summary>The PC's drives. Behind an interface so the dashboard can be tested.</summary>
public interface IDriveSource
{
    IReadOnlyList<DriveSpace> FixedDrives();
}

/// <summary>The real drives: fixed and ready ones only. A drive that can't be read is left out.</summary>
public sealed class WindowsDriveSource : IDriveSource
{
    public IReadOnlyList<DriveSpace> FixedDrives()
    {
        var drives = new List<DriveSpace>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    string label = drive.VolumeLabel;
                    drives.Add(new DriveSpace(drive.Name.TrimEnd('\\'), string.IsNullOrWhiteSpace(label) ? null : label, drive.TotalSize, drive.AvailableFreeSpace));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // e.g. a BitLocker-locked drive.
            }
        }

        return drives;
    }
}

/// <summary>An installed item and its size, if known yet.</summary>
public sealed record SizedApp(InstalledItem Item, long? Bytes);

/// <summary>A row in the dashboard's "biggest apps".</summary>
public sealed record BigApp(string Id, string Name, long Bytes);

/// <summary>Everything the dashboard shows, worked out from the scan and History. Read-only.</summary>
public sealed record DashboardSummary
{
    public const int BiggestCount = 5;
    public const int RecentCount = 3;

    public int TotalApps { get; init; }

    /// <summary>Classic installed programs.</summary>
    public int DesktopApps { get; init; }

    public int StoreApps { get; init; }

    /// <summary>winget, Scoop, Chocolatey, npm, pip and .NET tools.</summary>
    public int PackageTools { get; init; }

    /// <summary>Loose programs found on PATH.</summary>
    public int OtherApps { get; init; }

    /// <summary>Sum of the sizes known so far.</summary>
    public long KnownSizeBytes { get; init; }

    public int SizesKnown { get; init; }

    public IReadOnlyList<BigApp> Biggest { get; init; } = [];

    public long FreedBytes { get; init; }

    /// <summary>Apps removed and leftovers deleted, across History.</summary>
    public int ItemsRemoved { get; init; }

    public IReadOnlyList<HistoryEntry> Recent { get; init; } = [];

    /// <summary>The newest restore point Decluttr made, and when.</summary>
    public (string Description, DateTimeOffset Time)? LastRestorePoint { get; init; }

    public static DashboardSummary Build(IEnumerable<SizedApp> apps, IEnumerable<HistoryEntry> history)
    {
        List<SizedApp> all = apps.ToList();
        List<HistoryEntry> entries = history.OrderByDescending(e => e.Time).ToList();
        List<long> sizes = all.Where(a => a.Bytes is > 0).Select(a => a.Bytes!.Value).ToList();

        HistoryEntry? withPoint = entries.FirstOrDefault(e => HasRestorePoint(e.RestorePoint));

        return new DashboardSummary
        {
            TotalApps = all.Count,
            DesktopApps = all.Count(a => a.Item.Source == InstallSource.Win32),
            StoreApps = all.Count(a => a.Item.Source == InstallSource.Store),
            OtherApps = all.Count(a => a.Item.Source == InstallSource.Path),
            PackageTools = all.Count(a => a.Item.Source is not (InstallSource.Win32 or InstallSource.Store or InstallSource.Path)),
            KnownSizeBytes = sizes.Sum(),
            SizesKnown = sizes.Count,
            Biggest = all
                .Where(a => a.Bytes is > 0)
                .OrderByDescending(a => a.Bytes)
                .ThenBy(a => a.Item.Name, StringComparer.CurrentCultureIgnoreCase)
                .Take(BiggestCount)
                .Select(a => new BigApp(a.Item.Id, a.Item.Name, a.Bytes!.Value))
                .ToList(),
            FreedBytes = entries.Sum(e => Math.Max(0, e.FreedBytes)),
            ItemsRemoved = entries.Sum(e => e.Items.Count(i => i.Succeeded)),
            Recent = entries.Take(RecentCount).ToList(),
            LastRestorePoint = withPoint is null ? null : (withPoint.RestorePoint!, withPoint.Time),
        };
    }

    /// <summary>History stores the restore point's description, or a "No restore point…" note.</summary>
    public static bool HasRestorePoint(string? text) =>
        !string.IsNullOrWhiteSpace(text) && !text.StartsWith("No restore point", StringComparison.Ordinal);
}
