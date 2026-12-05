using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.IO;
using Decluttr.Core.Models;
using Decluttr.Core.Safety;
using Decluttr.Core.Sizing;
using Decluttr.Core.Tests.Scanning;

namespace Decluttr.Core.Tests.Sizing;

public class FolderMeasurerTests
{
    private static MockFileData Bytes(int count) => new(new byte[count]);

    [Fact]
    public void AddsUpEveryFileInTheTree()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\App\a.exe"] = Bytes(100),
            [@"C:\App\sub\b.dll"] = Bytes(50),
            [@"C:\App\sub\deeper\c.dat"] = Bytes(7),
            [@"C:\Other\x.bin"] = Bytes(1000),
        });

        MeasureResult result = new FolderMeasurer(fs).MeasureFolder(@"C:\App\", [], CancellationToken.None);

        Assert.Equal(157, result.Bytes);
        Assert.Equal(3, result.Files);
        Assert.Equal(0, result.Unreadable);
    }

    [Fact]
    public void NeverFollowsJunctionsOrSymlinks()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\App\a.exe"] = Bytes(10),
            [@"C:\App\linked"] = new MockDirectoryData { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint },
            [@"C:\App\linked\huge.bin"] = Bytes(1_000_000),
            [@"C:\App\link.txt"] = new MockFileData(new byte[500]) { Attributes = FileAttributes.ReparsePoint },
        });

        Assert.Equal(10, new FolderMeasurer(fs).MeasureFolder(@"C:\App", [], CancellationToken.None).Bytes);
    }

    [Fact]
    public void DoesNotMeasureAFolderThatIsItselfALink()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\App"] = new MockDirectoryData { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint },
            [@"C:\App\a.exe"] = Bytes(10),
        });

        Assert.Equal(0, new FolderMeasurer(fs).MeasureFolder(@"C:\App", [], CancellationToken.None).Bytes);
    }

    [Fact]
    public void CountsCloudOnlyFilesAsZero()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\Data\local.txt"] = Bytes(10),
            [@"C:\Data\online-only.mp4"] = new MockFileData(new byte[5000]) { Attributes = FileAttributes.Offline },
            [@"C:\Data\placeholder.zip"] = new MockFileData(new byte[5000]) { Attributes = (FileAttributes)0x00400000 },
        });

        Assert.Equal(10, new FolderMeasurer(fs).MeasureFolder(@"C:\Data", [], CancellationToken.None).Bytes);
    }

    [Fact]
    public void SkipsExcludedSubfolders()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\Epic Games\Launcher\launcher.exe"] = Bytes(100),
            [@"C:\Epic Games\Fortnite\game.pak"] = Bytes(90_000),
        });

        MeasureResult result = new FolderMeasurer(fs).MeasureFolder(@"C:\Epic Games", [@"C:\EPIC GAMES\Fortnite\"], CancellationToken.None);

        Assert.Equal(100, result.Bytes);
    }

    [Fact]
    public void MissingFolderMeasuresAsEmpty() =>
        Assert.Equal(MeasureResult.Empty, new FolderMeasurer(new MockFileSystem()).MeasureFolder(@"C:\Nope", [], CancellationToken.None));

    [Fact]
    public void StopsWhenCancelled()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData> { [@"C:\App\a"] = Bytes(1) });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new FolderMeasurer(fs).MeasureFolder(@"C:\App", [], cts.Token));
    }

    [Fact]
    public void MeasuresPipPackagesFromTheirRecordFile()
    {
        const string Site = @"C:\Py\Lib\site-packages";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Site + @"\black\__init__.py"] = Bytes(100),
            [Site + @"\black\linegen.py"] = Bytes(200),
            [Site + @"\black-24.1.0.dist-info\METADATA"] = Bytes(10),
            [Site + @"\black-24.1.0.dist-info\RECORD"] = new(string.Join("\n",
                "black/__init__.py,sha256=abc,100",
                "black/linegen.py,sha256=def,200",
                "black/linegen.py,sha256=def,200",
                "black-24.1.0.dist-info/METADATA,sha256=x,10",
                "black-24.1.0.dist-info/RECORD,,",
                "../../Scripts/black.exe,sha256=y,30",
                "\"black/odd,name.py\",sha256=z,5",
                "black/deleted.py,sha256=q,999")),
            [@"C:\Py\Scripts\black.exe"] = Bytes(30),
            [Site + @"\black\odd,name.py"] = Bytes(5),
            [Site + @"\unrelated\big.bin"] = Bytes(1_000_000),
        });

        MeasureResult result = new FolderMeasurer(fs).MeasurePipRecord(Site + @"\black-24.1.0.dist-info", CancellationToken.None);

        long recordSize = fs.File.ReadAllBytes(Site + @"\black-24.1.0.dist-info\RECORD").Length;
        Assert.Equal(100 + 200 + 10 + 30 + 5 + recordSize, result.Bytes);
    }

    [Theory]
    [InlineData("a/b.py,sha256=x,1", "a/b.py")]
    [InlineData("\"a/b,c.py\",sha256=x,1", "a/b,c.py")]
    [InlineData("\"a/\"\"q\"\".py\",,", "a/\"q\".py")]
    [InlineData("", null)]
    public void RecordPath(string line, string? expected) => Assert.Equal(expected, FolderMeasurer.RecordPath(line));
}

