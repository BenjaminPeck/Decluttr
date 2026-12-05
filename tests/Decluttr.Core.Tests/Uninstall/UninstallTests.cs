using System.Diagnostics;
using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Tests.Scanning;
using Decluttr.Core.Uninstall;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Uninstall;

public class CommandLineTests
{
    [Theory]
    [InlineData(@"""C:\Program Files\App\unins000.exe"" /SILENT", @"C:\Program Files\App\unins000.exe", "/SILENT")]
    [InlineData(@"C:\Program Files\App\unins000.exe /SILENT", @"C:\Program Files\App\unins000.exe", "/SILENT")]
    [InlineData(@"C:\Program Files\App\uninstall.exe", @"C:\Program Files\App\uninstall.exe", "")]
    [InlineData(@"MsiExec.exe /X{AC76BA86-1033-1033-7760-BC15014EA700}", "MsiExec.exe", "/X{AC76BA86-1033-1033-7760-BC15014EA700}")]
    [InlineData(@"C:\App\Update.exe --uninstall -s", @"C:\App\Update.exe", "--uninstall -s")]
    [InlineData(@"""C:\Steam\steam.exe"" steam://uninstall/730", @"C:\Steam\steam.exe", "steam://uninstall/730")]
    [InlineData(@"C:\Tools\thing.exefile.exe /x", @"C:\Tools\thing.exefile.exe", "/x")]
    [InlineData("rundll32 setupapi.dll,Remove", "rundll32", "setupapi.dll,Remove")]
    public void SplitsProgramFromArguments(string commandLine, string program, string arguments) =>
        Assert.Equal((program, arguments), CommandLine.Split(commandLine));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"unterminated")]
    public void RejectsUnusableCommandLines(string commandLine) => Assert.Null(CommandLine.Split(commandLine));

    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("has space", "\"has space\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    public void QuotesLikeTheCRuntime(string argument, string expected) => Assert.Equal(expected, CommandLine.Quote(argument));
}

public class UninstallPlannerTests
{
    private static readonly string[] Files =
    [
        @"C:\Windows\System32\msiexec.exe",
        @"C:\Windows\System32\cmd.exe",
        @"C:\Program Files\App\unins000.exe",
        @"C:\Program Files\App\quiet.exe",
        @"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\winget.exe",
        @"C:\Program Files\nodejs\npm.cmd",
        @"C:\Python313\python.exe",
        @"C:\Program Files\dotnet\dotnet.exe",
        @"C:\ProgramData\chocolatey\bin\choco.exe",
        @"C:\Users\Test\scoop\shims\scoop.cmd",
        @"C:\Program Files (x86)\Microsoft\Edge\Application\158.0.4370.61\Installer\setup.exe",
    ];

    private static UninstallPlanner Planner(FakeProtection? protection = null) =>
        new(TestMachine.Files(Files), TestMachine.Environment(@"C:\Users\Test\scoop\shims"), (protection ?? new FakeProtection()).Service);

    private static InstalledItem Win32(string? uninstall, string? quiet = null, bool msi = false, string? productCode = null, string name = "App") => new()
    {
        Id = "win32:" + name,
        Name = name,
        Source = InstallSource.Win32,
        Win32 = new Win32Registration
        {
            Hive = RegistryHive.LocalMachine,
            View = RegistryView.Registry64,
            KeyPath = "k",
            KeyName = "k",
            UninstallString = uninstall,
            QuietUninstallString = quiet,
            IsWindowsInstaller = msi,
            ProductCode = productCode,
        },
    };

    private static InstalledItem Pkg(InstallSource source, string id, string? tool = null, string? scope = null) => new()
    {
        Id = $"{source}:{id}",
        Name = id,
        Source = source,
        Package = new PackageRef { Manager = source, PackageId = id, ToolPath = tool, Scope = scope },
    };

    private static UninstallPlan Ok(PlanResult result)
    {
        Assert.Null(result.NotPossibleReason);
        return result.Plan!;
    }

