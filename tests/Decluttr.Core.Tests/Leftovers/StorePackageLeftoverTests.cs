using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.History;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning.Store;
using Decluttr.Core.Tests.Fakes;
using Decluttr.Core.Uninstall;

namespace Decluttr.Core.Tests.Leftovers;

/// <summary>Store package files in WindowsApps: removed through Windows, never deleted directly.</summary>
public class StorePackageLeftoverTests
{
    private const string FullName = "Acme.Notes_1.2.3.0_x64__8wekyb3d8bbwe";
    private const string Family = "Acme.Notes_8wekyb3d8bbwe";
    private const string WindowsApps = @"C:\Program Files\WindowsApps";
    private const string PackageFolder = WindowsApps + @"\" + FullName;

    private sealed class FakeStore(MockFileSystem fs, bool deletesFolder = true, Exception? throws = null) : IStorePackageRemoval
    {
        public List<(string FullName, string Family)> Calls { get; } = [];

        public Task RemoveEverywhereAsync(string packageFullName, string packageFamilyName)
        {
            Calls.Add((packageFullName, packageFamilyName));
            if (throws is not null)
            {
                throw throws;
            }

            if (deletesFolder)
            {
                fs.Directory.Delete(WindowsApps + @"\" + packageFullName, recursive: true);
            }

            return Task.CompletedTask;
        }
    }

    private static InstalledItem StoreItem(string id = "store:" + Family, string family = Family) => new()
    {
        Id = id,
        Name = "Notes",
        Source = InstallSource.Store,
        InstallLocation = PackageFolder,
        Store = new StoreRegistration { PackageFullName = FullName, PackageFamilyName = family },
    };

    private static Leftover PackageLeftover(string path = PackageFolder, string? fullName = FullName) => new()
    {
        ItemId = "store:" + Family,
        ItemName = "Notes",
        Kind = LeftoverKind.StorePackage,
        Path = path,
        Reason = "test",
        Confidence = LeftoverConfidence.High,
        PackageFullName = fullName,
        SizeBytes = 200,
    };

    private static LeftoverFinder Finder(MockFileSystem fs) =>
        new(fs, new FakeRegistry(), new FakeShortcuts(), LeftoverMachine.Environment, LeftoverMachine.Guard);

    private static LeftoverRemover Remover(MockFileSystem fs, IStorePackageRemoval? store) =>
        new(fs, new FakeRegistryEditor(), LeftoverMachine.Guard, new ActionLog(fs, @"C:\Logs"), @"C:\Backups",
            store: store, delay: _ => Task.CompletedTask);

    private static async Task<RemovalResult> RemoveOne(LeftoverRemover remover, Leftover leftover) =>
        Assert.Single(await remover.RemoveAsync([leftover], null, null));

    [Theory]
    [InlineData(FullName, true)]
    [InlineData("Microsoft.BingSearch_1.2.177.0_x64__8wekyb3d8bbwe", true)]
    [InlineData("Microsoft.BingSearch_1.2.177.0_neutral_split.scale-100_8wekyb3d8bbwe", true)]
    [InlineData("Deleted", false)]
    [InlineData("MutableBackup", false)]
    [InlineData(@"Acme_1.0.0.0_x64__8wekyb3d8bbwe\..", false)]
    [InlineData("Acme_1.0_x64__8wekyb3d8bbwe", false)]
    public void Recognises_package_folder_names(string name, bool expected)
    {
        Assert.Equal(expected, StorePackageRemover.IsPackageFullName(name));
    }

    [Fact]
    public void Works_out_the_family_from_the_full_name()
    {
        Assert.Equal(Family, StorePackageRemover.FamilyOf(FullName));
        Assert.Null(StorePackageRemover.FamilyOf("Deleted"));
    }

    [Fact]
    public void The_guard_never_lets_WindowsApps_be_deleted_as_a_plain_folder()
    {
        Assert.NotNull(LeftoverMachine.Guard.CheckFolder(PackageFolder));
        Assert.NotNull(LeftoverMachine.Guard.CheckFolder(PackageFolder + @"\Assets"));
    }

