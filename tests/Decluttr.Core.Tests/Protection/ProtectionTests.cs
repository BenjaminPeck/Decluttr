using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Protection;

public class BuiltInProtectionsTests
{
    private static InstalledItem Win32(string name, bool noRemove = false) => new()
    {
        Id = "win32:" + name,
        Name = name,
        Source = InstallSource.Win32,
        Win32 = new Win32Registration
        {
            Hive = RegistryHive.LocalMachine,
            View = RegistryView.Registry64,
            KeyPath = "x",
            KeyName = name,
            NoRemove = noRemove,
        },
    };

    private static InstalledItem Store(string family) => new()
    {
        Id = "store:" + family,
        Name = family,
        Source = InstallSource.Store,
        Store = new StoreRegistration { PackageFullName = family, PackageFamilyName = family },
    };

    private static InstalledItem Package(InstallSource source, string id) => new()
    {
        Id = $"{source}:{id}",
        Name = id,
        Source = source,
        Package = new PackageRef { Manager = source, PackageId = id },
    };

    [Theory]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.40.33810", BuiltInProtections.Runtime)]
    [InlineData("Microsoft Visual C++ 2010  x86 Redistributable - 10.0.40219", BuiltInProtections.Runtime)]
    [InlineData("Microsoft .NET Runtime - 8.0.11 (x64)", BuiltInProtections.Runtime)]
    [InlineData("Microsoft .NET Host - 8.0.11 (x64)", BuiltInProtections.Runtime)]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.11 (x64)", BuiltInProtections.Runtime)]
    [InlineData("Microsoft ASP.NET Core 8.0.11 - Shared Framework (x64)", BuiltInProtections.Runtime)]
    [InlineData("Microsoft Edge WebView2 Runtime", BuiltInProtections.Runtime)]
    [InlineData("Microsoft Edge Update", BuiltInProtections.EdgeUpdate)]
    [InlineData("Microsoft Update Health Tools", BuiltInProtections.WindowsPart)]
    [InlineData("NVIDIA Graphics Driver 621.47", BuiltInProtections.Driver)]
    [InlineData("NVIDIA HD Audio Driver 1.4.6.6", BuiltInProtections.Driver)]
    [InlineData("TP-Link Archer T4E Driver", BuiltInProtections.Driver)]
    [InlineData("AMD Chipset Software", BuiltInProtections.Driver)]
    [InlineData("Decluttr", BuiltInProtections.Self)]
    [InlineData("Decluttr 1.0.0", BuiltInProtections.Self)]
    public void ProtectsSystemPiecesByName(string name, string reason)
    {
        ItemProtection? protection = BuiltInProtections.Check(Win32(name));

        Assert.NotNull(protection);
        Assert.Equal(ProtectionKind.BuiltIn, protection.Kind);
        Assert.Equal(reason, protection.Reason);
    }

    [Theory]
    [InlineData("Google Chrome")]
    [InlineData("Microsoft Edge Dev Tools Helper")]
    [InlineData("Microsoft Edge")]
    [InlineData("Microsoft .NET SDK 8.0.428 (x64)")]
    [InlineData("Microsoft 365 Apps for enterprise - en-us")]
    [InlineData("NVIDIA PhysX System Software 9.26.0904")]
    [InlineData("Screwdriver Studio")]
    [InlineData("Decluttrify")]
    [InlineData("Steam")]
    public void LeavesOrdinaryAppsAlone(string name) => Assert.Null(BuiltInProtections.Check(Win32(name)));

    [Fact]
    public void WindowsNoRemoveFlagDoesNotBlockRemoval() =>
        Assert.Null(BuiltInProtections.Check(Win32("Microsoft 365 Apps for enterprise - en-us", noRemove: true)));

    [Theory]
    [InlineData("Microsoft.WindowsStore_8wekyb3d8bbwe")]
    [InlineData("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe")]
    [InlineData("Microsoft.SecHealthUI_8wekyb3d8bbwe")]
    [InlineData("Microsoft.WindowsAppRuntime.1.5_8wekyb3d8bbwe")]
    [InlineData("MicrosoftCorporationII.WinAppRuntime.Main.1.5_8wekyb3d8bbwe")]
    [InlineData("Microsoft.VCLibs.140.00.UWPDesktop_8wekyb3d8bbwe")]
    public void ProtectsCoreStorePackages(string family) => Assert.NotNull(BuiltInProtections.Check(Store(family)));

