using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning;
using Decluttr.Core.Tests.Fakes;
using Decluttr.Core.Tests.Scanning;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Leftovers;

internal static class LeftoverMachine
{
    public const string Roaming = @"C:\Users\Test\AppData\Roaming";
    public const string Local = @"C:\Users\Test\AppData\Local";
    public const string StartMenu = @"C:\Users\Test\AppData\Roaming\Microsoft\Windows\Start Menu\Programs";
    public const string CommonStartMenu = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs";
    public const string Desktop = @"C:\Users\Test\Desktop";

    public static ScanEnvironment Environment => TestMachine.Environment();

    public static LeftoverGuard Guard => new(Environment);

    public static InstalledItem Win32(string name, string? publisher = null, string? location = null, string id = "") => new()
    {
        Id = id.Length > 0 ? id : "win32:" + name,
        Name = name,
        Source = InstallSource.Win32,
        Publisher = publisher,
        InstallLocation = location,
        Win32 = new Win32Registration
        {
            Hive = RegistryHive.LocalMachine,
            View = RegistryView.Registry64,
            KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + name.Replace(" ", string.Empty),
            KeyName = name.Replace(" ", string.Empty),
        },
    };

    public static MockFileSystem Files(params string[] paths)
    {
        var fs = new MockFileSystem();
        foreach (string path in paths)
        {
            if (path.EndsWith('\\'))
            {
                fs.AddDirectory(path.TrimEnd('\\'));
            }
            else
            {
                fs.AddFile(path, new MockFileData(new byte[100]));
            }
        }

        return fs;
    }
}

internal sealed class FakeShortcuts : IShortcutReader
{
    private readonly Dictionary<string, string?> _targets = new(StringComparer.OrdinalIgnoreCase);

    public FakeShortcuts Add(string shortcut, string? target)
    {
        _targets[shortcut] = target;
        return this;
    }

    public string? GetTarget(string shortcutPath) => _targets.TryGetValue(shortcutPath, out string? t) ? t : null;
}

public class LeftoverNamesTests
{
    [Theory]
    [InlineData("Notepad++", "notepad")]
    [InlineData("7-Zip 23.01 (x64)", "7zip2301x64")]
    [InlineData("  ", "")]
    public void Compact_keeps_letters_and_digits_only(string name, string expected) =>
        Assert.Equal(expected, LeftoverNames.Compact(name));

    [Theory]
    [InlineData("Microsoft")]
    [InlineData("Common Files")]
    [InlineData("Updater")]
    [InlineData("AB")]
    [InlineData("Packages")]
    public void Generic_names_never_match(string name) => Assert.True(LeftoverNames.IsGeneric(name));

    [Fact]
    public void Same_compares_whole_names_only()
    {
        Assert.True(LeftoverNames.Same("VLC media player", "VLC Media-Player"));
        Assert.False(LeftoverNames.Same("VLC", "VLC media player"));
        Assert.False(LeftoverNames.Same("", ""));
    }

    [Theory]
    [InlineData("7-Zip 23.01 (x64)", "7-Zip")]
    [InlineData("Python 3.12.1 (64-bit)", "Python")]
    [InlineData("Some App v2", "Some App")]
    [InlineData("Tool - 2024", "Tool")]
    public void AppNames_include_the_name_without_version(string name, string stripped)
    {
        IReadOnlyList<string> names = LeftoverNames.AppNames(LeftoverMachine.Win32(name));
        Assert.Contains(name, names);
        Assert.Contains(stripped, names);
    }

    [Fact]
    public void AppNames_include_the_install_folder_name_but_not_generic_names()
    {
        IReadOnlyList<string> names = LeftoverNames.AppNames(LeftoverMachine.Win32("Updater", location: @"C:\Program Files\Acme Studio"));
        Assert.Equal(["Acme Studio"], names);
    }

    [Theory]
    [InlineData("Acme, Inc.", "Acme")]
    [InlineData("Acme Software Ltd", "Acme Software")]
    [InlineData("Acme GmbH", "Acme")]
    [InlineData("Acme Corporation", "Acme")]
    public void Publisher_drops_company_suffixes(string publisher, string expected) =>
        Assert.Equal(expected, LeftoverNames.Publisher(LeftoverMachine.Win32("App", publisher)));

    [Fact]
    public void Publishers_include_the_name_as_written_and_without_its_suffix()
    {
        Assert.Equal(["Acme Co", "Acme"], LeftoverNames.Publishers(LeftoverMachine.Win32("App", "Acme Co.")));
        Assert.Equal(["Acme"], LeftoverNames.Publishers(LeftoverMachine.Win32("App", "Acme")));
        Assert.DoesNotContain("Microsoft", LeftoverNames.Publishers(LeftoverMachine.Win32("App", "Microsoft Corporation")));
    }