    [Fact]
    public void The_guard_allows_only_a_package_folder_directly_inside_WindowsApps()
    {
        LeftoverGuard guard = LeftoverMachine.Guard;

        Assert.Null(guard.Check(PackageLeftover()));
        Assert.NotNull(guard.Check(PackageLeftover(PackageFolder + @"\Assets", FullName)));
        Assert.NotNull(guard.Check(PackageLeftover(WindowsApps, FullName)));
        Assert.NotNull(guard.Check(PackageLeftover(@"C:\Program Files\Acme\" + FullName)));
        Assert.NotNull(guard.Check(PackageLeftover(WindowsApps + @"\Deleted", "Deleted")));
        Assert.NotNull(guard.Check(PackageLeftover(fullName: "Other.App_1.0.0.0_x64__8wekyb3d8bbwe")));
        Assert.NotNull(guard.Check(PackageLeftover(fullName: null)));
    }

    [Fact]
    public void An_install_folder_in_WindowsApps_is_offered_as_a_store_package()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll", PackageFolder + @"\b.dll");

        Leftover found = Assert.Single(Finder(fs).Find([new LeftoverTarget(StoreItem(), LeftoverSearch.AfterUninstall)], [], CancellationToken.None));

        Assert.Equal(LeftoverKind.StorePackage, found.Kind);
        Assert.Equal(FullName, found.PackageFullName);
        Assert.Equal(200, found.SizeBytes);
        Assert.True(found.StartsTicked);
    }

    [Fact]
    public void A_package_still_installed_under_another_entry_is_kept()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll");
        InstalledItem stillThere = StoreItem(id: "store:other") with { Name = "Notes (other account)" };

        Leftover found = Assert.Single(Finder(fs).Find([new LeftoverTarget(StoreItem(), LeftoverSearch.AfterUninstall)], [stillThere], CancellationToken.None));

        Assert.False(found.CanRemove);
        Assert.Contains("Still installed", found.KeepReason);
    }

    [Fact]
    public async Task Removes_the_package_through_Windows_instead_of_deleting_files()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll", PackageFolder + @"\b.dll");
        var store = new FakeStore(fs);

        RemovalResult result = await RemoveOne(Remover(fs, store), PackageLeftover());

        Assert.Equal([(FullName, Family)], store.Calls);
        Assert.Equal(RemovalState.Deleted, result.State);
        Assert.Equal(200, result.FreedBytes);
        Assert.False(fs.Directory.Exists(PackageFolder));
    }

    [Fact]
    public async Task Says_Windows_is_finishing_when_the_folder_is_still_there()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll");
        var store = new FakeStore(fs, deletesFolder: false);

        RemovalResult result = await RemoveOne(Remover(fs, store), PackageLeftover());

        Assert.Equal(RemovalState.Finishing, result.State);
        Assert.Equal(0, result.FreedBytes);
        Assert.True(fs.File.Exists(PackageFolder + @"\a.dll")); // Decluttr deleted nothing itself.
    }

    [Fact]
    public async Task A_refusal_from_Windows_is_a_failure_and_nothing_is_deleted()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll");
        var store = new FakeStore(fs, throws: new InvalidOperationException("Removal failed. Please contact your software vendor."));

        RemovalResult result = await RemoveOne(Remover(fs, store), PackageLeftover());

