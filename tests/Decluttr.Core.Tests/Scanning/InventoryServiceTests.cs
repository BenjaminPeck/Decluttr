using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Tests.Scanning;

public class InventoryServiceTests
{
    private sealed class StubScanner(string name, Func<CancellationToken, Task<IReadOnlyList<InstalledItem>>> scan) : IAppScanner
    {
        public string Name => name;

        public Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken) => scan(cancellationToken);
    }

    private static StubScanner Returns(string name, params InstalledItem[] items) =>
        new(name, _ => Task.FromResult<IReadOnlyList<InstalledItem>>(items));

    private static InstalledItem Win32(string name, string? version = null, string? location = null) =>
        new() { Id = "win32:" + name, Name = name, Source = InstallSource.Win32, Version = version, InstallLocation = location };

    private static InstalledItem Pm(InstallSource source, string name, string id, string? version = null) =>
        new() { Id = $"{source}:{id}", Name = name, Source = source, Version = version, Package = new PackageRef { Manager = source, PackageId = id } };

    [Fact]
    public void Merge_AttachesWingetAndChocoIdsToMatchingApps()
    {
        var merged = InventoryService.Merge(
        [
            Win32("Adobe Acrobat (64-bit)", "26.0"),
            Win32("Google Chrome"),
            Pm(InstallSource.Winget, "Adobe Acrobat (64-bit)", "Adobe.Acrobat.Reader.64-bit"),
            Pm(InstallSource.Chocolatey, "Google Chrome", "googlechrome"),
            Pm(InstallSource.Winget, "Portable Thing", "Vendor.Portable"),
        ]);

        Assert.Equal(3, merged.Count);
        Assert.Equal("Adobe.Acrobat.Reader.64-bit", Assert.Single(merged.Single(i => i.Name.StartsWith("Adobe")).AlsoManagedBy).PackageId);
        Assert.Equal(InstallSource.Chocolatey, Assert.Single(merged.Single(i => i.Name == "Google Chrome").AlsoManagedBy).Manager);
        Assert.Equal(InstallSource.Winget, merged.Single(i => i.Name == "Portable Thing").Source);
    }

    [Fact]
    public void Merge_PrefersTheSameVersion_WhenNamesCollide()
    {
        var merged = InventoryService.Merge(
        [
            Win32("Python 3.12", "3.12.1"),
            Win32("Python 3.12 ", "3.12.4"),
            Pm(InstallSource.Winget, "Python 3.12", "Python.Python.3.12", "3.12.4"),
        ]);

        Assert.Empty(merged.Single(i => i.Version == "3.12.1").AlsoManagedBy);
        Assert.Single(merged.Single(i => i.Version == "3.12.4").AlsoManagedBy);
    }

    [Fact]
    public void Merge_MatchesWingetTruncatedNamesByUniquePrefix()
    {
        var merged = InventoryService.Merge(
        [
            Win32("Microsoft Visual Studio Code (User)"),
            Pm(InstallSource.Winget, "Microsoft Visual Studio", "Microsoft.VisualStudioCode"),
        ]);

        Assert.Single(merged);
        Assert.Single(merged[0].AlsoManagedBy);
    }

    [Fact]
    public void Merge_NeverMergesPipNpmOrScoopItems()
    {
        var merged = InventoryService.Merge([Win32("requests"), Pm(InstallSource.Pip, "requests", "requests")]);
        Assert.Equal(2, merged.Count);
    }

    [Theory]
    [InlineData("Adobe Acrobat (64-bit)", "adobeacrobat")]
    [InlineData("Git version 2.45", "gitversion245")]
    [InlineData("7-Zip 24.08 (x64)", "7zip2408")]
    [InlineData("(only brackets)", "")]
    public void NormalizeName_KeepsLettersAndDigits(string name, string expected) =>
        Assert.Equal(expected, InventoryService.NormalizeName(name));

    [Fact]
    public async Task ScanAsync_ReportsProgressAsScannersFinish_AndCompletesAtTheEnd()
    {
        var slow = new TaskCompletionSource<IReadOnlyList<InstalledItem>>();
        var service = new InventoryService([Returns("Win32", Win32("Fast")), new StubScanner("winget", _ => slow.Task)]);
        var snapshots = new List<InventorySnapshot>();
        var progress = new SynchronousProgress(snapshots.Add);

        Task<InventorySnapshot> scan = service.ScanAsync(progress, CancellationToken.None);
        await WaitUntil(() => snapshots.Count >= 1);

        Assert.Equal(["Fast"], snapshots[0].Items.Select(i => i.Name));
        Assert.Equal(["winget"], snapshots[0].Pending);
        Assert.False(snapshots[0].IsComplete);

        slow.SetResult([Pm(InstallSource.Winget, "Portable", "P.P")]);
        InventorySnapshot final = await scan;

        Assert.True(final.IsComplete);
        Assert.Equal(2, final.Items.Count);
        Assert.Empty(final.Pending);
    }

    [Fact]
    public async Task ScanAsync_KeepsGoing_WhenAScannerFails()
    {
        var service = new InventoryService(
        [
            new StubScanner("pip", _ => throw new InvalidOperationException("pip exploded")),
            Returns("Win32", Win32("Survivor")),
        ]);

        InventorySnapshot result = await service.ScanAsync(null, CancellationToken.None);

        Assert.Equal("Survivor", Assert.Single(result.Items).Name);
        ScanFailure failure = Assert.Single(result.Failures);
        Assert.Equal("pip", failure.Scanner);
        Assert.Equal("pip exploded", failure.Message);
    }

    [Fact]
    public async Task ScanAsync_StopsWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var service = new InventoryService([new StubScanner("slow", async ct => { await Task.Delay(Timeout.Infinite, ct); return []; })]);

        Task scan = service.ScanAsync(null, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
    }

    [Fact]
    public async Task ScanAsync_AddsLooseExecutables_SkippingFoldersOfListedApps()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\Tools\jq.exe"] = new(""),
            [@"C:\Tools\readme.txt"] = new(""),
            [@"D:\Apps\Editor\bin\editor.exe"] = new(""),
        });
        var env = TestMachine.Environment(@"C:\Tools;D:\Apps\Editor\bin");
        var service = new InventoryService(
            [Returns("Win32", Win32("Editor", location: @"D:\Apps\Editor"))],
            new PathExecutableScanner(fs, env, _ => ("jq project", "1.7")));

        InventorySnapshot result = await service.ScanAsync(null, CancellationToken.None);

        InstalledItem jq = Assert.Single(result.Items, i => i.Source == InstallSource.Path);
        Assert.Equal("jq", jq.Name);
        Assert.Equal(@"C:\Tools\jq.exe", jq.ExecutablePath);
        Assert.Equal("jq project", jq.Publisher);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    /// <summary>Reports on the calling thread, unlike Progress&lt;T&gt;, so tests are deterministic.</summary>
    private sealed class SynchronousProgress(Action<InventorySnapshot> report) : IProgress<InventorySnapshot>
    {
        private readonly object _lock = new();

        public void Report(InventorySnapshot value)
        {
            lock (_lock)
            {
                report(value);
            }
        }
    }
}