    [Fact]
    public void MsiAppsAlwaysUseRemoveNeverRepair()
    {
        const string Code = "{AC76BA86-1033-1033-7760-BC15014EA700}";
        UninstallPlan plan = Ok(Planner().Plan(Win32("MsiExec.exe /I" + Code, msi: true, productCode: Code)));

        Assert.Equal(@"C:\Windows\System32\msiexec.exe", plan.Program);
        Assert.Equal($"/x {Code} /passive /norestart", plan.Arguments);
    }

    [Fact]
    public void RecognisesMsiexecStrings_EvenWithoutTheWindowsInstallerFlag()
    {
        UninstallPlan plan = Ok(Planner().Plan(Win32("MsiExec.exe /I{6c961b14-8e36-4a2c-8dc8-5d4d0a3a1b45}")));
        Assert.Equal("/x {6C961B14-8E36-4A2C-8DC8-5D4D0A3A1B45} /passive /norestart", plan.Arguments);
    }

    [Fact]
    public void PrefersTheQuietUninstaller()
    {
        UninstallPlan plan = Ok(Planner().Plan(Win32(@"""C:\Program Files\App\unins000.exe""", @"""C:\Program Files\App\quiet.exe"" /S")));

        Assert.Equal((@"C:\Program Files\App\quiet.exe", "/S", true), (plan.Program, plan.Arguments, plan.IsQuiet));
    }

    [Fact]
    public void FallsBackToTheVisibleUninstaller()
    {
        UninstallPlan plan = Ok(Planner().Plan(Win32(@"C:\Program Files\App\unins000.exe /LOG", @"""C:\Missing\quiet.exe"" /S")));

        Assert.Equal((@"C:\Program Files\App\unins000.exe", "/LOG", false), (plan.Program, plan.Arguments, plan.IsQuiet));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\Gone\uninstall.exe")]
    public void RefusesWhenThereIsNoUsableUninstaller(string? uninstall) =>
        Assert.NotNull(Planner().Plan(Win32(uninstall)).NotPossibleReason);

    [Fact]
    public void RefusesProtectedItems()
    {
        var protection = new FakeProtection();
        InstalledItem app = Win32(@"C:\Program Files\App\unins000.exe");
        protection.List.Add(app);

        Assert.StartsWith("Protected", Planner(protection).Plan(app).NotPossibleReason);
        Assert.StartsWith("Protected", Planner().Plan(Win32(@"C:\Program Files\App\unins000.exe", name: "NVIDIA Graphics Driver")).NotPossibleReason);
    }

    [Fact]
    public void RefusesLooseProgramsForNow()
    {
        var item = new InstalledItem { Id = "path:x", Name = "x", Source = InstallSource.Path, ExecutablePath = @"C:\Tools\x.exe" };
        Assert.NotNull(Planner().Plan(item).NotPossibleReason);
    }

    [Fact]
    public void StoreAppsAreRemovedForEveryAccountEvenWhenOnlyProvisioned()
    {
        var item = new InstalledItem
        {
            Id = "store:Spotify_x",
            Name = "Spotify",
            Source = InstallSource.Store,
            Store = new StoreRegistration { PackageFullName = "Spotify_1.0_x64__x", PackageFamilyName = "Spotify_x" },
        };

        UninstallPlan plan = Ok(Planner().Plan(item));
        Assert.Equal((UninstallKind.StorePackage, "Spotify_1.0_x64__x", "Spotify_x"), (plan.Kind, plan.PackageFullName, plan.PackageFamilyName));
        Assert.Contains("every account", plan.Description);
        Assert.Contains("every account", plan.DisplayCommand);

        var provisionedOnly = item with { Store = item.Store with { IsInstalledForUser = false, IsProvisioned = true } };
        Assert.Equal(UninstallKind.StorePackage, Ok(Planner().Plan(provisionedOnly)).Kind);
    }

    [Fact]
    public void AppsThatHideTheirUninstallButtonAreRemovableWithAWarning()
    {
        const string Code = "{6C961B14-8E36-4A2C-8DC8-5D4D0A3A1B45}";
        InstalledItem plain = Win32("MsiExec.exe /I" + Code, msi: true, productCode: Code, name: "Office");
        InstalledItem hidden = plain with { Win32 = plain.Win32! with { NoRemove = true } };

        Assert.Null(Ok(Planner().Plan(plain)).Warning);
        Assert.Contains("hide its Uninstall button", Ok(Planner().Plan(hidden)).Warning);
    }

    [Fact]
    public void EdgeRunsItsOwnUninstallerUnlockedAndKeepsWebView2()
    {
        InstalledItem edge = Win32(
            "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\158.0.4370.61\\Installer\\setup.exe\" --uninstall --msedge --channel=stable --system-level --verbose-logging",
            name: "Microsoft Edge") with { Win32 = null };
        edge = edge with
        {
            Win32 = new Win32Registration
            {
                Hive = RegistryHive.LocalMachine,
                View = RegistryView.Registry32,
                KeyPath = "k",
                KeyName = "Microsoft Edge",
                UninstallString = "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\158.0.4370.61\\Installer\\setup.exe\" --uninstall --msedge --channel=stable --system-level --verbose-logging",
                NoRemove = true,
            },
        };

        UninstallPlan plan = Ok(Planner().Plan(edge));

        Assert.Equal(UninstallKind.EdgeUnlocked, plan.Kind);
        Assert.Equal("--uninstall --msedge --channel=stable --system-level --verbose-logging --force-uninstall", plan.Arguments);
        Assert.Contains("Ireland", plan.Warning);
        Assert.Contains("WebView2", plan.Warning);
        Assert.NotNull(Planner().Plan(edge with { Name = "Microsoft Edge WebView2 Runtime" }).NotPossibleReason);
        Assert.NotNull(Planner().Plan(edge with { Name = "Microsoft Edge Update" }).NotPossibleReason);
    }

    [Fact]
    public void PackageManagersGetTheirOwnUninstallCommands()
    {
        UninstallPlanner planner = Planner();

        UninstallPlan pip = Ok(planner.Plan(Pkg(InstallSource.Pip, "black", @"C:\Python313\python.exe")));
        Assert.Equal((@"C:\Python313\python.exe", "-m pip uninstall -y black"), (pip.Program, pip.Arguments));

        UninstallPlan winget = Ok(planner.Plan(Pkg(InstallSource.Winget, "Vendor.App", @"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\winget.exe")));
        Assert.Equal("uninstall --id Vendor.App --exact --silent --disable-interactivity --accept-source-agreements", winget.Arguments);

        UninstallPlan dotnet = Ok(planner.Plan(Pkg(InstallSource.DotnetTool, "dotnet-ef", @"C:\Program Files\dotnet\dotnet.exe")));
        Assert.Equal("tool uninstall -g dotnet-ef", dotnet.Arguments);

        UninstallPlan choco = Ok(planner.Plan(Pkg(InstallSource.Chocolatey, "jq")));
        Assert.Equal((@"C:\ProgramData\chocolatey\bin\choco.exe", "uninstall jq -y"), (choco.Program, choco.Arguments));

        Assert.All([pip, winget, dotnet, choco], p => Assert.True(p.IsQuiet));
    }

    [Fact]
    public void CmdShimsRunThroughCmd()
    {
        UninstallPlan npm = Ok(Planner().Plan(Pkg(InstallSource.Npm, "@angular/cli", @"C:\Program Files\nodejs\npm.cmd")));
        Assert.Equal(@"C:\Windows\System32\cmd.exe", npm.Program);
        Assert.Equal(@"/d /s /c """"C:\Program Files\nodejs\npm.cmd"" uninstall -g @angular/cli""", npm.Arguments);

        UninstallPlan scoop = Ok(Planner().Plan(Pkg(InstallSource.Scoop, "jq", scope: "global")));
        Assert.Equal(@"/d /s /c ""C:\Users\Test\scoop\shims\scoop.cmd uninstall jq --global""", scoop.Arguments);
    }

    [Theory]
    [InlineData("evil & del C:\\")]
    [InlineData("name|more")]
    [InlineData("a\"b")]
    [InlineData("-rf")]
    [InlineData("%PATH%")]
    public void RefusesPackageNamesThatCouldInjectCommands(string id) =>
        Assert.NotNull(Planner().Plan(Pkg(InstallSource.Npm, id, @"C:\Program Files\nodejs\npm.cmd")).NotPossibleReason);

    [Fact]
    public void RefusesWhenTheToolIsMissing() =>
        Assert.NotNull(Planner().Plan(Pkg(InstallSource.Pip, "black", @"C:\Gone\python.exe")).NotPossibleReason);
}

public class UninstallQueueTests
{
    private static UninstallPlan Plan(string name) => new()
    {
        Item = new InstalledItem { Id = "win32:" + name, Name = name, Source = InstallSource.Win32 },
        Kind = UninstallKind.Command,
        Description = "test",
        Program = @"C:\u.exe",
    };

    private sealed class FakeExecutor : IUninstallExecutor
    {
        public List<string> Ran { get; } = [];

        public Dictionary<string, int> ExitCodes { get; } = [];

        public HashSet<string> Throws { get; } = [];

        public Action<string>? OnRun { get; set; }

        public int Running { get; private set; }

        public int MaxRunning { get; private set; }

        public async Task<int> RunAsync(UninstallPlan plan)
        {
            Running++;
            MaxRunning = Math.Max(MaxRunning, Running);
            Ran.Add(plan.Item.Name);
            OnRun?.Invoke(plan.Item.Name);
            await Task.Yield();
            Running--;
            if (Throws.Contains(plan.Item.Name))
            {
                throw new InvalidOperationException("boom");
            }

            return ExitCodes.GetValueOrDefault(plan.Item.Name);
        }
    }

    private sealed class FakeChecker : IInstallChecker
    {
        public HashSet<string> StillThere { get; } = [];

        /// <summary>Items that disappear only after this many checks.</summary>
        public Dictionary<string, int> GoneAfter { get; } = [];

        public Task<bool> IsStillInstalledAsync(InstalledItem item, CancellationToken cancellationToken)
        {
            if (GoneAfter.TryGetValue(item.Name, out int remaining))
            {
                GoneAfter[item.Name] = remaining - 1;
                return Task.FromResult(remaining > 0);
            }

            return Task.FromResult(StillThere.Contains(item.Name));
        }
    }

    private static (UninstallQueue Queue, FakeExecutor Executor, FakeChecker Checker, FakeProtection Protection, MockFileSystem Fs) Setup()
    {
        var executor = new FakeExecutor();
        var checker = new FakeChecker();
        var protection = new FakeProtection();
        var fs = new MockFileSystem();
        var log = new ActionLog(fs, @"C:\Logs");
        return (new UninstallQueue(executor, checker, protection.Service, log, _ => Task.CompletedTask), executor, checker, protection, fs);
    }

    [Fact]
    public async Task RunsOneAtATime_InOrder_AndKeepsGoingAfterFailures()
    {
        var (queue, executor, checker, _, _) = Setup();
        executor.Throws.Add("B");
        checker.StillThere.Add("C");

        var results = await queue.RunAsync([Plan("A"), Plan("B"), Plan("C"), Plan("D")], null, CancellationToken.None);

        Assert.Equal(["A", "B", "C", "D"], executor.Ran);
        Assert.Equal(1, executor.MaxRunning);
        Assert.Equal(
            [QueueItemState.Removed, QueueItemState.Failed, QueueItemState.StillInstalled, QueueItemState.Removed],
            results.Select(r => r.State));
        Assert.Contains("boom", results[1].Message);
    }

    [Fact]
    public async Task StoppingSkipsTheRest_ButFinishesTheCurrentItem()
    {
        var (queue, executor, _, _, _) = Setup();
        using var stop = new CancellationTokenSource();
        executor.OnRun = name => { if (name == "B") { stop.Cancel(); } };

        var results = await queue.RunAsync([Plan("A"), Plan("B"), Plan("C")], null, stop.Token);

        Assert.Equal(["A", "B"], executor.Ran);
        Assert.Equal([QueueItemState.Removed, QueueItemState.Removed, QueueItemState.Skipped], results.Select(r => r.State));
    }

    [Fact]
    public async Task NeverRunsAnItemProtectedAfterPlanning()
    {
        var (queue, executor, _, protection, _) = Setup();
        UninstallPlan plan = Plan("A");
        protection.List.Add(plan.Item);

        var results = await queue.RunAsync([plan], null, CancellationToken.None);

        Assert.Empty(executor.Ran);
        Assert.Equal(QueueItemState.Failed, Assert.Single(results).State);
    }

    [Fact]
    public async Task WaitsForUninstallersThatFinishAMomentLater()
    {
        var (queue, _, checker, _, _) = Setup();
        checker.GoneAfter["A"] = 2; // Still listed on the first two checks.

        var results = await queue.RunAsync([Plan("A")], null, CancellationToken.None);

        Assert.Equal(QueueItemState.Removed, Assert.Single(results).State);
    }

    [Theory]
    [InlineData(3010, QueueItemState.Removed, "Restart")]
    [InlineData(1602, QueueItemState.StillInstalled, "cancelled")]
    public async Task ExplainsCommonExitCodes(int exitCode, QueueItemState state, string expected)
    {
        var (queue, executor, checker, _, _) = Setup();
        executor.ExitCodes["A"] = exitCode;
        if (state == QueueItemState.StillInstalled)
        {
            checker.StillThere.Add("A");
        }

        QueueResult result = Assert.Single(await queue.RunAsync([Plan("A")], null, CancellationToken.None));

        Assert.Equal(state, result.State);
        Assert.Contains(expected, result.Message);
        Assert.Equal(exitCode, result.ExitCode);
    }

    [Fact]
    public async Task ExplainsEdgeStillRefusing()
    {
        var (queue, executor, checker, _, _) = Setup();
        executor.ExitCodes["Microsoft Edge"] = 93;
        executor.ExitCodes["Other"] = 93;
        checker.StillThere.Add("Microsoft Edge");
        checker.StillThere.Add("Other");

        var results = await queue.RunAsync([Plan("Microsoft Edge"), Plan("Other")], null, CancellationToken.None);

        Assert.Contains("still refused (code 93)", results[0].Message);
        Assert.DoesNotContain("code 93", results[1].Message);
    }

    [Fact]
    public async Task ReportsProgressAndLogsEveryStep()
    {
        var (queue, _, _, _, fs) = Setup();
        var updates = new List<QueueUpdate>();

        await queue.RunAsync([Plan("A")], new SyncProgress<QueueUpdate>(updates.Add), CancellationToken.None);

        Assert.Equal(
            [QueueItemState.Waiting, QueueItemState.Running, QueueItemState.Checking, QueueItemState.Removed],
            updates.Select(u => u.State));
        string log = string.Concat(fs.Directory.GetFiles(@"C:\Logs").Select(fs.File.ReadAllText));
        Assert.Contains("Starting: A", log);
        Assert.Contains(@"C:\u.exe", log);
        Assert.Contains("Removed: A", log);
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

public class JobProcessTests
{
    [Fact]
    public async Task WaitsForChildProcessesThatOutliveTheirParent()
    {
        // cmd starts a ~2 second child in the background and exits at once, like self-relaunching uninstallers do.
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        var watch = Stopwatch.StartNew();

        int exitCode = await JobProcess.RunAndWaitForTreeAsync(cmd, $"/d /c start \"\" /b \"{ping}\" -n 3 127.0.0.1", hidden: true);

        Assert.Equal(0, exitCode);
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(1.5), $"Returned after {watch.Elapsed}");
    }

    [Fact]
    public async Task ReturnsTheExitCode()
    {
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.Equal(7, await JobProcess.RunAndWaitForTreeAsync(cmd, "/d /c exit 7", hidden: true));
    }

    [Fact]
    public async Task ThrowsWhenTheProgramDoesNotExist() =>
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(
            () => JobProcess.RunAndWaitForTreeAsync(@"C:\Definitely\Not\Here.exe", "", hidden: true));
}

/// <summary>A protection service backed by an in-memory list.</summary>
internal sealed class FakeProtection
{
    public FakeProtection()
    {
        List = new ProtectedList(new MockFileSystem(), @"C:\protected.json");
        Service = new ProtectionService(List);
    }

    public ProtectedList List { get; }

    public ProtectionService Service { get; }
}
