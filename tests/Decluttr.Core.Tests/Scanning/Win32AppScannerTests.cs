using Decluttr.Core.Models;
using Decluttr.Core.Scanning;
using Decluttr.Core.Tests.Fakes;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Scanning;

public class Win32AppScannerTests
{
    private const string Uninstall = Win32AppScanner.UninstallPath;
    private static readonly DateOnly Today = new(2026, 12, 5);

    private static IReadOnlyList<InstalledItem> Scan(FakeRegistry registry) =>
        new Win32AppScanner(registry, () => Today).Scan(CancellationToken.None);

    private static FakeRegistry With(string keyName, object values, RegistryHive hive = RegistryHive.LocalMachine, RegistryView view = RegistryView.Registry64) =>
        new FakeRegistry().AddKey(hive, view, $@"{Uninstall}\{keyName}", values);

    [Fact]
    public void Scan_ReadsAllFieldsOfARegularApp()
    {
        var registry = With("Contoso Notes", new
        {
            DisplayName = "Contoso Notes",
            Publisher = "Contoso Ltd",
            DisplayVersion = "3.2.1",
            InstallDate = "20250314",
            InstallLocation = @"""C:\Program Files\Contoso Notes\""",
            EstimatedSize = 2048,
            DisplayIcon = @"""C:\Program Files\Contoso Notes\notes.exe"",0",
            UninstallString = @"""C:\Program Files\Contoso Notes\unins000.exe""",
            QuietUninstallString = @"""C:\Program Files\Contoso Notes\unins000.exe"" /VERYSILENT",
        });

        InstalledItem item = Assert.Single(Scan(registry));

        Assert.Equal("win32:HKLM:64:Contoso Notes", item.Id);
        Assert.Equal("Contoso Notes", item.Name);
        Assert.Equal(InstallSource.Win32, item.Source);
        Assert.Equal("Contoso Ltd", item.Publisher);
        Assert.Equal("3.2.1", item.Version);
        Assert.Equal(new DateOnly(2025, 3, 14), item.InstallDate);
        Assert.Equal(@"C:\Program Files\Contoso Notes", item.InstallLocation);
        Assert.Equal(2048 * 1024L, item.EstimatedSizeBytes);
        Assert.Equal(@"C:\Program Files\Contoso Notes\notes.exe", item.IconPath);
        Assert.Equal(0, item.IconIndex);
        Assert.NotNull(item.Win32);
        Assert.Equal(@"""C:\Program Files\Contoso Notes\unins000.exe"" /VERYSILENT", item.Win32.QuietUninstallString);
        Assert.False(item.Win32.IsWindowsInstaller);
        Assert.Null(item.Win32.ProductCode);
    }

    [Fact]
    public void Scan_RecognisesMsiProductCodes()
    {
        const string code = "{12345678-ABCD-ef01-2345-6789ABCDEF01}";
        var registry = With(code, new { DisplayName = "Fabrikam Tool", WindowsInstaller = 1 });

        InstalledItem item = Assert.Single(Scan(registry));

        Assert.True(item.Win32!.IsWindowsInstaller);
        Assert.Equal(code.ToUpperInvariant(), item.Win32.ProductCode);
    }

    [Fact]
    public void Scan_ReadsAllThreeLocations()
    {
        var registry = new FakeRegistry()
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\A", new { DisplayName = "App 64", UninstallString = "a.exe" })
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, $@"{Uninstall}\B", new { DisplayName = "App 32", UninstallString = "b.exe" })
            .AddKey(RegistryHive.CurrentUser, RegistryView.Default, $@"{Uninstall}\C", new { DisplayName = "App User", UninstallString = "c.exe" });

        var names = Scan(registry).Select(i => i.Name).ToList();

        Assert.Equal(["App 64", "App 32", "App User"], names);
    }

    [Theory]
    [InlineData("SystemComponent")]
    [InlineData("ParentKeyName")]
    [InlineData("ReleaseType")]
    public void Scan_SkipsHiddenEntries(string hiddenBy)
    {
        object values = hiddenBy switch
        {
            "SystemComponent" => new { DisplayName = "Hidden", UninstallString = "x.exe", SystemComponent = 1 },
            "ParentKeyName" => new { DisplayName = "Patch", UninstallString = "x.exe", ParentKeyName = "Office" },
            _ => new { DisplayName = "Update", UninstallString = "x.exe", ReleaseType = "Security Update" },
        };

        Assert.Empty(Scan(With("Key", values)));
    }

    [Fact]
    public void Scan_SkipsEntriesWithoutNameOrUninstaller()
    {
        var registry = new FakeRegistry()
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\NoName", new { UninstallString = "x.exe" })
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\BlankName", new { DisplayName = "   ", UninstallString = "x.exe" })
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\NoUninstall", new { DisplayName = "Orphan" })
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\KB5001234", new { DisplayName = "Hotfix", UninstallString = "x.exe" });

        Assert.Empty(Scan(registry));
    }

    [Fact]
    public void Scan_SkipsUnreadableKeys_AndKeepsGoing()
    {
        var registry = new FakeRegistry()
            .AddUnreadableKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\Locked")
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\Fine", new { DisplayName = "Fine", UninstallString = "x.exe" });

        Assert.Equal("Fine", Assert.Single(Scan(registry)).Name);
    }

    [Fact]
    public void Scan_MergesDuplicatesAcrossViews_KeepingTheFirstLocation()
    {
        var dup = new { DisplayName = "Dup", DisplayVersion = "1.0", Publisher = "P", UninstallString = "x.exe" };
        var registry = new FakeRegistry()
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\Dup", dup)
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, $@"{Uninstall}\Dup", dup);

        InstalledItem item = Assert.Single(Scan(registry));
        Assert.Equal(RegistryView.Registry64, item.Win32!.View);
    }