public class ProtectedFoldersTests
{
    private static readonly ProtectedFolders Protected = new(TestMachine.Environment());

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"C:")]
    [InlineData(@"\\server\share")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"c:\windows\System32")]
    [InlineData(@"C:\Windows\Installer\{GUID}")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Program Files\WindowsApps")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\Test")]
    [InlineData(@"C:\Users\Test\AppData")]
    [InlineData(@"C:\Users\Test\AppData\Local")]
    [InlineData(@"C:\Users\Test\AppData\Roaming")]
    [InlineData(@"C:\Users\Test\AppData\LocalLow")]
    [InlineData(@"C:\Users\Test\AppData\Local\Programs")]
    [InlineData(@"""C:\Program Files""")]
    [InlineData("")]
    public void ProtectsSystemRoots(string path) => Assert.True(Protected.IsProtected(path));

    [Theory]
    [InlineData(@"C:\Program Files\Git")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Apex Legends")]
    [InlineData(@"C:\ProgramData\chocolatey\lib\jq")]
    [InlineData(@"C:\Users\Test\AppData\Local\Discord")]
    [InlineData(@"C:\Windows2")]
    [InlineData(@"D:\Games")]
    public void AllowsAppFoldersInsideThem(string path) => Assert.False(Protected.IsProtected(path));
}

