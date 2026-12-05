using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Scanning;
using Decluttr.Core.Tests.Fakes;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Scanning;

public class Win32IconResolverTests
{
    private const string AcrobatCode = "{AC76BA86-1033-1033-7760-BC15014EA700}";

    private static Win32IconResolver Resolver(MockFileSystem fs, FakeRegistry? registry = null) =>
        new(fs, registry ?? new FakeRegistry());

    private static MockFileSystem Files(params string[] paths) =>
        new(paths.ToDictionary(p => p, _ => new MockFileData("")));

    [Fact]
    public void KeepsTheRegisteredIcon_WhenItExists()
    {
        var fs = Files(@"C:\App\app.exe", @"C:\App\app.ico");
        var result = Resolver(fs).Resolve("App", @"C:\App\app.exe", 2, null, @"C:\App", null);
        Assert.Equal((@"C:\App\app.exe", 2), result);
    }

    [Theory]
    [InlineData(AcrobatCode, "68AB67CA330133017706CB5110E47A00")]
    [InlineData("{795F9101-3A31-5313-82FC-13CFC9E0FE17}", "1019F59713A3313528CF31FC9C0EEF71")]
    [InlineData("not a guid", null)]
    public void PackGuid_MatchesWindowsInstallerFormat(string code, string? expected) =>
        Assert.Equal(expected, Win32IconResolver.PackGuid(code));

    [Fact]
    public void UsesTheMsiProductIcon_WhenThereIsNoDisplayIcon()
    {
        string ico = @"C:\Windows\Installer\" + AcrobatCode + @"\_SC_Acrobat.ico";
        var registry = new FakeRegistry().AddKey(
            RegistryHive.LocalMachine, RegistryView.Registry64,
            @"SOFTWARE\Classes\Installer\Products\68AB67CA330133017706CB5110E47A00",
            new { ProductIcon = ico });

        var result = Resolver(Files(ico), registry).Resolve("Adobe Acrobat (64-bit)", null, 0, AcrobatCode, null, "MsiExec.exe /I" + AcrobatCode);

        Assert.Equal(ico, result.Path);
    }

    [Fact]
    public void FallsBack_WhenTheRegisteredIconWasDeleted()
    {
        // Steam deletes its icon cache; the game's DisplayIcon then points at nothing.
        string cached = @"C:\Steam\appcache\librarycache\730\8dbc71957312bbd3baea65848b545be9eae2a355.jpg";
        var fs = Files(@"C:\Steam\steam.exe", cached, @"C:\Steam\appcache\librarycache\730\library_hero.jpg");

        var result = Resolver(fs).Resolve(
            "Counter-Strike 2", @"C:\Steam\steam\games\deleted.ico", 0, null,
            @"C:\Steam\steamapps\common\Counter-Strike Global Offensive", @"""C:\Steam\steam.exe"" steam://uninstall/730");

        Assert.Equal(cached, result.Path);
    }

    [Fact]
    public void UsesOlderSteamIconLayout()
    {
        var fs = Files(@"C:\Steam\steam.exe", @"C:\Steam\appcache\librarycache\440_icon.jpg");
        var result = Resolver(fs).Resolve("Team Fortress 2", null, 0, null, null, @"""C:\Steam\steam.exe"" steam://uninstall/440");
        Assert.Equal(@"C:\Steam\appcache\librarycache\440_icon.jpg", result.Path);
    }

    [Fact]
    public void UsesSquirrelAppIco()
    {
        var fs = Files(@"C:\Users\Test\AppData\Local\Discord\app.ico", @"C:\Users\Test\AppData\Local\Discord\Update.exe");
        var result = Resolver(fs).Resolve("Discord", null, 0, null, @"C:\Users\Test\AppData\Local\Discord", @"C:\Users\Test\AppData\Local\Discord\Update.exe --uninstall");
        Assert.Equal(@"C:\Users\Test\AppData\Local\Discord\app.ico", result.Path);
    }

    [Fact]
    public void FindsAMatchingExe_InTheInstallFolderOrOneLevelDown()
    {
        var fs = Files(
            @"C:\Program Files\Adobe\Acrobat DC\Acrobat\AcroCEF.exe",
            @"C:\Program Files\Adobe\Acrobat DC\Acrobat\Acrobat.exe",
            @"C:\Program Files\Adobe\Acrobat DC\Acrobat\unins000.exe");

        var result = Resolver(fs).Resolve("Adobe Acrobat (64-bit)", null, 0, null, @"C:\Program Files\Adobe\Acrobat DC", null);

        Assert.Equal(@"C:\Program Files\Adobe\Acrobat DC\Acrobat\Acrobat.exe", result.Path);
    }

    [Fact]
    public void IgnoresUninstallersAndUpdaters_AndNamesThatDontMatch()
    {
        var fs = Files(@"C:\Apps\Thing\unins000.exe", @"C:\Apps\Thing\Update.exe", @"C:\Apps\Thing\other.exe");
        var result = Resolver(fs).Resolve("Thing", null, 0, null, @"C:\Apps\Thing", @"C:\Apps\Thing\unins000.exe");
        Assert.Null(result.Path);
    }

    [Fact]
    public void NeverSearchesADriveRoot()
    {
        var fs = Files(@"C:\Thing.exe");
        Assert.Null(Resolver(fs).Resolve("Thing", null, 0, null, @"C:\", null).Path);
    }

    [Fact]
    public void UsesTheUninstallerExe_WhenItIsTheAppItself()
    {
        var fs = Files(@"C:\Program Files\Docker\Docker Desktop Installer.exe", @"C:\Program Files\Tool\tool-manager.exe");
        var result = Resolver(fs).Resolve("Some Tool", null, 0, null, null, @"""C:\Program Files\Tool\tool-manager.exe"" /remove");
        Assert.Equal(@"C:\Program Files\Tool\tool-manager.exe", result.Path);
    }

    [Theory]
    [InlineData("MsiExec.exe /X{AC76BA86-1033-1033-7760-BC15014EA700}")]
    [InlineData(@"C:\Windows\System32\rundll32.exe foo.dll,Uninstall")]
    public void NeverUsesMsiexecOrRundll(string uninstall)
    {
        var fs = Files(@"C:\Windows\System32\msiexec.exe", @"C:\Windows\System32\rundll32.exe", @"MsiExec.exe");
        Assert.Null(Resolver(fs).Resolve("App", null, 0, null, null, uninstall).Path);
    }

    [Theory]
    [InlineData(@"""C:\A b\c.exe"" /x", @"C:\A b\c.exe")]
    [InlineData(@"C:\A b\c.exe /x", @"C:\A b\c.exe")]
    [InlineData("", null)]
    [InlineData("\"unterminated", null)]
    public void ExecutableOf(string commandLine, string? expected) =>
        Assert.Equal(expected, Win32IconResolver.ExecutableOf(commandLine));
}