        Assert.Equal(RemovalState.Failed, result.State);
        Assert.Contains("software vendor", result.Message);
        Assert.True(fs.File.Exists(PackageFolder + @"\a.dll"));
    }

    [Fact]
    public async Task A_bad_package_leftover_never_reaches_Windows()
    {
        var fs = LeftoverMachine.Files(WindowsApps + @"\Deleted\x.dll");
        var store = new FakeStore(fs);

        RemovalResult result = await RemoveOne(Remover(fs, store), PackageLeftover(WindowsApps + @"\Deleted", "Deleted"));

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.Empty(store.Calls);
        Assert.True(fs.File.Exists(WindowsApps + @"\Deleted\x.dll"));
    }

    [Fact]
    public async Task Without_a_package_remover_it_is_kept()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll");

        RemovalResult result = await RemoveOne(Remover(fs, null), PackageLeftover());

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.True(fs.File.Exists(PackageFolder + @"\a.dll"));
    }

    [Fact]
    public async Task A_plain_folder_leftover_in_WindowsApps_is_never_deleted()
    {
        var fs = LeftoverMachine.Files(PackageFolder + @"\a.dll");
        var store = new FakeStore(fs);
        var folder = PackageLeftover() with { Kind = LeftoverKind.Folder, PackageFullName = null };

        RemovalResult result = await RemoveOne(Remover(fs, store), folder);

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.Empty(store.Calls);
        Assert.True(fs.File.Exists(PackageFolder + @"\a.dll"));
    }

    [Fact]
    public void History_counts_a_finishing_removal_as_done()
    {
        HistoryEntry entry = HistoryEntry.FromRemoval(
            [new RemovalResult(PackageLeftover(), RemovalState.Finishing, "Windows is finishing.", 0)], null, DateTimeOffset.Now);

        Assert.True(entry.Items[0].Succeeded);
    }
}

public class StoreRemovalTests
{
    private sealed class Source(IReadOnlyList<StorePackageInfo> user, IReadOnlyList<StorePackageInfo> provisioned, IReadOnlyList<StorePackageInfo> all) : IStorePackageSource
    {
        public IReadOnlyList<StorePackageInfo> GetUserPackages() => user;

        public IReadOnlyList<StorePackageInfo> GetProvisionedPackages() => provisioned;

        public IReadOnlyList<StorePackageInfo> GetAllPackages() => all;
    }

    private static StorePackageInfo Package(string name) => new()
    {
        FullName = $"{name}_1.0.0.0_x64__8wekyb3d8bbwe",
        FamilyName = $"{name}_8wekyb3d8bbwe",
        Name = name,
        DisplayName = name,
        InstalledPath = $@"C:\Program Files\WindowsApps\{name}_1.0.0.0_x64__8wekyb3d8bbwe",
    };

    [Fact]
    public void Lists_packages_left_for_other_accounts_or_none()
    {
        StorePackageInfo mine = Package("Mine");
        StorePackageInfo provisioned = Package("Provisioned");
        StorePackageInfo orphan = Package("Microsoft.BingSearch");
        StorePackageInfo framework = Package("Some.Framework") with { IsFramework = true };

        var items = new StoreAppScanner(new Source([mine], [provisioned], [mine, provisioned, orphan, framework]), new MockFileSystem())
            .Scan(CancellationToken.None)
            .ToDictionary(i => i.Name);

        Assert.Equal(["Mine", "Provisioned", "Microsoft.BingSearch"], items.Keys);
        Assert.True(items["Mine"].Store!.IsInstalledForUser);
        Assert.False(items["Microsoft.BingSearch"].Store!.IsInstalledForUser);
        Assert.False(items["Microsoft.BingSearch"].Store!.IsProvisioned);
    }

    [Fact]
    public async Task A_store_app_still_provisioned_counts_as_still_installed()
    {
        var item = new InstalledItem
        {
            Id = "store:Spotify_x",
            Name = "Spotify",
            Source = InstallSource.Store,
            Store = new StoreRegistration { PackageFullName = "Spotify_1.0_x64__x", PackageFamilyName = "Spotify_x" },
        };
        var leftBehind = item with { Store = item.Store with { IsInstalledForUser = false, IsProvisioned = true } };
        var checker = new ScannerInstallChecker(new Dictionary<InstallSource, Decluttr.Core.Scanning.IAppScanner>
        {
            [InstallSource.Store] = new FixedScanner([leftBehind]),
        });

        Assert.True(await checker.IsStillInstalledAsync(item, CancellationToken.None));
    }

    private sealed class FixedScanner(IReadOnlyList<InstalledItem> items) : Decluttr.Core.Scanning.IAppScanner
    {
        public string Name => "fixed";

        public Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken) => Task.FromResult(items);
    }
}
