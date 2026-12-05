using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Tests.Leftovers;
using Decluttr.Core.Tests.Scanning;
using Decluttr.Core.Uninstall;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Uninstall;

public class EdgeDirectRemovalTests
{
    private const string Edge = @"C:\Program Files (x86)\Microsoft\Edge";
    private const string App = Edge + @"\Application";
    private const string Version = App + @"\158.0.4370.61";
    private const string WebView = @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\158.0.4370.61\msedgewebview2.exe";
    private const string EdgeCore = @"C:\Program Files (x86)\Microsoft\EdgeCore\158.0.4370.61\msedge.dll";
    private const string EdgeUpdate = @"C:\Program Files (x86)\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe";
    private const string Profile = @"C:\Users\Test\AppData\Local\Microsoft\Edge\User Data\Default\Bookmarks";
    private const string Backups = @"C:\Data\backups";

    private const string StartMenuLink = LeftoverMachine.CommonStartMenu + @"\Microsoft Edge.lnk";
    private const string DesktopLink = LeftoverMachine.Desktop + @"\Microsoft Edge.lnk";
    private const string TaskbarLink = LeftoverMachine.Roaming + @"\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\Microsoft Edge.lnk";
    private const string ChromeLink = LeftoverMachine.StartMenu + @"\Google Chrome.lnk";
    private const string WebViewLink = LeftoverMachine.CommonStartMenu + @"\WebView tool.lnk";

    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Microsoft Edge";
    private const string AppPathsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe";
    private const string BrowserKey = @"SOFTWARE\Clients\StartMenuInternet\Microsoft Edge";
    private const string HtmlKey = @"SOFTWARE\Classes\MSEdgeHTM";
    private const string ClientsKey = @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + EdgeDirectRemoval.EdgeAppId;
    private const string ClientStateKey = @"SOFTWARE\Microsoft\EdgeUpdate\ClientState\" + EdgeDirectRemoval.EdgeAppId;
    private const string ActiveSetupKey = @"SOFTWARE\Microsoft\Active Setup\Installed Components\" + EdgeDirectRemoval.EdgeActiveSetupId;
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\MicrosoftEdgeElevationService";
    private const string WebViewUninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Microsoft EdgeWebView";
    private const string RegisteredApps = @"SOFTWARE\RegisteredApplications";

    internal sealed class FakeEdgeSystem : IEdgeSystem
    {
        public Dictionary<(RegistryView View, string Key, string Name), string> Values { get; } = [];

        public List<int> Processes { get; } = [];

        public List<int> Killed { get; } = [];

        public List<string> DeletedServices { get; } = [];

