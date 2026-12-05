using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning;
using Decluttr.Core.Scanning.PackageManagers;
using Decluttr.Core.Tests.Fakes;

namespace Decluttr.Core.Tests.Scanning;

internal static class TestMachine
{
    public static ScanEnvironment Environment(string path = "", Dictionary<string, string>? variables = null) => new()
    {
        UserProfile = @"C:\Users\Test",
        AppData = @"C:\Users\Test\AppData\Roaming",
        LocalAppData = @"C:\Users\Test\AppData\Local",
        ProgramData = @"C:\ProgramData",
        ProgramFiles = @"C:\Program Files",
        ProgramFilesX86 = @"C:\Program Files (x86)",
        WindowsDirectory = @"C:\Windows",
        PathVariable = path,
        Variables = variables ?? [],
    };

    public static MockFileSystem Files(params string[] paths) =>
        new(paths.ToDictionary(p => p, _ => new MockFileData(string.Empty)));
}

public class WingetScannerTests
{
    private const string Winget = @"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\winget.exe";
    private const string Command = Winget + " list --accept-source-agreements --disable-interactivity";

    // Based on real output; first line carries the progress spinner.
    private const string Output =
        "\r   - \r   \\ \r                                                                                                                        \r" +
        "Name                     Id                                              Version      Available    Source\r\n" +
        "---------------------------------------------------------------------------------------------------------\r\n" +
        "Adobe Acrobat (64-bit)   Adobe.Acrobat.Reader.64-bit                     26.003.22110 26.003.22182 winget\r\n" +
        "Apex Legends             ARP\\Machine\\X64\\Steam App 1172470               Unknown\r\n" +
        "AV1 Video Extension      MSIX\\Microsoft.AV1VideoExtension_2.0.35.0_x64__8 2.0.35.0\r\n" +
        "Brave                    XP8C9QZMS2PC1T                                  158.1.100.62              msstore\r\n" +
        "Some Portable Tool       Vendor.Portable                                 Unknown                   winget\r\n" +
        "\r\n" +
        "2 upgrades available.\r\n";

    [Fact]
    public void Parser_ReadsRowsAndColumns()
    {
        IReadOnlyList<WingetRow> rows = WingetListParser.Parse(Output);

        Assert.Equal(5, rows.Count);
        Assert.Equal(new WingetRow("Adobe Acrobat (64-bit)", "Adobe.Acrobat.Reader.64-bit", "26.003.22110", "winget"), rows[0]);
        Assert.Equal(new WingetRow("Apex Legends", @"ARP\Machine\X64\Steam App 1172470", "Unknown", null), rows[1]);
        Assert.True(rows[1].IsLocalOnly);
        Assert.True(rows[2].IsLocalOnly);
        Assert.Equal(new WingetRow("Brave", "XP8C9QZMS2PC1T", "158.1.100.62", "msstore"), rows[3]);
    }

    [Fact]
    public void Parser_HandlesTablesWithoutAnAvailableColumn()
    {
        const string output =
            "Name    Id          Version  Source\n" +
            "-----------------------------------\n" +
            "Git     Git.Git     2.45.1   winget\n";

        Assert.Equal(new WingetRow("Git", "Git.Git", "2.45.1", "winget"), Assert.Single(WingetListParser.Parse(output)));
    }

