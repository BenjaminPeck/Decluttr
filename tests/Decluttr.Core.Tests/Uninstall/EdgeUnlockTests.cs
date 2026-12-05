using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Logging;
using Decluttr.Core.Uninstall;

namespace Decluttr.Core.Tests.Uninstall;

public class EdgeUnlockTests
{
    private const string StateFile = @"C:\Data\edge-unlock.json";

    private sealed class FakeSettings : IEdgeSettings
    {
        // This PC's real starting values: UK region, no AllowUninstall anywhere.
        public Dictionary<EdgeValue, string?> Values { get; } = new()
        {
            [EdgeValue.UserRegionName] = "GB",
            [EdgeValue.UserRegionNation] = "242",
            [EdgeValue.DeviceRegion] = "242",
            [EdgeValue.AllowUninstall64] = null,
            [EdgeValue.AllowUninstall32] = null,
        };

        public bool Blocked { get; private set; }

        public HashSet<EdgeValue> FailWrites { get; } = [];

        public List<EdgeValue> Writes { get; } = [];

        /// <summary>What the uninstaller saw while it ran.</summary>
        public Dictionary<EdgeValue, string?> DuringRun { get; set; } = [];

        public string? Get(EdgeValue value) => Values.GetValueOrDefault(value);

        public void Set(EdgeValue value, string? data)
        {
            if (FailWrites.Contains(value))
            {
                throw new UnauthorizedAccessException("denied");
            }

            Writes.Add(value);
            Values[value] = data;
        }

        public void BlockReinstall() => Blocked = true;

        public Dictionary<EdgeValue, string?> Snapshot() => new(Values);
    }

    private static (EdgeUnlock Unlock, FakeSettings Settings, MockFileSystem Fs) Create()
    {
        var fs = new MockFileSystem();
        var settings = new FakeSettings();
        return (new EdgeUnlock(settings, fs, StateFile, new ActionLog(fs, @"C:\Logs")), settings, fs);
    }

    private static Func<Task<int>> Uninstaller(FakeSettings settings, int exitCode) => () =>
    {
        settings.DuringRun = settings.Snapshot();
        return Task.FromResult(exitCode);
    };

    [Fact]
    public async Task Unlocks_the_device_region_and_both_switches_only_while_the_uninstaller_runs()
    {
        var (unlock, settings, fs) = Create();
        Dictionary<EdgeValue, string?> before = settings.Snapshot();

        int code = await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        Assert.Equal(0, code);
        Assert.Equal("68", settings.DuringRun[EdgeValue.DeviceRegion]);
        Assert.Equal("IE", settings.DuringRun[EdgeValue.UserRegionName]);
        Assert.Equal("1", settings.DuringRun[EdgeValue.AllowUninstall64]);
        Assert.Equal("1", settings.DuringRun[EdgeValue.AllowUninstall32]);
        Assert.Equal(before, settings.Values);
        Assert.False(fs.File.Exists(StateFile));
    }

    [Fact]
    public async Task Keeps_values_that_were_already_there()
    {
        var (unlock, settings, _) = Create();
        settings.Values[EdgeValue.AllowUninstall32] = "0";

        await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        Assert.Equal("0", settings.Values[EdgeValue.AllowUninstall32]);
    }

    [Fact]
    public async Task Blocks_reinstalling_only_when_Edge_was_removed()
    {
        var (unlock, settings, _) = Create();

        await unlock.RunUnlockedAsync(Uninstaller(settings, 93));
        Assert.False(settings.Blocked);

        await unlock.RunUnlockedAsync(Uninstaller(settings, 0));
        Assert.True(settings.Blocked);
    }

    [Fact]
    public async Task Puts_settings_back_when_the_uninstaller_throws()
    {
        var (unlock, settings, fs) = Create();
        Dictionary<EdgeValue, string?> before = settings.Snapshot();

        await Assert.ThrowsAsync<InvalidOperationException>(() => unlock.RunUnlockedAsync(() => throw new InvalidOperationException("boom")));

        Assert.Equal(before, settings.Values);
        Assert.False(fs.File.Exists(StateFile));
        Assert.False(settings.Blocked);
    }

    [Fact]
    public async Task Puts_back_what_was_changed_when_a_later_change_is_refused()
    {
        var (unlock, settings, fs) = Create();
        Dictionary<EdgeValue, string?> before = settings.Snapshot();
        settings.FailWrites.Add(EdgeValue.AllowUninstall64);
        bool ran = false;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => unlock.RunUnlockedAsync(() =>
        {
            ran = true;
            return Task.FromResult(0);
        }));