public class PathExecutableScannerTests
{
    private static IReadOnlyList<InstalledItem> Scan(MockFileSystem fs, string path, params string[] owned) =>
        new PathExecutableScanner(fs, TestMachine.Environment(path), _ => (null, null)).Scan(owned, CancellationToken.None);

    [Fact]
    public void IgnoresSystemAndProgramFolders()
    {
        var fs = TestMachine.Files(
            @"C:\Windows\System32\cmd.exe",
            @"C:\Program Files\Git\cmd\git.exe",
            @"C:\Program Files (x86)\Thing\thing.exe",
            @"C:\ProgramData\chocolatey\bin\choco.exe",
            @"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\winget.exe",
            @"C:\Tools\ok.exe");

        var items = Scan(fs, @"C:\Windows\System32;C:\Program Files\Git\cmd;C:\Program Files (x86)\Thing;C:\ProgramData\chocolatey\bin;C:\Users\Test\AppData\Local\Microsoft\WindowsApps;C:\Tools");

        Assert.Equal("ok", Assert.Single(items).Name);
    }

    [Fact]
    public void IgnoresPackageManagerFolders()
    {
        var fs = TestMachine.Files(
            @"C:\Users\Test\scoop\shims\rg.exe",
            @"C:\Users\Test\AppData\Roaming\npm\tsc.exe",
            @"C:\Users\Test\.dotnet\tools\dotnet-ef.exe",
            @"C:\Users\Test\AppData\Roaming\Python\Python313\Scripts\black.exe");

        Assert.Empty(Scan(fs, @"C:\Users\Test\scoop\shims;C:\Users\Test\AppData\Roaming\npm;C:\Users\Test\.dotnet\tools;C:\Users\Test\AppData\Roaming\Python\Python313\Scripts"));
    }

    [Fact]
    public void MatchesWholeFolderNamesOnly()
    {
        // "C:\Tools2" is not inside "C:\Tools".
        var fs = TestMachine.Files(@"C:\Tools2\x.exe");
        Assert.Single(Scan(fs, @"C:\Tools2", @"C:\Tools"));
    }

    [Fact]
    public void NeverTreatsADriveRootAsOwned()
    {
        var fs = TestMachine.Files(@"D:\bin\x.exe");
        Assert.Single(Scan(fs, @"D:\bin", @"D:\"));
    }

    [Fact]
    public void ListsEachExecutableOnce_EvenIfPathRepeatsAFolder()
    {
        var fs = TestMachine.Files(@"C:\Tools\a.exe", @"C:\Tools\b.exe");
        var items = Scan(fs, @"C:\Tools;C:\Tools\;""C:\Tools""");
        Assert.Equal(["a", "b"], items.Select(i => i.Name).Order());
    }

    [Fact]
    public void SkipsMissingPathFolders() => Assert.Empty(Scan(new MockFileSystem(), @"C:\DoesNotExist"));

    [Theory]
    [InlineData(@"C:\Tools\sub", @"C:\Tools", true)]
    [InlineData(@"C:\Tools", @"C:\Tools\", true)]
    [InlineData(@"C:\Tools2", @"C:\Tools", false)]
    [InlineData(@"c:\tools", @"C:\TOOLS", true)]
    public void IsSameOrUnder(string path, string root, bool expected) =>
        Assert.Equal(expected, Decluttr.Core.IO.PathUtil.IsSameOrUnder(path, root));
}
