using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Cleaner;
using Decluttr.Core.History;
using Decluttr.Core.Logging;
using Decluttr.Core.Tests.Scanning;

namespace Decluttr.Core.Tests.Cleaner;

public class StorageCleanerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private const string Temp = @"C:\Users\Test\AppData\Local\Temp";
    private const string WinTemp = @"C:\Windows\Temp";
    private const string Update = @"C:\Windows\SoftwareDistribution\Download";
    private const string Explorer = @"C:\Users\Test\AppData\Local\Microsoft\Windows\Explorer";
    private const string Chrome = @"C:\Users\Test\AppData\Local\Google\Chrome\User Data";

    private sealed class FakeProcesses : IProcessChecker
    {
        public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool IsRunning(string processName) => Running.Contains(processName);
    }

    private sealed class FakeBin : IRecycleBin
    {
        public long Bytes { get; set; }

        public long Items { get; set; }

        public int Emptied { get; private set; }

        public (long Bytes, long Items) Query() => (Bytes, Items);

        public void Empty()
        {
            Emptied++;
            Bytes = 0;
            Items = 0;
        }
    }

    private sealed record Machine(StorageCleaner Cleaner, MockFileSystem Fs, FakeProcesses Processes, FakeBin Bin);

    private static Machine Create(MockFileSystem fs)
    {
        var processes = new FakeProcesses();
        var bin = new FakeBin();
        return new Machine(new StorageCleaner(fs, TestMachine.Environment(), processes, bin, new ActionLog(fs, @"C:\Logs"), () => Now), fs, processes, bin);
    }

    /// <summary>A file of <paramref name="bytes"/> last changed <paramref name="hoursAgo"/> hours ago.</summary>
    private static void Add(MockFileSystem fs, string path, int bytes = 100, double hoursAgo = 48)
    {
        DateTime when = Now.UtcDateTime.AddHours(-hoursAgo);
        fs.AddFile(path, new MockFileData(new byte[bytes]) { CreationTime = when, LastWriteTime = when, LastAccessTime = when });
    }

    private static CleanCategory Category(StorageCleaner cleaner, string id) => cleaner.Categories().Single(c => c.Id == id);

    [Fact]
    public void Ticks_the_everyday_categories_by_default_and_not_the_caches()
    {
        var fs = new MockFileSystem();
        Add(fs, Chrome + @"\Default\Cache\data_0");
        IReadOnlyList<CleanCategory> categories = Create(fs).Cleaner.Categories();

        Assert.Equal(["user-temp", "windows-temp", "windows-update", "crash-reports", "recycle-bin"], categories.Where(c => c.TickedByDefault).Select(c => c.Id));
        Assert.False(categories.Single(c => c.Id == "thumbnails").TickedByDefault);
        Assert.False(categories.Single(c => c.Id == "browser-chrome").TickedByDefault);
    }

    [Fact]
    public void Finds_old_temp_files_and_leaves_recent_ones()
    {
        var fs = new MockFileSystem();
        Add(fs, Temp + @"\old.tmp", 300);
        Add(fs, Temp + @"\sub\older.log", 200, hoursAgo: 500);
        Add(fs, Temp + @"\fresh.tmp", 50, hoursAgo: 2);
        Machine m = Create(fs);

        CategoryScan scan = m.Cleaner.Scan(Category(m.Cleaner, "user-temp"));

        Assert.Equivalent(new[] { Temp + @"\old.tmp", Temp + @"\sub\older.log" }, scan.Files.Select(f => f.Path), strict: true);
        Assert.Equal(500, scan.TotalBytes);
        Assert.Equal(1, scan.TooRecent);
    }

    [Fact]
    public async Task Cleans_files_and_empty_folders_but_keeps_the_folder_itself()
    {
        var fs = new MockFileSystem();
        Add(fs, Temp + @"\old.tmp", 300);
        Add(fs, Temp + @"\sub\deeper\older.log", 200);
        Add(fs, Temp + @"\fresh.tmp", 50, hoursAgo: 1);
        Machine m = Create(fs);
        CategoryScan scan = m.Cleaner.Scan(Category(m.Cleaner, "user-temp"));

        CleanResult result = (await m.Cleaner.CleanAsync([scan])).Single();

        Assert.Equal(CleanState.Cleaned, result.State);
        Assert.Equal(500, result.FreedBytes);
        Assert.Equal(2, result.Deleted);
        Assert.False(fs.Directory.Exists(Temp + @"\sub"));
        Assert.True(fs.File.Exists(Temp + @"\fresh.tmp"));
        Assert.True(fs.Directory.Exists(Temp));
    }

    [Fact]
    public async Task Skips_files_in_use_without_forcing_them()
    {
        var fs = new MockFileSystem();
        Add(fs, WinTemp + @"\a.tmp");
        Add(fs, WinTemp + @"\locked.tmp");
        fs.GetFile(WinTemp + @"\locked.tmp").AllowedFileShare = FileShare.None;
        Machine m = Create(fs);

        CleanResult result = (await m.Cleaner.CleanAsync([m.Cleaner.Scan(Category(m.Cleaner, "windows-temp"))])).Single();

        Assert.Equal(CleanState.PartlyCleaned, result.State);
        Assert.Equal((1, 1), (result.Deleted, result.Skipped));
        Assert.True(fs.File.Exists(WinTemp + @"\locked.tmp"));
        Assert.Contains("in use", result.Message);
    }

    [Fact]
    public async Task Never_follows_or_deletes_links()
    {
        var fs = new MockFileSystem();
        Add(fs, Temp + @"\a.tmp");
        fs.AddDirectory(Temp + @"\link");
        Add(fs, Temp + @"\link\through-link.txt");
        fs.DirectoryInfo.New(Temp + @"\link").Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint;
        Add(fs, Temp + @"\filelink.txt");
        fs.File.SetAttributes(Temp + @"\filelink.txt", FileAttributes.ReparsePoint);
        Machine m = Create(fs);

        CategoryScan scan = m.Cleaner.Scan(Category(m.Cleaner, "user-temp"));
        await m.Cleaner.CleanAsync([scan]);

        Assert.Equal([Temp + @"\a.tmp"], scan.Files.Select(f => f.Path));
        Assert.True(fs.File.Exists(Temp + @"\link\through-link.txt"));
        Assert.True(fs.File.Exists(Temp + @"\filelink.txt"));
        Assert.True(fs.Directory.Exists(Temp + @"\link"));
    }

    [Fact]
    public async Task Refuses_anything_outside_the_categorys_folders_even_if_listed()
    {
        var fs = new MockFileSystem();
        Add(fs, @"C:\Users\Test\Documents\thesis.docx");
        Add(fs, @"C:\Windows\System32\kernel32.dll");
        Machine m = Create(fs);
        CleanCategory temp = Category(m.Cleaner, "user-temp");
        var forged = new CategoryScan
        {
            Category = temp,
            Files = [new(@"C:\Users\Test\Documents\thesis.docx", 100), new(@"C:\Windows\System32\kernel32.dll", 100), new(Temp + @"\..\..\Local\x", 1)],
        };

        CleanResult result = (await m.Cleaner.CleanAsync([forged])).Single();

        Assert.Equal(0, result.Deleted);
        Assert.True(fs.File.Exists(@"C:\Users\Test\Documents\thesis.docx"));
        Assert.True(fs.File.Exists(@"C:\Windows\System32\kernel32.dll"));
    }

    [Fact]
    public async Task Refuses_a_category_whose_folder_is_not_one_Decluttr_cleans()
    {
        var fs = new MockFileSystem();
        Add(fs, @"C:\Users\Test\Documents\a.txt");
        Machine m = Create(fs);
        var rogue = new CleanCategory { Id = "rogue", Name = "Rogue", Description = "", Glyph = "", Roots = [@"C:\Users\Test\Documents"] };

        CategoryScan scan = m.Cleaner.Scan(rogue);
        CleanResult result = (await m.Cleaner.CleanAsync([scan with { Files = [new(@"C:\Users\Test\Documents\a.txt", 1)] }])).Single();

        Assert.Empty(scan.Files);
        Assert.Equal(0, result.Deleted);
        Assert.True(fs.File.Exists(@"C:\Users\Test\Documents\a.txt"));
    }

    [Fact]
    public async Task Leaves_a_file_used_again_since_the_scan()
    {
        var fs = new MockFileSystem();
        Add(fs, Update + @"\pkg.cab");
        Machine m = Create(fs);
        CategoryScan scan = m.Cleaner.Scan(Category(m.Cleaner, "windows-update"));
        fs.File.SetLastWriteTimeUtc(Update + @"\pkg.cab", Now.UtcDateTime.AddMinutes(-5));

        CleanResult result = (await m.Cleaner.CleanAsync([scan])).Single();

        Assert.True(fs.File.Exists(Update + @"\pkg.cab"));
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public void Thumbnail_cache_matches_only_its_own_files()
    {
        var fs = new MockFileSystem();
        Add(fs, Explorer + @"\thumbcache_256.db", 1000, hoursAgo: 1);
        Add(fs, Explorer + @"\iconcache_32.db", 10, hoursAgo: 1);
        Add(fs, Explorer + @"\ExplorerStartupLog.etl");
        Add(fs, Explorer + @"\sub\thumbcache_96.db");
        Machine m = Create(fs);

        CategoryScan scan = m.Cleaner.Scan(Category(m.Cleaner, "thumbnails"));

        Assert.Equivalent(new[] { Explorer + @"\thumbcache_256.db", Explorer + @"\iconcache_32.db" }, scan.Files.Select(f => f.Path), strict: true);
    }

    [Fact]
    public async Task Browser_cache_needs_the_browser_closed_and_keeps_the_profile()
    {
        var fs = new MockFileSystem();
        Add(fs, Chrome + @"\Default\Cache\Cache_Data\f_000001", 400);
        Add(fs, Chrome + @"\Profile 2\Code Cache\js\abc", 100);
        Add(fs, Chrome + @"\Default\Cookies");
        Add(fs, Chrome + @"\Default\History");
        Add(fs, Chrome + @"\Default\Login Data");
        Add(fs, Chrome + @"\System Profile\Cache\x");
        Machine m = Create(fs);
        m.Processes.Running.Add("chrome");
        CleanCategory chrome = Category(m.Cleaner, "browser-chrome");

        CategoryScan open = m.Cleaner.Scan(chrome);
        Assert.Equal("Close Chrome to clean its cache.", open.Blocked);
        Assert.Equal(CleanState.Failed, (await m.Cleaner.CleanAsync([open])).Single().State);
        Assert.True(fs.File.Exists(Chrome + @"\Default\Cache\Cache_Data\f_000001"));

        m.Processes.Running.Clear();
        CleanResult result = (await m.Cleaner.CleanAsync([m.Cleaner.Scan(chrome)])).Single();

        Assert.Equal(500, result.FreedBytes);
        Assert.All(["Cookies", "History", "Login Data"], f => Assert.True(fs.File.Exists(Chrome + @"\Default\" + f)));
        Assert.True(fs.File.Exists(Chrome + @"\System Profile\Cache\x"));
        Assert.True(fs.Directory.Exists(Chrome + @"\Default\Cache"));
    }

    [Fact]
    public async Task Empties_the_Recycle_Bin_through_Windows()
    {
        Machine m = Create(new MockFileSystem());
        m.Bin.Bytes = 5000;
        m.Bin.Items = 3;
        CleanCategory bin = Category(m.Cleaner, "recycle-bin");

        CategoryScan scan = m.Cleaner.Scan(bin);
        CleanResult result = (await m.Cleaner.CleanAsync([scan])).Single();

        Assert.Equal((5000L, 3L), (scan.TotalBytes, scan.ItemCount));
        Assert.Equal(1, m.Bin.Emptied);
        Assert.Equal(5000, result.FreedBytes);
        Assert.Equal(CleanState.NothingToDo, (await m.Cleaner.CleanAsync([m.Cleaner.Scan(bin)])).Single().State);
        Assert.Equal(1, m.Bin.Emptied);
    }

    [Fact]
    public async Task One_category_failing_does_not_stop_the_rest()
    {
        var fs = new MockFileSystem();
        Add(fs, Temp + @"\a.tmp");
        Machine m = Create(fs);
        var bin = new ThrowingBin();
        var cleaner = new StorageCleaner(fs, TestMachine.Environment(), m.Processes, bin, new ActionLog(fs, @"C:\Logs"), () => Now);

        IReadOnlyList<CleanResult> results = await cleaner.CleanAsync(
        [
            new CategoryScan { Category = Category(cleaner, "recycle-bin") },
            cleaner.Scan(Category(cleaner, "user-temp")),
        ]);

        Assert.Equal(CleanState.Failed, results[0].State);
        Assert.Equal(CleanState.Cleaned, results[1].State);
        Assert.Contains("[cleaner] Recycle Bin: Couldn't clean it", fs.File.ReadAllText(fs.Directory.GetFiles(@"C:\Logs").Single()));
    }

    private sealed class ThrowingBin : IRecycleBin
    {
        public (long Bytes, long Items) Query() => (10, 1);

        public void Empty() => throw new InvalidOperationException("shell said no");
    }

    [Fact]
    public void History_records_each_category_and_the_space_freed()
    {
        var category = new CleanCategory { Id = "x", Name = "Your temporary files", Description = "", Glyph = "" };
        HistoryEntry entry = HistoryEntry.FromCleaning(
        [
            new CleanResult(category, CleanState.Cleaned, "Deleted 2 files.", 500, 2, 0),
            new CleanResult(category with { Name = "Recycle Bin" }, CleanState.Failed, "Couldn't.", 0, 0, 0),
        ], null, Now);

        Assert.Equal(HistoryKind.Cleaner, entry.Kind);
        Assert.Equal("Cleaned 2 kinds of junk", entry.Title);
        Assert.Equal(500, entry.FreedBytes);
        Assert.Equal([true, false], entry.Items.Select(i => i.Succeeded));
    }
}