    [Fact]
    public void Scan_KeepsDifferentVersionsOfTheSameApp()
    {
        var registry = new FakeRegistry()
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\Py311", new { DisplayName = "Python", DisplayVersion = "3.11", UninstallString = "x.exe" })
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Uninstall}\Py312", new { DisplayName = "Python", DisplayVersion = "3.12", UninstallString = "x.exe" });

        Assert.Equal(2, Scan(registry).Count);
    }

    [Fact]
    public void Scan_IgnoresBadSizesAndDates()
    {
        var registry = With("App", new { DisplayName = "App", UninstallString = "x.exe", EstimatedSize = -5, InstallDate = "not a date" });

        InstalledItem item = Assert.Single(Scan(registry));
        Assert.Null(item.EstimatedSizeBytes);
        Assert.Null(item.InstallDate);
    }

    [Fact]
    public void Scan_StopsWhenCancelled()
    {
        var registry = With("App", new { DisplayName = "App", UninstallString = "x.exe" });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => new Win32AppScanner(registry).Scan(cts.Token));
    }

    [Theory]
    [InlineData("20250314", 2025, 3, 14)]
    [InlineData("2025-03-14", 2025, 3, 14)]
    [InlineData("3/14/2025", 2025, 3, 14)]
    public void ParseInstallDate_AcceptsCommonFormats(string value, int y, int m, int d)
    {
        Assert.Equal(new DateOnly(y, m, d), Win32AppScanner.ParseInstallDate(value, Today));
    }

    [Theory]
    [InlineData("19800101")] // too old to be real
    [InlineData("20991231")] // in the future
    [InlineData("0")]
    [InlineData("")]
    public void ParseInstallDate_RejectsImplausibleDates(string value)
    {
        Assert.Null(Win32AppScanner.ParseInstallDate(value, Today));
    }

    [Theory]
    [InlineData(@"""C:\App\app.exe"",0", @"C:\App\app.exe", 0)]
    [InlineData(@"C:\App\app.exe,-101", @"C:\App\app.exe", -101)]
    [InlineData(@"C:\App\app.ico", @"C:\App\app.ico", 0)]
    [InlineData(@"""C:\My, Folder\app.exe""", @"C:\My, Folder\app.exe", 0)]
    [InlineData(@"C:\My, Folder\app.exe", @"C:\My, Folder\app.exe", 0)]
    [InlineData(@"  C:\App\app.exe , 2 ", @"C:\App\app.exe", 2)]
    public void ParseIconLocation_SplitsPathAndIndex(string value, string path, int index)
    {
        Assert.Equal((path, index), Win32AppScanner.ParseIconLocation(value));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData(@"""C:\Program Files\App\""", @"C:\Program Files\App")]
    [InlineData(@"C:\App\\", @"C:\App")]
    [InlineData(@"C:\", @"C:\")]
    public void NormalizeFolder_TrimsQuotesAndTrailingSlashes(string? value, string? expected)
    {
        Assert.Equal(expected, Win32AppScanner.NormalizeFolder(value));
    }
}