public class PathUtilTests
{
    [Theory]
    [InlineData(@"C:\A\B", @"C:\A", true)]
    [InlineData(@"C:\A", @"C:\A", false)]
    [InlineData(@"C:\AB", @"C:\A", false)]
    [InlineData(@"C:\A\B", @"C:\", true)]
    [InlineData(@"c:\a\b\", @"C:\A\", true)]
    public void IsStrictlyUnder(string path, string root, bool expected) => Assert.Equal(expected, PathUtil.IsStrictlyUnder(path, root));

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"\\srv\share\", true)]
    [InlineData(@"\\srv\share\apps", false)]
    [InlineData(@"C:\Apps", false)]
    public void IsVolumeRoot(string path, bool expected) => Assert.Equal(expected, PathUtil.IsVolumeRoot(path));
}

public class FootprintBuilderTests
{
    private static InstalledItem Win32(string id, string? location) =>
        new() { Id = id, Name = id, Source = InstallSource.Win32, InstallLocation = location };

    private static FootprintBuilder Builder(MockFileSystem fs) => new(fs, TestMachine.Environment());

    [Fact]
    public void UsesTheInstallFolder_AndLeavesOutOtherItemsFoldersInsideIt()
    {
        var fs = TestMachine.Files(@"D:\Epic Games\Launcher\l.exe", @"D:\Epic Games\Fortnite\f.exe", @"D:\Other\o.exe");
        InstalledItem launcher = Win32("launcher", @"D:\Epic Games");
        InstalledItem fortnite = Win32("fortnite", @"D:\Epic Games\Fortnite\");

        var footprints = Builder(fs).BuildAll([launcher, fortnite, Win32("other", @"D:\Other")]);

        Footprint f = footprints["launcher"];
        Assert.Equal(@"D:\Epic Games", Assert.Single(f.Parts).Path);
        Assert.Equal([@"D:\Epic Games\Fortnite"], f.Excluded);
        Assert.Empty(footprints["fortnite"].Excluded);
    }

    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Users\Test\AppData\Local")]
    [InlineData(@"D:\Missing")]
    public void IgnoresProtectedOrMissingFolders(string location)
    {
        var fs = TestMachine.Files(@"C:\Program Files\x.exe", @"C:\x.exe", @"C:\Windows\System32\x.dll", @"C:\Users\Test\AppData\Local\x.dat");
        Assert.Empty(Builder(fs).BuildAll([Win32("bad", location)])["bad"].Parts);
    }

    [Fact]
    public void AProtectedFolderNeverCausesExclusions()
    {
        // An item claiming all of Program Files must not hide Git's folder from Git's own size... or claim it.
        var fs = TestMachine.Files(@"C:\Program Files\Git\git.exe");
        var footprints = Builder(fs).BuildAll([Win32("broken", @"C:\Program Files"), Win32("git", @"C:\Program Files\Git")]);

        Assert.Empty(footprints["broken"].Parts);
        Assert.Empty(footprints["git"].Excluded);
    }

    [Fact]
    public void StoreAppsIncludeTheirDataFolder()
    {
        var fs = TestMachine.Files(
            @"C:\Program Files\WindowsApps\Calc_1.0_x64__abc\calc.exe",
            @"C:\Users\Test\AppData\Local\Packages\Calc_abc\LocalState\s.dat");
        var item = new InstalledItem
        {
            Id = "store:Calc_abc",
            Name = "Calculator",
            Source = InstallSource.Store,
            InstallLocation = @"C:\Program Files\WindowsApps\Calc_1.0_x64__abc",
            Store = new StoreRegistration { PackageFullName = "Calc_1.0_x64__abc", PackageFamilyName = "Calc_abc" },
        };

        var parts = Builder(fs).BuildAll([item])[item.Id].Parts;

        Assert.Equal(["Install folder", "App data"], parts.Select(p => p.Label));
        Assert.Equal(@"C:\Users\Test\AppData\Local\Packages\Calc_abc", parts[1].Path);
    }

    [Fact]
    public void PipPackagesUseTheirDistInfo_NeverTheSharedFolder()
    {
        const string Site = @"C:\Py\site-packages";
        var fs = TestMachine.Files(
            Site + @"\typing_extensions-4.12.0.dist-info\RECORD",
            Site + @"\typing_extensions-4.11.0.dist-info\RECORD",
            Site + @"\other-1.0.dist-info\RECORD");
        var item = new InstalledItem
        {
            Id = "pip:x",
            Name = "Typing.Extensions",
            Version = "4.12.0",
            Source = InstallSource.Pip,
            InstallLocation = Site, // Even if set, a pip package must never own site-packages.
            Package = new PackageRef { Manager = InstallSource.Pip, PackageId = "typing-extensions", SharedLocation = Site },
        };

        FootprintPart part = Assert.Single(Builder(fs).BuildAll([item])[item.Id].Parts);

        Assert.Equal(FootprintKind.PipRecord, part.Kind);
        Assert.Equal(Site + @"\typing_extensions-4.12.0.dist-info", part.Path);
    }

    [Fact]
    public void PathItemsAreJustTheirExe()
    {
        var fs = TestMachine.Files(@"C:\Tools\jq.exe", @"C:\Tools\other.exe");
        var item = new InstalledItem { Id = "path:jq", Name = "jq", Source = InstallSource.Path, ExecutablePath = @"C:\Tools\jq.exe" };

        FootprintPart part = Assert.Single(Builder(fs).BuildAll([item])[item.Id].Parts);
        Assert.Equal((FootprintKind.File, @"C:\Tools\jq.exe"), (part.Kind, part.Path));
    }

    [Fact]
    public void ItemsWithNothingOnDiskHaveNoParts()
    {
        var item = new InstalledItem { Id = "winget:x", Name = "x", Source = InstallSource.Winget };
        Footprint footprint = Builder(new MockFileSystem()).BuildAll([item])[item.Id];

        Assert.Empty(footprint.Parts);
        Assert.Null(footprint.MissingFolder);
    }

    [Fact]
    public void NotesARegisteredInstallFolderThatNoLongerExists()
    {
        // Steam leaves uninstall entries behind for games whose folders are gone.
        var footprints = Builder(new MockFileSystem()).BuildAll(
        [
            Win32("apex", @"C:\Program Files (x86)\Steam\steamapps\common\Apex Legends\"),
            Win32("broken", @"C:\Program Files"),
        ]);

        Assert.Equal(@"C:\Program Files (x86)\Steam\steamapps\common\Apex Legends", footprints["apex"].MissingFolder);
        Assert.Null(footprints["broken"].MissingFolder); // A protected root is never reported as "missing".
    }

    [Theory]
    [InlineData("Typing.Extensions", "typing_extensions")]
    [InlineData("zope--interface", "zope_interface")]
    public void NormalizePipName(string name, string expected) => Assert.Equal(expected, FootprintBuilder.NormalizePipName(name));
}

public class SizeServiceTests
{
    private const string CacheFile = @"C:\Cache\sizes.json";

    private static readonly InstalledItem App = new() { Id = "app", Name = "App", Source = InstallSource.Win32, InstallLocation = @"D:\App" };
    private static readonly InstalledItem NoDisk = new() { Id = "nodisk", Name = "Nothing", Source = InstallSource.Winget };

    private static MockFileSystem Machine() => new(new Dictionary<string, MockFileData> { [@"D:\App\a.exe"] = new(new byte[1234]) });

    private static SizeService Service(MockFileSystem fs, DateTimeOffset now) =>
        new(new FootprintBuilder(fs, TestMachine.Environment()), new FolderMeasurer(fs), new SizeCache(fs, CacheFile), now: () => now);

    private static async Task<List<SizeUpdate>> Run(SizeService service, bool force = false, params InstalledItem[] items)
    {
        var updates = new List<SizeUpdate>();
        var progress = new Collecting(updates);
        await service.MeasureAsync(items, items, force, progress, CancellationToken.None);
        return updates;
    }

    [Fact]
    public async Task MeasuresAndReportsEachItem()
    {
        var updates = await Run(Service(Machine(), DateTimeOffset.Now), false, App, NoDisk);

        Assert.Contains(updates, u => u.ItemId == "nodisk" && u.State == SizeState.NotMeasurable && u.MissingFolder is null);
        Assert.Contains(updates, u => u.ItemId == "app" && u.State == SizeState.Queued);
        SizeUpdate done = Assert.Single(updates, u => u.State == SizeState.Measured);
        Assert.Equal(1234, done.Size!.Bytes);
        Assert.Equal("Install folder", Assert.Single(done.Size.Parts).Label);
    }

    [Fact]
    public async Task ReusesARecentCachedSize_UnlessForced()
    {
        var fs = Machine();
        var now = DateTimeOffset.Now;
        await Run(Service(fs, now), false, App);
        fs.File.WriteAllBytes(@"D:\App\a.exe", new byte[10]); // Changed since; the cache doesn't know.

        var cached = await Run(Service(fs, now.AddHours(1)), false, App);
        Assert.Equal(1234, Assert.Single(cached).Size!.Bytes);

        var forced = await Run(Service(fs, now.AddHours(1)), true, App);
        Assert.Equal(10, forced.Single(u => u.State == SizeState.Measured).Size!.Bytes);
    }

    [Fact]
    public async Task MeasuresAgain_WhenTheCacheIsOld_ShowingTheOldValueMeanwhile()
    {
        var fs = Machine();
        var now = DateTimeOffset.Now;
        await Run(Service(fs, now), false, App);
        fs.File.WriteAllBytes(@"D:\App\a.exe", new byte[10]);

        var updates = await Run(Service(fs, now.AddDays(2)), false, App);

        Assert.Equal(1234, updates.Single(u => u.State == SizeState.Queued).Size!.Bytes);
        Assert.Equal(10, updates.Single(u => u.State == SizeState.Measured).Size!.Bytes);
    }

    [Fact]
    public async Task IgnoresTheCache_WhenTheItemsPathsChanged()
    {
        var fs = Machine();
        fs.AddFile(@"E:\App\a.exe", new MockFileData(new byte[99]));
        var now = DateTimeOffset.Now;
        await Run(Service(fs, now), false, App);

        var moved = App with { InstallLocation = @"E:\App" };
        var updates = await Run(Service(fs, now), false, moved);

        Assert.Null(updates.Single(u => u.State == SizeState.Queued).Size);
        Assert.Equal(99, updates.Single(u => u.State == SizeState.Measured).Size!.Bytes);
    }

    [Fact]
    public async Task SurvivesADamagedCacheFile()
    {
        var fs = Machine();
        fs.AddFile(CacheFile, new MockFileData("{ not json"));

        var updates = await Run(Service(fs, DateTimeOffset.Now), false, App);

        Assert.Equal(1234, updates.Single(u => u.State == SizeState.Measured).Size!.Bytes);
        Assert.StartsWith("{", fs.File.ReadAllText(CacheFile));
    }

    private sealed class Collecting(List<SizeUpdate> updates) : IProgress<SizeUpdate>
    {
        public void Report(SizeUpdate value)
        {
            lock (updates)
            {
                updates.Add(value);
            }
        }
    }
}
