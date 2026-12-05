using Decluttr.Core.Dashboard;
using Decluttr.Core.History;
using Decluttr.Core.Models;

namespace Decluttr.Core.Tests.Dashboard;

public class DashboardSummaryTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    private static SizedApp App(string name, InstallSource source, long? bytes) =>
        new(new InstalledItem { Id = source + ":" + name, Name = name, Source = source }, bytes);

    private static HistoryEntry Entry(int daysAgo, long freed, string? restorePoint, params bool[] succeeded) => new()
    {
        Time = Day.AddDays(-daysAgo),
        Kind = HistoryKind.Uninstall,
        Title = $"run {daysAgo}",
        RestorePoint = restorePoint,
        FreedBytes = freed,
        Items = succeeded.Select((ok, i) => new HistoryItem { Name = $"item {i}", Outcome = ok ? "Removed." : "Failed.", Succeeded = ok }).ToList(),
    };

    [Fact]
    public void Is_empty_before_any_scan_or_history()
    {
        DashboardSummary summary = DashboardSummary.Build([], []);

        Assert.Equal(0, summary.TotalApps);
        Assert.Equal(0, summary.KnownSizeBytes);
        Assert.Empty(summary.Biggest);
        Assert.Empty(summary.Recent);
        Assert.Equal(0, summary.FreedBytes);
        Assert.Null(summary.LastRestorePoint);
    }

    [Fact]
    public void Counts_apps_by_where_they_came_from()
    {
        DashboardSummary summary = DashboardSummary.Build(
        [
            App("Chrome", InstallSource.Win32, 500),
            App("Steam", InstallSource.Win32, null),
            App("Calculator", InstallSource.Store, 30),
            App("jq", InstallSource.Winget, 2),
            App("black", InstallSource.Pip, 1),
            App("dotnet-ef", InstallSource.DotnetTool, null),
            App("tool.exe", InstallSource.Path, 5),
        ], []);

        Assert.Equal(7, summary.TotalApps);
        Assert.Equal(2, summary.DesktopApps);
        Assert.Equal(1, summary.StoreApps);
        Assert.Equal(3, summary.PackageTools);
        Assert.Equal(1, summary.OtherApps);
        Assert.Equal(538, summary.KnownSizeBytes);
        Assert.Equal(5, summary.SizesKnown);
    }

    [Fact]
    public void Lists_the_five_biggest_largest_first()
    {
        DashboardSummary summary = DashboardSummary.Build(
        [
            App("a", InstallSource.Win32, 10),
            App("b", InstallSource.Win32, 70),
            App("c", InstallSource.Store, 30),
            App("d", InstallSource.Win32, null),
            App("e", InstallSource.Win32, 50),
            App("f", InstallSource.Win32, 0),
            App("g", InstallSource.Win32, 20),
            App("h", InstallSource.Win32, 40),
            App("B2", InstallSource.Win32, 70),
        ], []);

        Assert.Equal(["b", "B2", "e", "h", "c"], summary.Biggest.Select(b => b.Name));
        Assert.Equal("Win32:b", summary.Biggest[0].Id);
    }

    [Fact]
    public void Adds_up_what_History_freed_and_removed()
    {
        DashboardSummary summary = DashboardSummary.Build([],
        [
            Entry(3, 1000, null, true, true, false),
            Entry(1, 500, null, true),
            Entry(2, -5, null, false),
        ]);

        Assert.Equal(1500, summary.FreedBytes);
        Assert.Equal(3, summary.ItemsRemoved);
    }

    [Fact]
    public void Shows_the_three_newest_runs()
    {
        DashboardSummary summary = DashboardSummary.Build([],
        [
            Entry(5, 0, null), Entry(1, 0, null), Entry(4, 0, null), Entry(2, 0, null),
        ]);

        Assert.Equal(["run 1", "run 2", "run 4"], summary.Recent.Select(e => e.Title));
    }

    [Fact]
    public void Finds_the_newest_real_restore_point()
    {
        DashboardSummary summary = DashboardSummary.Build([],
        [
            Entry(1, 0, "No restore point: turned off in Settings."),
            Entry(2, 0, null),
            Entry(3, 0, "Decluttr: before uninstalling Edge"),
            Entry(9, 0, "Decluttr: before uninstalling Teams"),
        ]);

        Assert.Equal(("Decluttr: before uninstalling Edge", Day.AddDays(-3)), summary.LastRestorePoint);
    }

    [Fact]
    public void Drive_usage_is_safe_with_odd_numbers()
    {
        Assert.Equal(0.75, new DriveSpace("C:", null, 400, 100).UsedFraction);
        Assert.Equal(0, new DriveSpace("D:", null, 0, 0).UsedFraction);
        Assert.Equal(0, new DriveSpace("E:", null, 100, 200).UsedBytes);
    }
}