    [Theory]
    [InlineData("Microsoft Corporation")]
    [InlineData("")]
    [InlineData(null)]
    public void Generic_or_missing_publishers_are_ignored(string? publisher) =>
        Assert.Null(LeftoverNames.Publisher(LeftoverMachine.Win32("App", publisher)));
}

public class LeftoverGuardTests
{
    private static readonly LeftoverGuard Guard = LeftoverMachine.Guard;

    [Theory]
    [InlineData(@"C:\Users\Test\AppData\Roaming\Acme")]
    [InlineData(@"C:\Users\Test\AppData\Local\Acme\App")]
    [InlineData(@"C:\Users\Test\AppData\LocalLow\Acme")]
    [InlineData(@"C:\Users\Test\AppData\Local\Programs\Acme")]
    [InlineData(@"C:\Program Files\Acme")]
    [InlineData(@"C:\Program Files (x86)\Acme\App")]
    [InlineData(@"C:\ProgramData\Acme")]
    [InlineData(@"C:\Users\Test\AppData\Local\Packages\Acme.App_abc123")]
    [InlineData(LeftoverMachine.StartMenu + @"\Acme")]
    [InlineData(LeftoverMachine.CommonStartMenu + @"\Acme")]
    public void Folders_inside_the_allowed_roots_are_allowed(string path) => Assert.Null(Guard.CheckFolder(path));

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\Temp\Acme")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Program Files\WindowsApps")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\Test")]
    [InlineData(@"C:\Users\Test\AppData")]
    [InlineData(@"C:\Users\Test\AppData\Roaming")]
    [InlineData(@"C:\Users\Test\AppData\Local")]
    [InlineData(@"C:\Users\Test\AppData\Local\Programs")]
    [InlineData(@"C:\Users\Test\AppData\Local\Packages")]
    [InlineData(@"C:\Users\Test\AppData\Local\Temp")]
    [InlineData(@"C:\Users\Test\Documents\Acme")]
    [InlineData(@"D:\Games\Acme")]
    [InlineData(@"C:\Users\Test\AppData\Roaming\Microsoft\Teams")]
    [InlineData(@"C:\ProgramData\Microsoft\Acme")]
    [InlineData(@"C:\Users\Test\AppData\Local\Packages\Acme.App_abc123\LocalState")]
    [InlineData(@"\\server\share\Acme")]
    [InlineData(@"Acme")]
    [InlineData(@"C:\Users\Test\AppData\Roaming\Acme\..\..")]
    [InlineData(@"C:\Users\Test\AppData\Roaming\*")]
    [InlineData("")]
    public void Folders_outside_the_allowed_roots_or_system_folders_are_refused(string path) =>
        Assert.NotNull(Guard.CheckFolder(path));

    [Theory]
    [InlineData(@"C:\tools\acme.exe", true)]
    [InlineData(@"C:\Users\Test\bin\acme.exe", true)]
    [InlineData(@"C:\acme.exe", false)]
    [InlineData(@"C:\Windows\acme.exe", false)]
    [InlineData(@"C:\Windows\System32\acme.exe", false)]
    [InlineData(@"C:\ProgramData\acme.exe", false)]
    [InlineData(@"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\winget.exe", false)]
    public void Files_from_PATH(string path, bool allowed) => Assert.Equal(allowed, Guard.CheckFile(path) is null);

    [Theory]
    [InlineData(LeftoverMachine.StartMenu + @"\Acme.lnk", true)]
    [InlineData(LeftoverMachine.StartMenu + @"\Acme\Acme.lnk", true)]
    [InlineData(LeftoverMachine.CommonStartMenu + @"\Acme.lnk", true)]
    [InlineData(LeftoverMachine.Desktop + @"\Acme.lnk", true)]
    [InlineData(@"C:\Users\Public\Desktop\Acme.lnk", true)]
    [InlineData(LeftoverMachine.StartMenu + @"\Acme.exe", false)]
    [InlineData(@"C:\Users\Test\Documents\Acme.lnk", false)]
    [InlineData(LeftoverMachine.StartMenu, false)]
    public void Shortcuts(string path, bool allowed) => Assert.Equal(allowed, Guard.CheckShortcut(path) is null);

    [Theory]
    [InlineData(RegistryHive.CurrentUser, @"SOFTWARE\Acme", true)]
    [InlineData(RegistryHive.CurrentUser, @"SOFTWARE\Acme\App", true)]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Acme\App", true)]
    [InlineData(RegistryHive.CurrentUser, @"Software\Acme", true)]
    [InlineData(RegistryHive.CurrentUser, @"SOFTWARE", false)]
    [InlineData(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Acme", false)]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Classes\Acme", false)]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Acme", false)]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Acme", false)]
    [InlineData(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Acme", false)]
    [InlineData(RegistryHive.ClassesRoot, @"SOFTWARE\Acme", false)]
    [InlineData(RegistryHive.Users, @"SOFTWARE\Acme", false)]
    public void Software_keys(RegistryHive hive, string path, bool allowed) =>
        Assert.Equal(allowed, Guard.CheckSoftwareKey(new RegistryLocation(hive, RegistryView.Default, path)) is null);

    [Theory]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Acme", true)]
    [InlineData(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{GUID}", true)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\", false)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", false)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Acme\Sub", false)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Acme", false)]
    public void Uninstall_entries(string path, bool allowed) =>
        Assert.Equal(allowed, Guard.CheckUninstallEntry(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry64, path)) is null);
}

