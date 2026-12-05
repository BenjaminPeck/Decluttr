using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Settings;

namespace Decluttr.Core.Tests.Settings;

public class JsonSettingsStoreTests
{
    private const string SettingsPath = @"C:\Users\Test\AppData\Local\Decluttr\settings.json";

    [Fact]
    public void Load_ReturnsDefaults_WhenFileIsMissing()
    {
        var store = new JsonSettingsStore(new MockFileSystem(), SettingsPath);

        AppSettings settings = store.Load();

        Assert.Equal(AppTheme.System, settings.Theme);
        Assert.True(settings.CreateRestorePointBeforeRemoval);
    }

    [Fact]
    public void Load_ReturnsDefaults_WhenFileIsCorrupt()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [SettingsPath] = new MockFileData("{ this is not json"),
        });

        AppSettings settings = new JsonSettingsStore(fs, SettingsPath).Load();

        Assert.Equal(new AppSettings(), settings);
    }

    [Fact]
    public void SaveThenLoad_RoundTrips_AndCreatesDirectory()
    {
        var fs = new MockFileSystem();
        var store = new JsonSettingsStore(fs, SettingsPath);
        var saved = new AppSettings { Theme = AppTheme.Dark, CreateRestorePointBeforeRemoval = false };

        store.Save(saved);

        Assert.True(fs.File.Exists(SettingsPath));
        Assert.False(fs.File.Exists(SettingsPath + ".tmp"));
        Assert.Equal(saved, store.Load());
    }

    [Fact]
    public void Load_KeepsDefaults_ForMissingProperties()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [SettingsPath] = new MockFileData("""{ "Theme": "Light" }"""),
        });

        AppSettings settings = new JsonSettingsStore(fs, SettingsPath).Load();

        Assert.Equal(AppTheme.Light, settings.Theme);
        Assert.True(settings.CreateRestorePointBeforeRemoval);
    }
}
