using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.History;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Restore;
using Decluttr.Core.Uninstall;

namespace Decluttr.Core.Tests.History;

public class RestorePointServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeRestore : ISystemRestore
    {
        public List<RestorePointInfo> Points { get; } = [];

        public uint Code { get; set; }

        /// <summary>Whether Create adds a point (Windows skips it when one was made in the last day).</summary>
        public bool Adds { get; set; } = true;

        public Exception? CreateThrows { get; set; }

        public Exception? ListThrows { get; set; }

        public int Creates { get; private set; }

        public IReadOnlyList<RestorePointInfo> List() => ListThrows is { } ex ? throw ex : Points.ToList();

        public uint Create(string description)
        {
            Creates++;
            if (CreateThrows is { } ex)
            {
                throw ex;
            }

            if (Adds)
            {
                Points.Add(new RestorePointInfo((uint)(Points.Count + 100), description, Now));
            }

            return Code;
        }
    }

    private static (RestorePointService Service, MockFileSystem Fs) Create(FakeRestore restore)
    {
        var fs = new MockFileSystem();
        return (new RestorePointService(restore, new ActionLog(fs, @"C:\Logs", () => Now), () => Now), fs);
    }

    [Fact]
    public void Reports_a_new_point()
    {
        var restore = new FakeRestore();
        restore.Points.Add(new RestorePointInfo(5, "older", Now.AddDays(-3)));

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.Created, result.Outcome);
        Assert.True(result.IsCovered);
        Assert.Equal("Decluttr: test", result.Point!.Description);
    }

    [Fact]
    public void A_skipped_request_is_covered_by_a_point_from_the_last_day()
    {
        var restore = new FakeRestore { Adds = false };
        restore.Points.Add(new RestorePointInfo(5, "this morning", Now.AddHours(-5)));
        restore.Points.Add(new RestorePointInfo(4, "last week", Now.AddDays(-7)));

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.CoveredByRecent, result.Outcome);
        Assert.Equal(5u, result.Point!.SequenceNumber);
        Assert.Contains("one restore point a day", result.Message);
    }

    [Fact]
    public void A_skipped_request_with_only_old_points_is_a_failure()
    {
        var restore = new FakeRestore { Adds = false };
        restore.Points.Add(new RestorePointInfo(4, "last week", Now.AddDays(-7)));

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.Failed, result.Outcome);
        Assert.False(result.IsCovered);
    }

    [Theory]
    [InlineData(1058u)]
    [InlineData(0x80070422u)]
    public void Recognises_system_protection_being_off(uint code)
    {
        var restore = new FakeRestore { Adds = false, Code = code };

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.Disabled, result.Outcome);
        Assert.Contains("System Protection", result.Message);
    }

    [Fact]
    public void An_error_code_without_a_new_point_fails_with_the_code()
    {
        var restore = new FakeRestore { Adds = false, Code = 0x80004005 };

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.Failed, result.Outcome);
        Assert.Contains("0x80004005", result.Message);
    }

    [Fact]
    public void An_exception_is_a_failure_not_a_crash()
    {
        var restore = new FakeRestore { CreateThrows = new UnauthorizedAccessException("Access denied ") };

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.Failed, result.Outcome);
        Assert.EndsWith("Access denied.", result.Message);
    }

    [Fact]
    public void Failing_to_check_the_result_is_a_failure()
    {
        var restore = new FakeRestore { ListThrows = new InvalidOperationException("WMI broken") };

        RestorePointResult result = Create(restore).Service.Create("Decluttr: test");

        Assert.Equal(RestorePointOutcome.Failed, result.Outcome);
        Assert.Equal(1, restore.Creates);
    }

    [Fact]
    public void Logs_the_request_and_the_outcome()
    {
        var (service, fs) = Create(new FakeRestore());

        service.Create("Decluttr: test");

        string log = fs.File.ReadAllText(fs.Directory.GetFiles(@"C:\Logs").Single());
        Assert.Contains("[restore] Creating a restore point: Decluttr: test", log);
        Assert.Contains("[restore] Created:", log);
    }
}

public class HistoryStoreTests
{
    private const string File = @"C:\Data\history.jsonl";
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static HistoryEntry Entry(string title, DateTimeOffset time) => new()
    {
        Time = time,
        Kind = HistoryKind.Uninstall,
        Title = title,
        Items = [new HistoryItem { Name = "App", Outcome = "Removed.", Succeeded = true, Bytes = 10 }],
        FreedBytes = 10,
    };

    [Fact]
    public void Saves_and_loads_runs_newest_first()
    {
        var store = new HistoryStore(new MockFileSystem(), File);

        Assert.True(store.Append(Entry("first", Now.AddHours(-1))));
        Assert.True(store.Append(Entry("second", Now)));

        IReadOnlyList<HistoryEntry> loaded = store.Load();
        Assert.Equal(["second", "first"], loaded.Select(e => e.Title));
        Assert.Equal(10, loaded[0].Items[0].Bytes);
        Assert.Equal(HistoryKind.Uninstall, loaded[0].Kind);
    }