    [Fact]
    public void Parser_AlignsWideCharacters()
    {
        // "微信" is 2 characters but 4 console columns wide.
        const string output =
            "Name     Id             Version  Source\n" +
            "---------------------------------------\n" +
            "微信     Tencent.WeChat 3.9.10   winget\n";

        Assert.Equal(new WingetRow("微信", "Tencent.WeChat", "3.9.10", "winget"), Assert.Single(WingetListParser.Parse(output)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("No installed package found matching input criteria.")]
    public void Parser_ReturnsNothingForEmptyOutput(string output) => Assert.Empty(WingetListParser.Parse(output));

    [Fact]
    public async Task Scanner_KeepsOnlyCatalogPackages()
    {
        var runner = new FakeCommandRunner().On(Command, Output);
        var scanner = new WingetScanner(runner, TestMachine.Files(Winget), TestMachine.Environment());

        var items = await scanner.ScanAsync(CancellationToken.None);

        Assert.Equal(["Adobe Acrobat (64-bit)", "Brave", "Some Portable Tool"], items.Select(i => i.Name));
        InstalledItem portable = items[2];
        Assert.Equal(InstallSource.Winget, portable.Source);
        Assert.Null(portable.Version); // "Unknown"
        Assert.Equal("Vendor.Portable", portable.Package!.PackageId);
    }

    [Fact]
    public async Task Scanner_ReturnsNothing_WhenWingetIsMissing()
    {
        var runner = new FakeCommandRunner();
        var items = await new WingetScanner(runner, new MockFileSystem(), TestMachine.Environment()).ScanAsync(CancellationToken.None);

        Assert.Empty(items);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Scanner_ReportsTimeouts()
    {
        var runner = new FakeCommandRunner().OnTimeout(Command);
        var scanner = new WingetScanner(runner, TestMachine.Files(Winget), TestMachine.Environment());

        await Assert.ThrowsAsync<TimeoutException>(() => scanner.ScanAsync(CancellationToken.None));
    }
}

public class ScoopScannerTests
{
    [Fact]
    public void ReadsUserAndGlobalApps_AndSkipsBrokenOnes()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\Users\Test\scoop\apps\ripgrep\current\manifest.json"] = new("""{ "version": "14.1.0", "homepage": "https://github.com/BurntSushi/ripgrep" }"""),
            [@"C:\Users\Test\scoop\apps\broken\14.0\readme.txt"] = new(""),
            [@"C:\ProgramData\scoop\apps\7zip\current\manifest.json"] = new("""{ "version": "24.08" }"""),
        });

        var items = new ScoopScanner(fs, TestMachine.Environment()).Scan(CancellationToken.None);

        Assert.Equal(2, items.Count);
        InstalledItem rg = items.Single(i => i.Name == "ripgrep");
        Assert.Equal("14.1.0", rg.Version);
        Assert.Equal("github.com", rg.Publisher);
        Assert.Equal(@"C:\Users\Test\scoop\apps\ripgrep", rg.InstallLocation);
        Assert.Equal("user", rg.Package!.Scope);
        Assert.Equal("global", items.Single(i => i.Name == "7zip").Package!.Scope);
    }

    [Fact]
    public void HonoursTheScoopVariable()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"D:\scoop\apps\jq\current\manifest.json"] = new("""{ "version": "1.7" }"""),
        });
        var env = TestMachine.Environment(variables: new() { ["SCOOP"] = @"D:\scoop" });

        Assert.Equal("jq", Assert.Single(new ScoopScanner(fs, env).Scan(CancellationToken.None)).Name);
    }

    [Fact]
    public void ToleratesBadManifests()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\Users\Test\scoop\apps\odd\current\manifest.json"] = new("not json"),
        });

        InstalledItem item = Assert.Single(new ScoopScanner(fs, TestMachine.Environment()).Scan(CancellationToken.None));
        Assert.Null(item.Version);
    }
}

public class ChocolateyScannerTests
{
    private const string Nuspec = """
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd">
          <metadata>
            <id>googlechrome</id>
            <version>124.0.6367.91</version>
            <title>Google Chrome</title>
            <authors>Google LLC</authors>
          </metadata>
        </package>
        """;

    [Fact]
    public void ReadsNuspecMetadata_AndSkipsFoldersWithoutOne()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\ProgramData\chocolatey\lib\googlechrome\googlechrome.nuspec"] = new(Nuspec),
            [@"C:\ProgramData\chocolatey\lib\leftover\tools\x.ps1"] = new(""),
        });

        InstalledItem item = Assert.Single(new ChocolateyScanner(fs, TestMachine.Environment()).Scan(CancellationToken.None));

        Assert.Equal("choco:googlechrome", item.Id);
        Assert.Equal("Google Chrome", item.Name);
        Assert.Equal("124.0.6367.91", item.Version);
        Assert.Equal("Google LLC", item.Publisher);
        Assert.Equal(@"C:\ProgramData\chocolatey\lib\googlechrome", item.InstallLocation);
        Assert.Equal("googlechrome", item.Package!.PackageId);
    }

    [Fact]
    public void FallsBackToFolderName_ForUnreadableNuspec()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [@"C:\ProgramData\chocolatey\lib\git\git.nuspec"] = new("<broken"),
        });

        Assert.Equal("git", Assert.Single(new ChocolateyScanner(fs, TestMachine.Environment()).Scan(CancellationToken.None)).Name);
    }
}

public class NpmScannerTests
{
    private const string Npm = @"C:\Program Files\nodejs\npm.cmd";

    [Fact]
    public async Task ListsGlobalPackages_WithTheirFolders()
    {
        var runner = new FakeCommandRunner()
            .On($"{Npm} ls -g --depth=0 --json", """{ "name": "lib", "dependencies": { "typescript": { "version": "5.4.5" }, "@angular/cli": { "version": "18.0.0" } } }""")
            .On($"{Npm} root -g", "C:\\Users\\Test\\AppData\\Roaming\\npm\\node_modules\r\n");

        var items = await new NpmScanner(runner, TestMachine.Files(Npm), TestMachine.Environment(@"C:\Program Files\nodejs")).ScanAsync(CancellationToken.None);

        Assert.Equal(2, items.Count);
        Assert.Equal("5.4.5", items[0].Version);
        Assert.Equal(@"C:\Users\Test\AppData\Roaming\npm\node_modules\@angular\cli", items[1].InstallLocation);
        Assert.Equal("@angular/cli", items[1].Package!.PackageId);
    }

    [Fact]
    public async Task UsesJson_EvenWhenNpmExitsWithWarnings()
    {
        var runner = new FakeCommandRunner()
            .On($"{Npm} ls -g --depth=0 --json", """{ "dependencies": { "eslint": { "version": "9.0.0" } } }""", exitCode: 1, stderr: "npm ERR! peer dep missing")
            .On($"{Npm} root -g", @"C:\npm\node_modules");

        var items = await new NpmScanner(runner, TestMachine.Files(Npm), TestMachine.Environment(@"C:\Program Files\nodejs")).ScanAsync(CancellationToken.None);

        Assert.Equal("eslint", Assert.Single(items).Name);
    }

    [Fact]
    public async Task ReturnsNothing_WhenNpmIsMissing() =>
        Assert.Empty(await new NpmScanner(new FakeCommandRunner(), new MockFileSystem(), TestMachine.Environment()).ScanAsync(CancellationToken.None));
}

public class DotnetToolScannerTests
{
    private const string Dotnet = @"C:\Program Files\dotnet\dotnet.exe";

    [Fact]
    public async Task ParsesToolTable()
    {
        const string output = """
            Package Id           Version      Commands
            ------------------------------------------------
            dotnet-ef            8.0.4        dotnet-ef
            powershell           7.4.2        pwsh
            """;
        var fs = TestMachine.Files(Dotnet);
        fs.AddDirectory(@"C:\Users\Test\.dotnet\tools");
        var runner = new FakeCommandRunner().On($"{Dotnet} tool list -g", output);

        var items = await new DotnetToolScanner(runner, fs, TestMachine.Environment()).ScanAsync(CancellationToken.None);

        Assert.Equal(["dotnet-ef", "powershell"], items.Select(i => i.Name));
        Assert.Equal("8.0.4", items[0].Version);
        Assert.Equal(@"C:\Users\Test\.dotnet\tools\.store\dotnet-ef", items[0].InstallLocation);
    }

    [Fact]
    public void ParsesEmptyTable() =>
        Assert.Empty(DotnetToolScanner.ParseList("Package Id      Version      Commands\n--------------------------------------\n"));

    [Fact]
    public async Task SkipsRunningDotnet_WhenNoToolsFolderExists()
    {
        var runner = new FakeCommandRunner();
        Assert.Empty(await new DotnetToolScanner(runner, TestMachine.Files(Dotnet), TestMachine.Environment()).ScanAsync(CancellationToken.None));
        Assert.Empty(runner.Calls);
    }
}

public class PipScannerTests
{
    private const string Py = @"C:\Users\Test\AppData\Local\Programs\Python\Launcher\py.exe";
    private const string Python313 = @"C:\Program Files\Python313\python.exe";
    private const string Python314 = @"C:\Users\Test\AppData\Local\Python\pythoncore-3.14-64\python.exe";
    private const string Stub = @"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\python.exe";
    private const string Info = "-c import sys,site,json;print(json.dumps({'version':'%d.%d'%sys.version_info[:2],'user':site.getusersitepackages()}))";

    [Fact]
    public void ParsesLauncherList()
    {
        const string output = " -V:3.14 *        C:\\Users\\Test\\AppData\\Local\\Python\\pythoncore-3.14-64\\python.exe\r\n -V:3.13          C:\\Program Files\\Python313\\python.exe\r\n";
        Assert.Equal([Python314, Python313], PipScanner.ParseLauncherList(output));
    }

    [Fact]
    public async Task ListsPackagesPerInterpreter_MarkingUserInstalls_AndNeverRunsTheStoreStub()
    {
        const string userSite = @"C:\\Users\\Test\\AppData\\Roaming\\Python\\Python313\\site-packages"; // JSON-escaped
        const string systemSite = @"C:\\Program Files\\Python313\\Lib\\site-packages";
        var runner = new FakeCommandRunner()
            .On($"{Py} -0p", $" -V:3.13 *   {Python313}\r\n")
            .On($"{Python313} {Info}", $$"""{"version": "3.13", "user": "{{userSite}}"}""")
            .On($"{Python313} -m pip list --format=json --verbose",
                $$"""[{"name": "requests", "version": "2.32.3", "location": "{{userSite}}", "installer": "pip"}, {"name": "pip", "version": "24.0", "location": "{{systemSite}}", "installer": "pip"}]""");

        // PATH has only the WindowsApps stub, which must be ignored.
        var fs = TestMachine.Files(Py, Python313, Stub);
        var env = TestMachine.Environment(@"C:\Users\Test\AppData\Local\Programs\Python\Launcher;C:\Users\Test\AppData\Local\Microsoft\WindowsApps");

        var items = await new PipScanner(runner, fs, env).ScanAsync(CancellationToken.None);

        Assert.Equal(2, items.Count);
        Assert.Equal("user", items.Single(i => i.Name == "requests").Package!.Scope);
        Assert.Equal("Python 3.13 (user)", items.Single(i => i.Name == "requests").Publisher);
        Assert.Equal("system", items.Single(i => i.Name == "pip").Package!.Scope);
        Assert.DoesNotContain(runner.Calls, c => c.StartsWith(Stub, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SkipsInterpretersWithoutPip()
    {
        var runner = new FakeCommandRunner()
            .On($"{Py} -0p", $" -V:3.13 *   {Python313}\r\n")
            .On($"{Python313} -m pip list --format=json --verbose", "", exitCode: 1, stderr: "No module named pip");

        var items = await new PipScanner(runner, TestMachine.Files(Py, Python313), TestMachine.Environment(@"C:\Users\Test\AppData\Local\Programs\Python\Launcher")).ScanAsync(CancellationToken.None);

        Assert.Empty(items);
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Microsoft\WindowsApps\python.exe", true)]
    [InlineData(@"C:\Program Files\Python313\python.exe", false)]
    public void DetectsStoreStubs(string path, bool expected) => Assert.Equal(expected, PipScanner.IsStoreStub(path));
}