        public Dictionary<string, int> HardLinks { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> AtRestart { get; } = [];

        public bool FailSchedule { get; set; }

        public string? ReadString(RegistryHive hive, RegistryView view, string keyPath, string? name) =>
            Values.TryGetValue((view, keyPath, name ?? string.Empty), out string? value) ? value : null;

        public void DeleteValue(RegistryHive hive, RegistryView view, string keyPath, string name) => Values.Remove((view, keyPath, name));

        public IReadOnlyList<int> ProcessesInside(string folder) => Processes.ToList();

        public void Kill(int processId)
        {
            Killed.Add(processId);
            Processes.Remove(processId);
        }

        public void StopAndDeleteService(string name)
        {
            DeletedServices.Add(name);
            Values.Remove((RegistryView.Registry64, @"SYSTEM\CurrentControlSet\Services\" + name, "ImagePath"));
        }

        public int HardLinkCount(string file) => HardLinks.GetValueOrDefault(file, 1);

        public void DeleteAtRestart(string path)
        {
            if (FailSchedule)
            {
                throw new UnauthorizedAccessException("no rights");
            }

            AtRestart.Add(path);
        }
    }

    private sealed record Machine(EdgeDirectRemoval Removal, MockFileSystem Fs, FakeEdgeSystem System, FakeRegistryEditor Registry, FakeShortcuts Shortcuts);

    /// <summary>This PC as it really is: Edge, WebView2 and Edge Update side by side, Edge pinned and on the desktop.</summary>
    private static Machine Create(FakeRegistryEditor? registry = null, MockFileSystem? fs = null)
    {
        fs ??= LeftoverMachine.Files(
            App + @"\msedge.exe",
            Version + @"\msedge.dll",
            Version + @"\elevation_service.exe",
            Version + @"\Installer\setup.exe",
            WebView,
            EdgeCore,
            EdgeUpdate,
            Profile,
            StartMenuLink,
            DesktopLink,
            TaskbarLink,
            ChromeLink,
            WebViewLink);

        var shortcuts = new FakeShortcuts()
            .Add(StartMenuLink, App + @"\msedge.exe")
            .Add(DesktopLink, App + @"\msedge.exe")
            .Add(TaskbarLink, App + @"\msedge.exe")
            .Add(ChromeLink, @"C:\Program Files\Google\Chrome\Application\chrome.exe")
            .Add(WebViewLink, WebView);

        var system = new FakeEdgeSystem();
        const string exe = "\"" + App + "\\msedge.exe\"";
        system.Values[(RegistryView.Registry32, UninstallKey, "InstallLocation")] = App;
        system.Values[(RegistryView.Registry64, AppPathsKey, string.Empty)] = App + @"\msedge.exe";
        system.Values[(RegistryView.Registry64, BrowserKey + @"\shell\open\command", string.Empty)] = exe;
        system.Values[(RegistryView.Registry64, HtmlKey + @"\shell\open\command", string.Empty)] = exe + " --single-argument %1";
        system.Values[(RegistryView.Registry32, ClientsKey, "name")] = "Microsoft Edge";
        system.Values[(RegistryView.Registry32, ActiveSetupKey, "StubPath")] = "\"" + Version + "\\Installer\\setup.exe\" --configure-user-settings --verbose-logging --system-level --msedge --channel=stable";
        system.Values[(RegistryView.Registry64, ServiceKey, "ImagePath")] = "\"" + Version + "\\elevation_service.exe\"";
        system.Values[(RegistryView.Registry64, RegisteredApps, "Microsoft Edge")] = @"Software\Clients\StartMenuInternet\Microsoft Edge\Capabilities";

        // Look-alikes that aren't Edge's: WebView2's entry, and an App Paths entry pointing at WebView2.
        system.Values[(RegistryView.Registry32, WebViewUninstallKey, "InstallLocation")] = @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application";
        system.Values[(RegistryView.Registry32, AppPathsKey, string.Empty)] = WebView;

        registry ??= new FakeRegistryEditor(UninstallKey, AppPathsKey, BrowserKey, HtmlKey, ClientsKey, ClientStateKey, ActiveSetupKey, ServiceKey, RegisteredApps, WebViewUninstallKey);
        var removal = new EdgeDirectRemoval(
            fs, registry, system, shortcuts, LeftoverMachine.Environment, new ActionLog(fs, @"C:\Logs"), Backups,
            now: () => new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero),
            delay: _ => Task.CompletedTask);
        return new Machine(removal, fs, system, registry, shortcuts);
    }

    private static string[] Keys(EdgeRemovalTargets targets) => targets.RegistryKeys.Select(k => k.KeyPath).ToArray();

    [Fact]
    public void Finds_only_Edges_own_things()
    {
        EdgeRemovalTargets targets = Create().Removal.Inspect()!;

        Assert.Equal(Edge, targets.ProgramFolder);
        Assert.Equivalent(new[] { StartMenuLink, DesktopLink, TaskbarLink }, targets.Shortcuts, strict: true); // Not Chrome's, nor one pointing at WebView2.
        Assert.Equivalent(new[] { UninstallKey, AppPathsKey, BrowserKey, ActiveSetupKey, HtmlKey, ClientsKey, ClientStateKey }, Keys(targets), strict: true);
        Assert.Equal(RegistryView.Registry64, targets.RegistryKeys.Single(k => k.KeyPath == AppPathsKey).View); // Not the 32-bit look-alike.
        Assert.Equal(["MicrosoftEdgeElevationService"], targets.Services);
        Assert.True(targets.RegisteredApplication);
    }

    [Fact]
    public void Describes_every_item_for_the_confirmation()
    {
        string[] lines = Create().Removal.Inspect()!.Describe().ToArray();

        Assert.Equal(Edge + @"\ (the whole folder)", lines[0]);
        Assert.Contains("Service: MicrosoftEdgeElevationService", lines);
        Assert.Contains(DesktopLink, lines);
        Assert.Contains(lines, l => l.StartsWith(@"HKLM\" + UninstallKey, StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("RegisteredApplications", StringComparison.Ordinal));
        Assert.Equal(1 + 1 + 3 + 7 + 1, lines.Length);
    }

    [Fact]
    public void Finds_nothing_when_Edge_is_not_there()
    {
        Assert.Null(Create(fs: LeftoverMachine.Files(WebView, EdgeUpdate)).Removal.Inspect());
    }

    [Fact]
    public void Finds_nothing_when_Edges_folder_is_a_link()
    {
        MockFileSystem fs = LeftoverMachine.Files(App + @"\msedge.exe");
        fs.DirectoryInfo.New(Edge).Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint;

        Assert.Null(Create(fs: fs).Removal.Inspect());
    }

    [Fact]
    public async Task Removes_Edge_and_keeps_WebView2_EdgeCore_Edge_Update_and_the_profile()
    {
        Machine m = Create();
        m.System.Processes.AddRange([101, 102]);
        EdgeRemovalTargets approved = m.Removal.Inspect()!;

        EdgeRemovalResult result = await m.Removal.RemoveAsync(approved);

        Assert.Empty(result.Problems);
        Assert.False(result.RestartNeeded);
        Assert.Equal([101, 102], m.System.Killed);
        Assert.False(m.Fs.Directory.Exists(Edge));
        Assert.All([WebView, EdgeCore, EdgeUpdate, Profile, ChromeLink, WebViewLink], path => Assert.True(m.Fs.File.Exists(path), path + " should be kept"));
        Assert.All([StartMenuLink, DesktopLink, TaskbarLink], path => Assert.False(m.Fs.File.Exists(path)));
        Assert.Equal(["MicrosoftEdgeElevationService"], m.System.DeletedServices);
        Assert.All(approved.RegistryKeys, key => Assert.False(m.Registry.KeyExists(key)));
        Assert.True(m.Registry.KeyExists(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry32, WebViewUninstallKey)));
        Assert.False(m.System.Values.ContainsKey((RegistryView.Registry64, RegisteredApps, "Microsoft Edge")));
        Assert.True(m.Registry.KeyExists(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry64, RegisteredApps))); // Only Edge's value went.
    }

    [Fact]
    public async Task Backs_up_every_registry_key_before_deleting_it()
    {
        Machine m = Create();
        EdgeRemovalTargets approved = m.Removal.Inspect()!;

        await m.Removal.RemoveAsync(approved);

        // Service + 7 keys + RegisteredApplications, each exported before its delete.
        Assert.Equal(9, m.Registry.ExportedFiles.Count);
        Assert.All(m.Registry.ExportedFiles, file => Assert.StartsWith(Backups + @"\20261205-100000 HKLM_", file, StringComparison.Ordinal));
        Assert.Equal("export", m.Registry.Calls[0]);
        for (int i = 0; i < m.Registry.Calls.Count; i++)
        {
            if (m.Registry.Calls[i] == "delete")
            {
                Assert.Equal("export", m.Registry.Calls[i - 1]);
            }
        }
    }

    [Fact]
    public async Task Counts_no_space_for_files_shared_with_WebView2()
    {
        Machine m = Create();
        m.System.HardLinks[Version + @"\msedge.dll"] = 3; // Also EdgeWebView's and EdgeCore's copy.

        EdgeRemovalResult result = await m.Removal.RemoveAsync(m.Removal.Inspect()!);

        Assert.Equal(300, result.FreedBytes); // msedge.exe, elevation_service.exe, setup.exe: 100 bytes each.
    }

    [Fact]
    public async Task Files_in_use_are_deleted_at_the_next_restart()
    {
        Machine m = Create();
        string locked = Version + @"\elevation_service.exe";
        m.Fs.GetFile(locked).AllowedFileShare = FileShare.None;

        EdgeRemovalResult result = await m.Removal.RemoveAsync(m.Removal.Inspect()!);

        Assert.Empty(result.Problems);
        Assert.True(result.RestartNeeded);
        Assert.Equal([locked, Version, App, Edge], m.System.AtRestart);
        Assert.False(m.Fs.File.Exists(Version + @"\msedge.dll"));
        Assert.False(m.Fs.File.Exists(DesktopLink));
        Assert.Contains("delete", m.Registry.Calls);
    }

    [Fact]
    public async Task Keeps_the_registry_entries_when_files_cannot_be_removed()
    {
        Machine m = Create();
        m.Fs.GetFile(Version + @"\elevation_service.exe").AllowedFileShare = FileShare.None;
        m.System.FailSchedule = true;
        EdgeRemovalTargets approved = m.Removal.Inspect()!;

        EdgeRemovalResult result = await m.Removal.RemoveAsync(approved);

        Assert.Contains(result.Problems, p => p.Contains("elevation_service.exe", StringComparison.Ordinal));
        Assert.Contains(result.Problems, p => p.Contains("registry entries were kept", StringComparison.Ordinal));
        Assert.DoesNotContain("delete", m.Registry.Calls);
        Assert.True(m.Fs.File.Exists(DesktopLink));
        Assert.True(m.System.Values.ContainsKey((RegistryView.Registry64, RegisteredApps, "Microsoft Edge")));
    }

    [Fact]
    public async Task Never_follows_a_link_inside_Edges_folder()
    {
        Machine m = Create();
        m.Fs.AddDirectory(App + @"\link");
        m.Fs.DirectoryInfo.New(App + @"\link").Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint;
        m.Fs.AddFile(App + @"\link\important.txt", new MockFileData("pretend this is somewhere else"));

        EdgeRemovalResult result = await m.Removal.RemoveAsync(m.Removal.Inspect()!);

        Assert.True(m.Fs.File.Exists(App + @"\link\important.txt"));
        Assert.False(m.Fs.File.Exists(App + @"\msedge.exe"));
        Assert.Contains(result.Problems, p => p.Contains("never follows links", StringComparison.Ordinal));
        Assert.DoesNotContain(App, m.System.AtRestart); // The folders around the link stay.
        Assert.DoesNotContain("delete", m.Registry.Calls);
    }

    [Fact]
    public async Task Keeps_a_key_whose_backup_failed()
    {
        var registry = new FakeRegistryEditor(UninstallKey, AppPathsKey, BrowserKey, HtmlKey, ClientsKey, ClientStateKey, ActiveSetupKey, ServiceKey, RegisteredApps) { FailExport = true };
        Machine m = Create(registry);

        EdgeRemovalResult result = await m.Removal.RemoveAsync(m.Removal.Inspect()!);

        Assert.DoesNotContain("delete", m.Registry.Calls);
        Assert.Empty(m.System.DeletedServices);
        Assert.True(m.System.Values.ContainsKey((RegistryView.Registry64, RegisteredApps, "Microsoft Edge")));
        Assert.Contains(result.Problems, p => p.Contains("its backup failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removes_only_what_was_approved_and_still_points_at_Edge()
    {
        Machine m = Create();
        EdgeRemovalTargets approved = m.Removal.Inspect()! with
        {
            Shortcuts = [StartMenuLink],
            RegisteredApplication = false,
        };

        // Since the confirmation, App Paths was changed to point somewhere else.
        m.System.Values[(RegistryView.Registry64, AppPathsKey, string.Empty)] = @"C:\Other\msedge.exe";

        await m.Removal.RemoveAsync(approved);

        Assert.False(m.Fs.File.Exists(StartMenuLink));
        Assert.True(m.Fs.File.Exists(DesktopLink));
        Assert.True(m.Fs.File.Exists(TaskbarLink));
        Assert.True(m.Registry.KeyExists(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry64, AppPathsKey)));
        Assert.True(m.System.Values.ContainsKey((RegistryView.Registry64, RegisteredApps, "Microsoft Edge")));
    }

    [Fact]
    public async Task Removes_nothing_if_Edge_is_not_where_it_was_confirmed()
    {
        Machine m = Create();
        EdgeRemovalTargets approved = m.Removal.Inspect()! with { ProgramFolder = @"C:\Program Files\Microsoft\Edge" };

        EdgeRemovalResult result = await m.Removal.RemoveAsync(approved);

        Assert.Contains(result.Problems, p => p.Contains("nothing was removed", StringComparison.Ordinal));
        Assert.True(m.Fs.File.Exists(App + @"\msedge.exe"));
        Assert.Empty(m.Registry.Calls);
        Assert.Empty(m.System.Killed);
    }

    [Fact]
    public async Task Logs_what_it_did()
    {
        Machine m = Create();

        await m.Removal.RemoveAsync(m.Removal.Inspect()!);

        string log = m.Fs.File.ReadAllText(m.Fs.Directory.GetFiles(@"C:\Logs").Single());
        Assert.Contains("[edge] Edge's uninstaller refused, so Decluttr is removing Edge directly.", log);
        Assert.Contains("Removed the service MicrosoftEdgeElevationService.", log);
        Assert.Contains("Backed up HKLM", log);
        Assert.Contains("Edge removed.", log);
    }
}

public class EdgeFallbackTests
{
    private const string Edge = @"C:\Program Files (x86)\Microsoft\Edge";

    private sealed class NoStore : IStorePackageRemoval
    {
        public Task RemoveEverywhereAsync(string fullName, string familyName) => Task.CompletedTask;
    }

    private sealed class Settings : IEdgeSettings
    {
        public bool Blocked { get; private set; }

        public string? Get(EdgeValue value) => null;

        public void Set(EdgeValue value, string? data)
        {
        }

        public void BlockReinstall() => Blocked = true;
    }

    private static (UninstallExecutor Executor, MockFileSystem Fs, Settings Settings, EdgeDirectRemoval Direct) Create()
    {
        var fs = LeftoverMachine.Files(Edge + @"\Application\msedge.exe");
        var log = new ActionLog(fs, @"C:\Logs");
        var settings = new Settings();
        var direct = new EdgeDirectRemoval(
            fs, new FakeRegistryEditor(), new EdgeDirectRemovalTests.FakeEdgeSystem(), new FakeShortcuts(), LeftoverMachine.Environment, log, @"C:\Data\backups",
            delay: _ => Task.CompletedTask);
        var unlock = new EdgeUnlock(settings, fs, @"C:\Data\edge-unlock.json", log);
        return (new UninstallExecutor(new NoStore(), unlock, direct), fs, settings, direct);
    }

    private static UninstallPlan EdgePlan(int exitCode, EdgeRemovalTargets? targets) => new()
    {
        Item = new InstalledItem { Id = "win32:edge", Name = "Microsoft Edge", Source = InstallSource.Win32 },
        Kind = UninstallKind.EdgeUnlocked,
        Program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
        Arguments = $"/d /c exit {exitCode}",
        IsQuiet = true,
        Description = "test",
        EdgeTargets = targets,
    };

    [Fact]
    public async Task Removes_Edge_directly_when_its_uninstaller_refuses()
    {
        var (executor, fs, settings, direct) = Create();

        int code = await executor.RunAsync(EdgePlan(93, direct.Inspect()));

        Assert.Equal(0, code);
        Assert.False(fs.Directory.Exists(Edge));
        Assert.True(settings.Blocked);
    }

    [Fact]
    public async Task Leaves_Edge_alone_when_its_uninstaller_worked_or_failed_otherwise()
    {
        var (executor, fs, _, direct) = Create();

        Assert.Equal(1, await executor.RunAsync(EdgePlan(1, direct.Inspect())));
        Assert.True(fs.Directory.Exists(Edge));
    }

    [Fact]
    public async Task Without_a_confirmed_list_the_refusal_is_reported()
    {
        var (executor, fs, _, _) = Create();

        Assert.Equal(93, await executor.RunAsync(EdgePlan(93, targets: null)));
        Assert.True(fs.Directory.Exists(Edge));
    }
}

public class EdgePlannerTargetsTests
{
    [Fact]
    public void Lists_the_direct_removal_only_when_confirming()
    {
        const string setup = @"C:\Program Files (x86)\Microsoft\Edge\Application\158.0.4370.61\Installer\setup.exe";
        var fs = LeftoverMachine.Files(setup, @"C:\Windows\System32\cmd.exe");
        var direct = new EdgeDirectRemoval(
            fs, new FakeRegistryEditor(), new EdgeDirectRemovalTests.FakeEdgeSystem(), new FakeShortcuts(), LeftoverMachine.Environment,
            new ActionLog(fs, @"C:\Logs"), @"C:\Data\backups");
        var planner = new UninstallPlanner(fs, TestMachine.Environment(), new ProtectionService(new ProtectedList(fs, @"C:\Data\protected.json")), direct);
        var edge = new InstalledItem
        {
            Id = "win32:edge",
            Name = "Microsoft Edge",
            Source = InstallSource.Win32,
            Win32 = new Win32Registration
            {
                Hive = RegistryHive.LocalMachine,
                View = RegistryView.Registry32,
                KeyPath = "k",
                KeyName = "Microsoft Edge",
                UninstallString = "\"" + setup + "\" --uninstall --msedge --channel=stable --system-level --verbose-logging",
            },
        };

        Assert.Null(planner.Plan(edge).Plan!.EdgeTargets);
        UninstallPlan confirming = planner.Plan(edge, forConfirmation: true).Plan!;
        Assert.Equal(@"C:\Program Files (x86)\Microsoft\Edge", confirming.EdgeTargets!.ProgramFolder);
        Assert.Contains("removes the items listed below itself", confirming.Warning);
    }
}
