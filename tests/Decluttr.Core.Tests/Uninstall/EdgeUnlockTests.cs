using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Logging;
using Decluttr.Core.Uninstall;

namespace Decluttr.Core.Tests.Uninstall;

public class EdgeUnlockTests
{
    private const string StateFile = @"C:\Data\edge-unlock.json";

    private sealed class FakeSettings : IEdgeSettings
    {
        public string? Name { get; set; } = "GB";
        public string? Nation { get; set; } = "242";
        public int? AllowUninstall { get; set; }
        public bool Blocked { get; private set; }
        public bool FailRegionWrites { get; set; }

        /// <summary>What the uninstaller saw while it ran.</summary>
        public (string? Name, string? Nation, int? Allow) DuringRun { get; set; }

        public (string? Name, string? Nation) GetRegion() => (Name, Nation);

        public void SetRegion(string? name, string? nation)
        {
            if (FailRegionWrites)
            {
                throw new UnauthorizedAccessException("denied");
            }

            (Name, Nation) = (name, nation);
        }

        public int? GetAllowUninstall() => AllowUninstall;

        public void SetAllowUninstall(int? value) => AllowUninstall = value;

        public void BlockReinstall() => Blocked = true;
    }

    private static (EdgeUnlock Unlock, FakeSettings Settings, MockFileSystem Fs) Create()
    {
        var fs = new MockFileSystem();
        var settings = new FakeSettings();
        return (new EdgeUnlock(settings, fs, StateFile, new ActionLog(fs, @"C:\Logs")), settings, fs);
    }

    private static Func<Task<int>> Uninstaller(FakeSettings settings, int exitCode) => () =>
    {
        settings.DuringRun = (settings.Name, settings.Nation, settings.AllowUninstall);
        return Task.FromResult(exitCode);
    };

    [Fact]
    public async Task Unlocks_only_while_the_uninstaller_runs()
    {
        var (unlock, settings, fs) = Create();

        int code = await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        Assert.Equal(0, code);
        Assert.Equal(("IE", "68", (int?)1), settings.DuringRun);
        Assert.Equal(("GB", "242", (int?)null), (settings.Name, settings.Nation, settings.AllowUninstall));
        Assert.False(fs.File.Exists(StateFile));
    }

    [Fact]
    public async Task Keeps_an_AllowUninstall_value_that_was_already_there()
    {
        var (unlock, settings, _) = Create();
        settings.AllowUninstall = 0;

        await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        Assert.Equal(0, settings.AllowUninstall);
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

        await Assert.ThrowsAsync<InvalidOperationException>(() => unlock.RunUnlockedAsync(() => throw new InvalidOperationException("boom")));

        Assert.Equal(("GB", "242", (int?)null), (settings.Name, settings.Nation, settings.AllowUninstall));
        Assert.False(fs.File.Exists(StateFile));
        Assert.False(settings.Blocked);
    }

    [Fact]
    public void Restores_settings_left_by_an_interrupted_run()
    {
        var (unlock, settings, fs) = Create();
        fs.AddFile(StateFile, new MockFileData("""{"RegionName":"US","RegionNation":"244","AllowUninstall":null}"""));
        (settings.Name, settings.Nation, settings.AllowUninstall) = ("IE", "68", 1);

        Assert.True(unlock.RestoreIfInterrupted());

        Assert.Equal(("US", "244", (int?)null), (settings.Name, settings.Nation, settings.AllowUninstall));
        Assert.False(fs.File.Exists(StateFile));
        Assert.False(unlock.RestoreIfInterrupted());
    }

    [Fact]
    public async Task An_interrupted_run_is_restored_before_saving_again()
    {
        var (unlock, settings, _) = Create();
        var fs2 = new MockFileSystem();
        fs2.AddFile(StateFile, new MockFileData("""{"RegionName":"US","RegionNation":"244","AllowUninstall":null}"""));
        var unlock2 = new EdgeUnlock(settings, fs2, StateFile, new ActionLog(fs2, @"C:\Logs"));
        (settings.Name, settings.Nation) = ("IE", "68"); // Left over from the crash.

        await unlock2.RunUnlockedAsync(Uninstaller(settings, 0));

        // The real region comes back, not Ireland.
        Assert.Equal(("US", "244"), (settings.Name, settings.Nation));
        _ = unlock;
    }

    [Fact]
    public async Task Keeps_the_saved_file_when_putting_settings_back_fails()
    {
        var (unlock, settings, fs) = Create();

        await unlock.RunUnlockedAsync(() =>
        {
            settings.FailRegionWrites = true;
            return Task.FromResult(0);
        });

        Assert.True(fs.File.Exists(StateFile)); // Retried on the next start.
        settings.FailRegionWrites = false;
        Assert.True(unlock.RestoreIfInterrupted());
        Assert.Equal(("GB", "242"), (settings.Name, settings.Nation));
    }

    [Fact]
    public async Task Changes_nothing_if_the_saved_values_cannot_be_written()
    {
        var (_, settings, _) = Create();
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
        Assert.Equal(("GB", "242", (int?)null), (settings.Name, settings.Nation, settings.AllowUninstall));
    }

    [Fact]
    public async Task Logs_what_it_changed_and_restored()
    {
        var (unlock, settings, fs) = Create();

        await unlock.RunUnlockedAsync(Uninstaller(settings, 0));

        string log = fs.File.ReadAllText(fs.Directory.GetFiles(@"C:\Logs").Single());
        Assert.Contains("[edge] Saved region GB/242", log);
        Assert.Contains("Region set to Ireland", log);
        Assert.Contains("Restored region GB/242", log);
        Assert.Contains("DoNotUpdateToEdgeWithChromium", log);
    }
}