    [Fact]
    public void Appending_keeps_earlier_runs_exactly()
    {
        var fs = new MockFileSystem();
        var store = new HistoryStore(fs, File);
        store.Append(Entry("first", Now));
        string before = fs.File.ReadAllText(File);

        store.Append(Entry("second", Now));

        Assert.StartsWith(before, fs.File.ReadAllText(File));
    }

    [Fact]
    public void Skips_damaged_lines_and_keeps_the_rest()
    {
        var fs = new MockFileSystem();
        var store = new HistoryStore(fs, File);
        store.Append(Entry("good", Now));
        fs.File.AppendAllText(File, "{ not json\n{\"Time\":\"2026-01-01T00:00:00+00:00\"}\n");
        store.Append(Entry("also good", Now.AddMinutes(1)));

        IReadOnlyList<HistoryEntry> loaded = store.Load();

        Assert.Equal(["also good", "good"], loaded.Select(e => e.Title));
        Assert.Equal(2, store.SkippedLines);
    }

    [Fact]
    public void A_missing_file_is_an_empty_history()
    {
        Assert.Empty(new HistoryStore(new MockFileSystem(), File).Load());
    }

    [Fact]
    public void Clear_deletes_only_the_history_file()
    {
        var fs = new MockFileSystem();
        fs.AddFile(@"C:\Data\logs\decluttr-20261205.log", new MockFileData("log"));
        fs.AddFile(@"C:\Data\backups\key.reg", new MockFileData("reg"));
        var store = new HistoryStore(fs, File);
        store.Append(Entry("x", Now));
        int changed = 0;
        store.Changed += (_, _) => changed++;

        store.Clear();

        Assert.Empty(store.Load());
        Assert.True(fs.File.Exists(@"C:\Data\logs\decluttr-20261205.log"));
        Assert.True(fs.File.Exists(@"C:\Data\backups\key.reg"));
        Assert.Equal(1, changed);
    }

    [Fact]
    public void A_failed_save_returns_false()
    {
        var fs = new MockFileSystem();
        fs.AddFile(File, new MockFileData("x") { AllowedFileShare = FileShare.None });
        var store = new HistoryStore(fs, File);

        Assert.False(store.Append(Entry("x", Now)));
    }

    [Fact]
    public void Builds_an_uninstall_entry_from_queue_results()
    {
        var a = new InstalledItem { Id = "a", Name = "Alpha", Source = InstallSource.Win32 };
        var b = new InstalledItem { Id = "b", Name = "Beta", Source = InstallSource.Store };
        var restore = new RestorePointResult(RestorePointOutcome.Created, "Restore point created at noon.", null);

        HistoryEntry entry = HistoryEntry.FromQueue(
            [new QueueResult(a, QueueItemState.Removed, "Removed.", 0), new QueueResult(b, QueueItemState.Failed, "Couldn't run it.", null)],
            id => id == "a" ? 1000 : 5000,
            restore,
            Now);

        Assert.Equal("Uninstalled 1 of 2 apps", entry.Title);
        Assert.Equal(1000, entry.FreedBytes);
        Assert.True(entry.FreedIsEstimate);
        Assert.Equal("Restore point created at noon.", entry.RestorePoint);
        Assert.True(entry.Items[0].Succeeded);
        Assert.Equal("Win32", entry.Items[0].Detail);
        Assert.Null(entry.Items[1].Bytes);
    }

    [Fact]
    public void Notes_when_there_was_no_restore_point()
    {
        var a = new InstalledItem { Id = "a", Name = "Alpha", Source = InstallSource.Win32 };
        var failed = new RestorePointResult(RestorePointOutcome.Disabled, "System Protection is off.", null);

        HistoryEntry entry = HistoryEntry.FromQueue([new QueueResult(a, QueueItemState.Removed, "Removed.", 0)], _ => null, failed, Now);

        Assert.Equal("Uninstalled 1 app", entry.Title);
        Assert.Equal("No restore point: System Protection is off.", entry.RestorePoint);
        Assert.Null(HistoryEntry.FromQueue([], _ => null, null, Now).RestorePoint);
    }

    [Fact]
    public void Builds_a_clean_up_entry_from_removal_results()
    {
        Leftover Make(string path, string app) => new()
        {
            ItemId = app,
            ItemName = app,
            Kind = LeftoverKind.Folder,
            Path = path,
            Reason = "r",
            Confidence = LeftoverConfidence.High,
        };

        HistoryEntry entry = HistoryEntry.FromRemoval(
            [
                new RemovalResult(Make(@"C:\a", "Studio"), RemovalState.Deleted, "Deleted.", 300),
                new RemovalResult(Make(@"C:\b", "Studio"), RemovalState.Kept, "Kept: shared.", 0),
            ],
            null,
            Now);

        Assert.Equal("Cleaned up leftovers of Studio", entry.Title);
        Assert.Equal(300, entry.FreedBytes);
        Assert.False(entry.FreedIsEstimate);
        Assert.Equal([true, false], entry.Items.Select(i => i.Succeeded));
        Assert.Equal(@"C:\a", entry.Items[0].Name);
    }
}