public class LeftoverFinderTests
{
    private static LeftoverFinder Finder(IFileSystem fs, FakeRegistry? registry = null, FakeShortcuts? shortcuts = null) =>
        new(fs, registry ?? new FakeRegistry(), shortcuts ?? new FakeShortcuts(), LeftoverMachine.Environment, LeftoverMachine.Guard);

    private static IReadOnlyList<Leftover> FindAfterUninstall(LeftoverFinder finder, InstalledItem item, params InstalledItem[] installed) =>
        finder.Find([new LeftoverTarget(item, LeftoverSearch.AfterUninstall)], installed, CancellationToken.None);

    private static Leftover At(IReadOnlyList<Leftover> found, string path) =>
        Assert.Single(found, l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Finds_the_install_folder_app_data_shortcuts_and_registry_keys()
    {
        var fs = LeftoverMachine.Files(
            @"C:\Program Files\Acme Studio\left.dll",
            LeftoverMachine.Roaming + @"\Acme\Acme Studio\settings.json",
            LeftoverMachine.Local + @"\Acme Studio\cache.bin",
            LeftoverMachine.StartMenu + @"\Acme Studio.lnk",
            LeftoverMachine.Roaming + @"\Unrelated\file.txt");
        var shortcuts = new FakeShortcuts().Add(LeftoverMachine.StartMenu + @"\Acme Studio.lnk", @"C:\Program Files\Acme Studio\studio.exe");
        var registry = new FakeRegistry()
            .AddKey(RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Acme\Acme Studio", new { Theme = "dark" })
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Acme Studio", new { Path = "x" })
            .AddKey(RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Unrelated", new { A = 1 });
        InstalledItem item = LeftoverMachine.Win32("Acme Studio 2.1", "Acme, Inc.", @"C:\Program Files\Acme Studio");

        IReadOnlyList<Leftover> found = FindAfterUninstall(Finder(fs, registry, shortcuts), item);

        Assert.Equal(LeftoverConfidence.High, At(found, @"C:\Program Files\Acme Studio").Confidence);
        Assert.Equal(LeftoverConfidence.High, At(found, LeftoverMachine.Roaming + @"\Acme\Acme Studio").Confidence);
        Assert.Equal(LeftoverConfidence.Medium, At(found, LeftoverMachine.Local + @"\Acme Studio").Confidence);
        Assert.Equal(LeftoverConfidence.High, At(found, LeftoverMachine.StartMenu + @"\Acme Studio.lnk").Confidence);
        Assert.Equal(LeftoverConfidence.High, At(found, @"HKCU\SOFTWARE\Acme\Acme Studio").Confidence);
        Assert.Equal(LeftoverConfidence.Medium, At(found, @"HKLM\SOFTWARE\Acme Studio").Confidence);
        Assert.DoesNotContain(found, l => l.Path.Contains("Unrelated"));
        Assert.All(found, l => Assert.Null(l.KeepReason));
        Assert.Equal(100, At(found, @"C:\Program Files\Acme Studio").SizeBytes);
    }

    [Fact]
    public void Matches_a_publisher_folder_that_keeps_its_company_suffix()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Roaming + @"\Acme Co\Studio\a.txt");
        Leftover folder = Assert.Single(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio", "Acme Co")));

        Assert.Equal(LeftoverConfidence.High, folder.Confidence);
    }

    [Fact]
    public void Never_offers_the_publisher_folder_itself()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Roaming + @"\Acme\Acme Studio\a.txt", LeftoverMachine.Roaming + @"\Acme\Other Product\b.txt");
        IReadOnlyList<Leftover> found = FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Acme Studio", "Acme"));

        Assert.Single(found);
        Assert.EndsWith(@"Acme\Acme Studio", found[0].Path);
    }