    [Theory]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe")]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0")]
    [InlineData("Microsoft.WindowsStoreFake_8wekyb3d8bbwe")]
    public void LeavesOtherStoreAppsAlone(string family) => Assert.Null(BuiltInProtections.Check(Store(family)));

    [Theory]
    [InlineData(InstallSource.Pip, "pip", true)]
    [InlineData(InstallSource.Pip, "PIP", true)]
    [InlineData(InstallSource.Npm, "npm", true)]
    [InlineData(InstallSource.Npm, "corepack", true)]
    [InlineData(InstallSource.Scoop, "scoop", true)]
    [InlineData(InstallSource.Chocolatey, "chocolatey", true)]
    [InlineData(InstallSource.Pip, "pipx", false)]
    [InlineData(InstallSource.Npm, "typescript", false)]
    [InlineData(InstallSource.Pip, "npm", false)]
    public void ProtectsThePackageManagersThemselves(InstallSource source, string id, bool expected) =>
        Assert.Equal(expected, BuiltInProtections.Check(Package(source, id)) is not null);

    [Fact]
    public void DriverWordsOnlyCountForWin32Apps()
    {
        var pip = Package(InstallSource.Pip, "selenium-driver");
        Assert.Null(BuiltInProtections.Check(pip with { Name = "selenium driver" }));
    }
}

public class ProtectedListTests
{
    private const string File = @"C:\Data\protected.json";

    private static InstalledItem App(string id, string name, InstallSource source = InstallSource.Win32) =>
        new() { Id = id, Name = name, Source = source };

    [Fact]
    public void AddsSavesAndReloads()
    {
        var fs = new MockFileSystem();
        var list = new ProtectedList(fs, File);
        int changes = 0;
        list.Changed += (_, _) => changes++;

        list.Add(App("win32:steam", "Steam"));
        list.Add(App("win32:steam", "Steam")); // Twice is a no-op.

        Assert.Equal(1, changes);
        var reloaded = new ProtectedList(fs, File);
        ProtectedEntry entry = Assert.Single(reloaded.Entries);
        Assert.Equal(("win32:steam", "Steam", InstallSource.Win32), (entry.ItemId, entry.Name, entry.Source));
    }

    [Fact]
    public void StillMatches_WhenTheIdChangesButSourceAndNameDont()
    {
        var list = new ProtectedList(new MockFileSystem(), File);
        list.Add(App("win32:HKLM:64:{OLD-GUID}", "7-Zip 24.08 (x64)"));

        Assert.NotNull(list.Find(App("win32:HKLM:64:{NEW-GUID}", "7-Zip 24.08 (x64)")));
        Assert.Null(list.Find(App("store:7zip", "7-Zip 24.08 (x64)", InstallSource.Store)));
        Assert.Null(list.Find(App("win32:other", "7-Zip Helper")));
    }

    [Fact]
    public void RemovesByItem_EvenWhenMatchedByName()
    {
        var fs = new MockFileSystem();
        var list = new ProtectedList(fs, File);
        list.Add(App("win32:old", "Steam"));

        list.Remove(App("win32:new", "Steam"));

        Assert.Empty(list.Entries);
        Assert.Empty(new ProtectedList(fs, File).Entries);
    }

    [Fact]
    public void KeepsADamagedFileInsteadOfOverwritingIt()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData> { [File] = new("[{ broken") });
        var list = new ProtectedList(fs, File);

        Assert.True(list.LoadFailed);
        Assert.Empty(list.Entries);

        list.Add(App("win32:a", "A"));

        Assert.Equal("[{ broken", fs.File.ReadAllText(File + ".damaged"));
        Assert.Single(new ProtectedList(fs, File).Entries);
    }

    [Fact]
    public void ServiceChecksBuiltInFirst_ThenTheUserList()
    {
        var list = new ProtectedList(new MockFileSystem(), File);
        var service = new ProtectionService(list);
        InstalledItem steam = App("win32:steam", "Steam");
        InstalledItem driver = App("win32:drv", "NVIDIA Graphics Driver 621.47");

        Assert.False(service.IsProtected(steam));
        list.Add(steam);
        list.Add(driver);

        Assert.Equal(ProtectionKind.User, service.Check(steam)?.Kind);
        Assert.Equal(ProtectionKind.BuiltIn, service.Check(driver)?.Kind);
    }
}