        Assert.False(ran);
        Assert.Equal(before, settings.Values);
        Assert.False(fs.File.Exists(StateFile)); // Nothing left to restore.
    }

    [Fact]
    public async Task Carries_on_when_Windows_protects_the_device_region()
    {
        var (unlock, settings, fs) = Create();
        settings.FailWrites.Add(EdgeValue.DeviceRegion); // Windows guards it beyond its permissions.

        int code = await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        Assert.Equal(0, code);
        Assert.Equal("242", settings.DuringRun[EdgeValue.DeviceRegion]);
        Assert.Equal("1", settings.DuringRun[EdgeValue.AllowUninstall64]);
        Assert.Null(settings.Values[EdgeValue.AllowUninstall64]);
        Assert.Equal("GB", settings.Values[EdgeValue.UserRegionName]);
        Assert.False(fs.File.Exists(StateFile));
        Assert.Contains("Windows protects the device region", fs.File.ReadAllText(fs.Directory.GetFiles(@"C:\Logs").Single()));
    }

    [Fact]
    public async Task Restoring_skips_values_that_never_changed()
    {
        var (unlock, settings, _) = Create();
        settings.FailWrites.Add(EdgeValue.AllowUninstall64); // e.g. no admin rights.

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => unlock.RunUnlockedAsync(Uninstaller(settings, 0)));

        Assert.DoesNotContain(EdgeValue.AllowUninstall32, settings.Writes);
        Assert.Equal("GB", settings.Values[EdgeValue.UserRegionName]);
        Assert.Equal("242", settings.Values[EdgeValue.DeviceRegion]);
    }

    [Fact]
    public void Restores_settings_left_by_an_interrupted_run()
    {
        var (unlock, settings, fs) = Create();
        fs.AddFile(StateFile, new MockFileData("""{"Values":{"UserRegionName":"US","UserRegionNation":"244","DeviceRegion":"244","AllowUninstall64":null,"AllowUninstall32":null}}"""));
        foreach ((EdgeValue value, string data) in EdgeUnlock.Unlocked)
        {
            settings.Values[value] = data;
        }

        Assert.True(unlock.RestoreIfInterrupted());

        Assert.Equal("244", settings.Values[EdgeValue.DeviceRegion]);
        Assert.Equal("US", settings.Values[EdgeValue.UserRegionName]);
        Assert.Null(settings.Values[EdgeValue.AllowUninstall64]);
        Assert.False(fs.File.Exists(StateFile));
        Assert.False(unlock.RestoreIfInterrupted());
    }

    [Fact]
    public void Restores_a_file_saved_by_the_earlier_version()
    {
        var (unlock, settings, fs) = Create();
        fs.AddFile(StateFile, new MockFileData("""{"RegionName":"GB","RegionNation":"242","AllowUninstall":null}"""));
        settings.Values[EdgeValue.UserRegionName] = "IE";
        settings.Values[EdgeValue.UserRegionNation] = "68";

        Assert.True(unlock.RestoreIfInterrupted());

        Assert.Equal(("GB", "242"), (settings.Values[EdgeValue.UserRegionName], settings.Values[EdgeValue.UserRegionNation]));
        Assert.False(fs.File.Exists(StateFile));
    }

    [Fact]
    public async Task An_interrupted_run_is_restored_before_saving_again()
    {
        var (unlock, settings, fs) = Create();
        fs.AddFile(StateFile, new MockFileData("""{"Values":{"UserRegionName":"US","UserRegionNation":"244","DeviceRegion":"244","AllowUninstall64":null,"AllowUninstall32":null}}"""));
        settings.Values[EdgeValue.DeviceRegion] = "68"; // Left over from the crash.

        await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        Assert.Equal("244", settings.Values[EdgeValue.DeviceRegion]); // The real region, not Ireland.
    }

    [Fact]
    public async Task Keeps_the_saved_file_when_putting_settings_back_fails()
    {
        var (unlock, settings, fs) = Create();

        await unlock.RunUnlockedAsync(() =>
        {
            settings.FailWrites.Add(EdgeValue.DeviceRegion);
            return Task.FromResult(0);
        });

        Assert.True(fs.File.Exists(StateFile)); // Retried on the next start.
        settings.FailWrites.Clear();
        Assert.True(unlock.RestoreIfInterrupted());
        Assert.Equal("242", settings.Values[EdgeValue.DeviceRegion]);
    }

    [Fact]
    public async Task Changes_nothing_if_the_saved_values_cannot_be_written()
    {
        var settings = new FakeSettings();
        var fs = new MockFileSystem();
        fs.AddFile(StateFile, new MockFileData("{}") { AllowedFileShare = FileShare.None });
        var unlock = new EdgeUnlock(settings, fs, StateFile, new ActionLog(fs, @"C:\Logs"));
        bool ran = false;

        await Assert.ThrowsAnyAsync<Exception>(() => unlock.RunUnlockedAsync(() =>
        {
            ran = true;
            return Task.FromResult(0);
        }));

        Assert.False(ran);
        Assert.Empty(settings.Writes);
    }

    [Fact]
    public async Task Logs_what_it_changed_and_restored()
    {
        var (unlock, settings, fs) = Create();

        await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        string log = fs.File.ReadAllText(fs.Directory.GetFiles(@"C:\Logs").Single());
        Assert.Contains("[edge] Saved UserRegionName=GB", log);
        Assert.Contains("DeviceRegion=242", log);
        Assert.Contains("and the device region, where Windows allowed it", log);
        Assert.Contains("Restored UserRegionName=GB", log);
        Assert.Contains("DoNotUpdateToEdgeWithChromium", log);
    }
}