    [Fact]
    public void Starts_ticked_only_when_high_confidence_and_removable()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Roaming + @"\Acme\Studio\a.txt", LeftoverMachine.Local + @"\Studio\b.txt");
        IReadOnlyList<Leftover> found = FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio", "Acme"));

        Assert.True(At(found, LeftoverMachine.Roaming + @"\Acme\Studio").StartsTicked);
        Assert.False(At(found, LeftoverMachine.Local + @"\Studio").StartsTicked);
    }

    [Fact]
    public void A_folder_another_app_is_installed_in_is_shared()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Studio\Plugins\Helper\h.exe");
        InstalledItem helper = LeftoverMachine.Win32("Studio Helper Tool", location: LeftoverMachine.Local + @"\Studio\Plugins\Helper");

        Leftover folder = At(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio"), helper), LeftoverMachine.Local + @"\Studio");

        Assert.False(folder.CanRemove);
        Assert.Contains("Studio Helper Tool", folder.KeepReason);
    }

    [Fact]
    public void A_folder_inside_another_apps_folder_is_shared()
    {
        var fs = LeftoverMachine.Files(@"C:\Program Files\Launcher\games\Studio\g.dat");
        InstalledItem launcher = LeftoverMachine.Win32("Launcher Thing", location: @"C:\Program Files\Launcher");
        InstalledItem game = LeftoverMachine.Win32("Studio", location: @"C:\Program Files\Launcher\games\Studio");

        Leftover folder = At(FindAfterUninstall(Finder(fs), game, launcher), @"C:\Program Files\Launcher\games\Studio");

        Assert.Contains("inside Launcher Thing", folder.KeepReason);
    }

    [Fact]
    public void A_folder_named_like_another_installed_app_is_shared()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Studio\a.txt");
        InstalledItem old = LeftoverMachine.Win32("Studio 1.0", id: "old");
        InstalledItem current = LeftoverMachine.Win32("Studio 2.0", id: "new");

        Leftover folder = At(FindAfterUninstall(Finder(fs), old, current), LeftoverMachine.Local + @"\Studio");

        Assert.Contains("same name", folder.KeepReason);
    }

    [Fact]
    public void A_folder_holding_another_apps_folder_is_shared()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Studio\Other Tool\x.txt");
        InstalledItem other = LeftoverMachine.Win32("Other Tool");

        Leftover folder = At(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio"), other), LeftoverMachine.Local + @"\Studio");

        Assert.Contains("holds a folder for Other Tool", folder.KeepReason);
    }

    [Fact]
    public void A_folder_a_live_shortcut_still_points_into_is_shared()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Studio\viewer.exe", LeftoverMachine.Desktop + @"\Viewer.lnk");
        var shortcuts = new FakeShortcuts().Add(LeftoverMachine.Desktop + @"\Viewer.lnk", LeftoverMachine.Local + @"\Studio\viewer.exe");

        Leftover folder = At(FindAfterUninstall(Finder(fs, shortcuts: shortcuts), LeftoverMachine.Win32("Studio")), LeftoverMachine.Local + @"\Studio");

        Assert.Contains("Viewer", folder.KeepReason);
    }

    [Fact]
    public void A_folder_that_is_a_link_is_kept()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [LeftoverMachine.Local + @"\Studio"] = new MockDirectoryData { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint },
        });

        // Links are skipped when listing folders, so the only way to meet one is as the install folder.
        Leftover folder = At(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio", location: LeftoverMachine.Local + @"\Studio")), LeftoverMachine.Local + @"\Studio");

        Assert.Contains("link", folder.KeepReason);
    }

    [Fact]
    public void An_install_folder_outside_the_allowed_roots_is_shown_but_kept()
    {
        var fs = LeftoverMachine.Files(@"D:\Games\Studio\g.dat");
        Leftover folder = At(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio", location: @"D:\Games\Studio")), @"D:\Games\Studio");

        Assert.False(folder.CanRemove);
    }

    [Fact]
    public void An_install_folder_pointing_at_a_system_folder_is_ignored()
    {
        var fs = LeftoverMachine.Files(@"C:\Program Files\x.txt");
        IReadOnlyList<Leftover> found = FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Studio", location: @"C:\Program Files"));

        Assert.Empty(found);
    }

    [Fact]
    public void Generic_app_names_find_nothing()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Updater\a.txt", LeftoverMachine.Roaming + @"\Microsoft\x.txt");
        Assert.Empty(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Updater")));
        Assert.Empty(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Microsoft")));
    }

    [Fact]
    public void Folders_inside_Microsoft_folders_are_never_offered()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Roaming + @"\Microsoft\Teams\a.txt");
        Assert.Empty(FindAfterUninstall(Finder(fs), LeftoverMachine.Win32("Teams", "Microsoft")));
    }

    [Fact]
    public void Broken_shortcuts_with_the_apps_name_are_medium_and_working_ones_are_left_alone()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Desktop + @"\Studio.lnk", LeftoverMachine.CommonStartMenu + @"\Studio.lnk", @"C:\Elsewhere\studio.exe");
        var shortcuts = new FakeShortcuts()
            .Add(LeftoverMachine.Desktop + @"\Studio.lnk", @"C:\Gone\studio.exe")
            .Add(LeftoverMachine.CommonStartMenu + @"\Studio.lnk", @"C:\Elsewhere\studio.exe");

        IReadOnlyList<Leftover> found = FindAfterUninstall(Finder(fs, shortcuts: shortcuts), LeftoverMachine.Win32("Studio"));

        Assert.Equal(LeftoverConfidence.Medium, At(found, LeftoverMachine.Desktop + @"\Studio.lnk").Confidence);
        Assert.DoesNotContain(found, l => l.Path.StartsWith(LeftoverMachine.CommonStartMenu, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_shortcut_that_opens_another_app_is_kept()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.StartMenu + @"\Studio.lnk");
        var shortcuts = new FakeShortcuts().Add(LeftoverMachine.StartMenu + @"\Studio.lnk", @"C:\Program Files\Studio\other.exe");
        InstalledItem removed = LeftoverMachine.Win32("Studio", location: @"C:\Program Files\Studio");
        InstalledItem other = LeftoverMachine.Win32("Other Thing", location: @"C:\Program Files\Studio");

        Leftover shortcut = At(FindAfterUninstall(Finder(fs, shortcuts: shortcuts), removed, other), LeftoverMachine.StartMenu + @"\Studio.lnk");

        Assert.Contains("opens Other Thing", shortcut.KeepReason);
    }

    [Fact]
    public void A_registry_key_named_after_another_apps_publisher_is_shared()
    {
        var registry = new FakeRegistry().AddKey(RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Studio", new { A = 1 });
        InstalledItem other = LeftoverMachine.Win32("Studio Pro Editor", publisher: "Studio");

        Leftover key = At(FindAfterUninstall(Finder(new MockFileSystem(), registry), LeftoverMachine.Win32("Studio"), other), @"HKCU\SOFTWARE\Studio");

        Assert.Contains("Studio Pro Editor", key.KeepReason);
    }

    [Fact]
    public void Generic_registry_keys_are_never_offered()
    {
        var registry = new FakeRegistry()
            .AddKey(RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Microsoft\Studio", new { A = 1 })
            .AddKey(RegistryHive.CurrentUser, RegistryView.Default, @"SOFTWARE\Classes\Studio", new { A = 1 });

        Assert.Empty(FindAfterUninstall(Finder(new MockFileSystem(), registry), LeftoverMachine.Win32("Studio", "Microsoft")));
    }

    [Fact]
    public void Finds_a_store_apps_data_folder()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Packages\Acme.Notes_abc\LocalState\db");
        var item = new InstalledItem
        {
            Id = "store:Acme.Notes",
            Name = "Notes",
            Source = InstallSource.Store,
            Store = new StoreRegistration { PackageFullName = "Acme.Notes_1.0_x64__abc", PackageFamilyName = "Acme.Notes_abc" },
        };

        Leftover data = Assert.Single(FindAfterUninstall(Finder(fs), item));

        Assert.Equal(LeftoverConfidence.High, data.Confidence);
        Assert.True(data.CanRemove);
    }

    [Fact]
    public void An_orphaned_entry_includes_its_uninstall_key()
    {
        InstalledItem item = LeftoverMachine.Win32("Old Game", location: @"C:\Program Files\Old Game");
        var registry = new FakeRegistry().AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, item.Win32!.KeyPath, new { DisplayName = "Old Game" });
        LeftoverFinder finder = Finder(new MockFileSystem(), registry);

        IReadOnlyList<Leftover> orphan = finder.Find([new LeftoverTarget(item, LeftoverSearch.OrphanedEntry)], [item], CancellationToken.None);
        IReadOnlyList<Leftover> after = finder.Find([new LeftoverTarget(item, LeftoverSearch.AfterUninstall)], [], CancellationToken.None);

        Leftover entry = Assert.Single(orphan);
        Assert.Equal(LeftoverKind.UninstallEntry, entry.Kind);
        Assert.True(entry.StartsTicked);
        Assert.Empty(after);
    }

    [Fact]
    public void A_PATH_program_is_just_its_file()
    {
        var fs = LeftoverMachine.Files(@"C:\tools\acme.exe", @"C:\tools\other.exe");
        var item = new InstalledItem { Id = "path:acme", Name = "acme", Source = InstallSource.Path, ExecutablePath = @"C:\tools\acme.exe" };

        Leftover file = Assert.Single(Finder(fs).Find([new LeftoverTarget(item, LeftoverSearch.PathProgram)], [item], CancellationToken.None));

        Assert.Equal(LeftoverKind.File, file.Kind);
        Assert.True(file.StartsTicked);
    }

    [Fact]
    public void A_PATH_program_inside_another_apps_folder_is_kept()
    {
        var fs = LeftoverMachine.Files(@"C:\Program Files\Big App\bin\big.exe");
        var item = new InstalledItem { Id = "path:big", Name = "big", Source = InstallSource.Path, ExecutablePath = @"C:\Program Files\Big App\bin\big.exe" };
        InstalledItem app = LeftoverMachine.Win32("Big App", location: @"C:\Program Files\Big App");

        Leftover file = Assert.Single(Finder(fs).Find([new LeftoverTarget(item, LeftoverSearch.PathProgram)], [item, app], CancellationToken.None));

        Assert.Contains("part of Big App", file.KeepReason);
    }

    [Fact]
    public void A_PATH_program_in_Windows_is_kept()
    {
        var fs = LeftoverMachine.Files(@"C:\Windows\System32\where.exe");
        var item = new InstalledItem { Id = "path:where", Name = "where", Source = InstallSource.Path, ExecutablePath = @"C:\Windows\System32\where.exe" };

        Leftover file = Assert.Single(Finder(fs).Find([new LeftoverTarget(item, LeftoverSearch.PathProgram)], [item], CancellationToken.None));

        Assert.False(file.CanRemove);
    }

    [Fact]
    public void The_same_path_found_for_two_apps_is_listed_once()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Studio\a.txt");
        IReadOnlyList<Leftover> found = Finder(fs).Find(
            [new LeftoverTarget(LeftoverMachine.Win32("Studio", id: "a"), LeftoverSearch.AfterUninstall), new LeftoverTarget(LeftoverMachine.Win32("Studio 2", id: "b"), LeftoverSearch.AfterUninstall)],
            [],
            CancellationToken.None);

        Assert.Single(found);
    }

    [Fact]
    public void Things_inside_a_folder_already_being_removed_are_not_listed_twice()
    {
        var fs = LeftoverMachine.Files(@"C:\Program Files\Studio\a.txt", LeftoverMachine.StartMenu + @"\Studio\Studio.lnk");
        var shortcuts = new FakeShortcuts().Add(LeftoverMachine.StartMenu + @"\Studio\Studio.lnk", @"C:\Program Files\Studio\studio.exe");

        IReadOnlyList<Leftover> found = FindAfterUninstall(Finder(fs, shortcuts: shortcuts), LeftoverMachine.Win32("Studio", location: @"C:\Program Files\Studio"));

        // The Start menu folder (medium) is listed, and so is the high-confidence shortcut inside it,
        // because the folder starts unticked.
        Assert.Contains(found, l => l.Path.EndsWith(@"Programs\Studio", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(found, l => l.Path.EndsWith(@"Programs\Studio\Studio.lnk", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Recheck_refuses_what_became_shared_since_the_review()
    {
        var fs = LeftoverMachine.Files(LeftoverMachine.Local + @"\Studio\a.txt");
        LeftoverFinder finder = Finder(fs);
        Leftover folder = Assert.Single(FindAfterUninstall(finder, LeftoverMachine.Win32("Studio")));

        Assert.Null(finder.Recheck(folder, [], [folder]));
        Assert.NotNull(finder.Recheck(folder, [LeftoverMachine.Win32("Studio", id: "reinstalled")], [folder]));
    }
}

public class LeftoverRemoverTests
{
    private const string Folder = LeftoverMachine.Local + @"\Studio";

    private static Leftover FolderLeftover(string path = Folder, string? keep = null) => new()
    {
        ItemId = "a",
        ItemName = "Studio",
        Kind = LeftoverKind.Folder,
        Path = path,
        Reason = "test",
        Confidence = LeftoverConfidence.High,
        KeepReason = keep,
    };

    private static Leftover KeyLeftover(string path) => new()
    {
        ItemId = "a",
        ItemName = "Studio",
        Kind = LeftoverKind.RegistryKey,
        Path = "HKCU\\" + path,
        Reason = "test",
        Confidence = LeftoverConfidence.High,
        Registry = new RegistryLocation(RegistryHive.CurrentUser, RegistryView.Default, path),
    };

    private static (LeftoverRemover Remover, MockFileSystem Fs, FakeRegistryEditor Registry) Create(MockFileSystem fs, FakeRegistryEditor? registry = null)
    {
        registry ??= new FakeRegistryEditor();
        var log = new ActionLog(fs, @"C:\Logs");
        var remover = new LeftoverRemover(fs, registry, LeftoverMachine.Guard, log, @"C:\Backups", () => new DateTimeOffset(2026, 12, 5, 9, 30, 0, TimeSpan.Zero));
        return (remover, fs, registry);
    }

    private static RemovalResult RemoveOne(LeftoverRemover remover, Leftover leftover, Func<Leftover, string?>? recheck = null) =>
        Assert.Single(remover.RemoveAsync([leftover], recheck, null).GetAwaiter().GetResult());

    [Fact]
    public void Deletes_a_folder_and_everything_in_it()
    {
        var (remover, fs, _) = Create(LeftoverMachine.Files(Folder + @"\a.txt", Folder + @"\sub\b.txt", Folder + @"\sub\deeper\c.txt", Folder + @"\empty\"));

        RemovalResult result = RemoveOne(remover, FolderLeftover());

        Assert.Equal(RemovalState.Deleted, result.State);
        Assert.Equal(300, result.FreedBytes);
        Assert.False(fs.Directory.Exists(Folder));
        Assert.True(fs.Directory.Exists(LeftoverMachine.Local));
    }

    [Fact]
    public void Never_follows_or_deletes_a_link_inside_the_folder()
    {
        var fs = LeftoverMachine.Files(Folder + @"\a.txt", @"C:\Important\keep.txt");
        fs.AddDirectory(Folder + @"\link");
        fs.DirectoryInfo.New(Folder + @"\link").Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint;
        fs.AddFile(Folder + @"\link\through-link.txt", new MockFileData("pretend this is C:\\Important"));
        var (remover, _, _) = Create(fs);

        RemovalResult result = RemoveOne(remover, FolderLeftover());

        Assert.Equal(RemovalState.PartlyDeleted, result.State);
        Assert.Contains("1 link(s) left in place", result.Message);
        Assert.False(fs.File.Exists(Folder + @"\a.txt"));
        Assert.True(fs.File.Exists(Folder + @"\link\through-link.txt"));
        Assert.True(fs.File.Exists(@"C:\Important\keep.txt"));
    }

    [Fact]
    public void Keeps_a_folder_that_is_itself_a_link()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Folder] = new MockDirectoryData { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint },
            [Folder + @"\a.txt"] = new MockFileData("x"),
        });
        var (remover, _, _) = Create(fs);

        RemovalResult result = RemoveOne(remover, FolderLeftover());

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.True(fs.File.Exists(Folder + @"\a.txt"));
    }

    [Theory]
    [InlineData(@"C:\Users\Test\AppData\Local")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Windows\Temp")]
    [InlineData(@"C:\")]
    [InlineData(@"D:\Games\Studio")]
    public void Refuses_paths_the_guard_rejects_even_if_asked(string path)
    {
        var fs = LeftoverMachine.Files(path.TrimEnd('\\') + @"\a.txt");
        var (remover, _, _) = Create(fs);

        RemovalResult result = RemoveOne(remover, FolderLeftover(path));

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.True(fs.File.Exists(path.TrimEnd('\\') + @"\a.txt"));
    }

    [Fact]
    public void Keeps_anything_marked_to_keep()
    {
        var fs = LeftoverMachine.Files(Folder + @"\a.txt");
        var (remover, _, _) = Create(fs);

        Assert.Equal(RemovalState.Kept, RemoveOne(remover, FolderLeftover(keep: "Shared.")).State);
        Assert.True(fs.File.Exists(Folder + @"\a.txt"));
    }

    [Fact]
    public void Keeps_what_the_recheck_says_to_keep()
    {
        var fs = LeftoverMachine.Files(Folder + @"\a.txt");
        var (remover, _, _) = Create(fs);

        RemovalResult result = RemoveOne(remover, FolderLeftover(), _ => "Shared: Studio was installed again.");

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.Contains("installed again", result.Message);
        Assert.True(fs.File.Exists(Folder + @"\a.txt"));
    }

    [Fact]
    public void Deletes_read_only_files()
    {
        var fs = LeftoverMachine.Files(Folder + @"\a.txt");
        fs.File.SetAttributes(Folder + @"\a.txt", FileAttributes.ReadOnly);
        var (remover, _, _) = Create(fs);

        Assert.Equal(RemovalState.Deleted, RemoveOne(remover, FolderLeftover()).State);
        Assert.False(fs.Directory.Exists(Folder));
    }

    [Fact]
    public void Reports_something_already_gone()
    {
        var (remover, _, _) = Create(new MockFileSystem());
        Assert.Equal(RemovalState.AlreadyGone, RemoveOne(remover, FolderLeftover()).State);
    }

    [Fact]
    public void Deletes_a_shortcut()
    {
        string lnk = LeftoverMachine.StartMenu + @"\Studio.lnk";
        var fs = LeftoverMachine.Files(lnk);
        var (remover, _, _) = Create(fs);

        RemovalResult result = RemoveOne(remover, FolderLeftover() with { Kind = LeftoverKind.Shortcut, Path = lnk });

        Assert.Equal(RemovalState.Deleted, result.State);
        Assert.False(fs.File.Exists(lnk));
        Assert.True(fs.Directory.Exists(LeftoverMachine.StartMenu));
    }

    [Fact]
    public void Backs_up_a_registry_key_before_deleting_it()
    {
        var registry = new FakeRegistryEditor(@"SOFTWARE\Acme\Studio");
        var (remover, fs, _) = Create(new MockFileSystem(), registry);

        RemovalResult result = RemoveOne(remover, KeyLeftover(@"SOFTWARE\Acme\Studio"));

        Assert.Equal(RemovalState.Deleted, result.State);
        Assert.Equal(["export", "delete"], registry.Calls);
        Assert.True(fs.Directory.Exists(@"C:\Backups"));
        string backup = Assert.Single(registry.ExportedFiles);
        Assert.StartsWith(@"C:\Backups\20261205-093000 HKCU_SOFTWARE_Acme_Studio", backup);
        Assert.Contains(backup, result.Message);
    }

    [Fact]
    public void Keeps_a_registry_key_whose_backup_failed()
    {
        var registry = new FakeRegistryEditor(@"SOFTWARE\Acme\Studio") { FailExport = true };
        var (remover, _, _) = Create(new MockFileSystem(), registry);

        RemovalResult result = RemoveOne(remover, KeyLeftover(@"SOFTWARE\Acme\Studio"));

        Assert.Equal(RemovalState.Kept, result.State);
        Assert.Equal(["export"], registry.Calls);
        Assert.True(registry.KeyExists(KeyLeftover(@"SOFTWARE\Acme\Studio").Registry!));
    }

    [Fact]
    public void Refuses_registry_keys_the_guard_rejects()
    {
        var registry = new FakeRegistryEditor(@"SOFTWARE\Microsoft\Studio");
        var (remover, _, _) = Create(new MockFileSystem(), registry);

        Assert.Equal(RemovalState.Kept, RemoveOne(remover, KeyLeftover(@"SOFTWARE\Microsoft\Studio")).State);
        Assert.Empty(registry.Calls);
    }

    [Fact]
    public async Task One_failure_does_not_stop_the_rest_and_everything_is_logged()
    {
        var registry = new FakeRegistryEditor(@"SOFTWARE\Acme\Studio") { FailDelete = true };
        var fs = LeftoverMachine.Files(Folder + @"\a.txt");
        var (remover, _, _) = Create(fs, registry);

        IReadOnlyList<RemovalResult> results = await remover.RemoveAsync([KeyLeftover(@"SOFTWARE\Acme\Studio"), FolderLeftover()], null, null);

        Assert.Equal(RemovalState.Deleted, results.Single(r => r.Leftover.Kind == LeftoverKind.Folder).State);
        Assert.Equal(RemovalState.Failed, results.Single(r => r.Leftover.Kind == LeftoverKind.RegistryKey).State);
        string log = fs.File.ReadAllText(fs.Directory.GetFiles(@"C:\Logs").Single());
        Assert.Contains("Deleted: Folder", log);
        Assert.Contains("Failed: RegistryKey", log);
        Assert.Contains("permanently", log);
    }

    [Fact]
    public async Task Reports_progress_for_each_item()
    {
        var fs = LeftoverMachine.Files(Folder + @"\a.txt");
        var (remover, _, _) = Create(fs);
        var updates = new List<RemovalUpdate>();

        await remover.RemoveAsync([FolderLeftover()], null, new SyncProgress<RemovalUpdate>(updates.Add));

        Assert.Equal([null, RemovalState.Deleted], updates.Select(u => u.State));
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal sealed class FakeRegistryEditor(params string[] existing) : IRegistryEditor
{
    private readonly HashSet<string> _keys = new(existing, StringComparer.OrdinalIgnoreCase);

    public List<string> Calls { get; } = [];

    public bool FailExport { get; init; }

    public bool FailDelete { get; init; }

    public bool KeyExists(RegistryLocation location) => _keys.Contains(location.KeyPath);

    public void Export(RegistryLocation location, string file)
    {
        Calls.Add("export");
        if (FailExport)
        {
            throw new IOException("export failed");
        }

        ExportedFiles.Add(file);
    }

    public List<string> ExportedFiles { get; } = [];

    public void DeleteTree(RegistryLocation location)
    {
        Calls.Add("delete");
        if (FailDelete)
        {
            throw new UnauthorizedAccessException("access denied");
        }

        _keys.Remove(location.KeyPath);
    }
}
