using System.IO.Abstractions;
using Decluttr.App.Services;
using Decluttr.App.ViewModels;
using Decluttr.Core;
using Decluttr.Core.History;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Processes;
using Decluttr.Core.Protection;
using Decluttr.Core.Registry;
using Decluttr.Core.Restore;
using Decluttr.Core.Scanning;
using Decluttr.Core.Scanning.PackageManagers;
using Decluttr.Core.Scanning.Store;
using Decluttr.Core.Settings;
using Decluttr.Core.Sizing;
using Decluttr.Core.Uninstall;
using Microsoft.UI.Xaml;

namespace Decluttr.App;

public partial class App : Application
{
    private MainWindow? _window;
    private AppsViewModel? _appsViewModel;
    private ProtectionService? _protection;
    private ActionLog? _log;
    private HistoryStore? _history;
    private RestorePointService? _restorePoints;
    private EdgeUnlock? _edgeUnlock;
    private Decluttr.Core.Cleaner.StorageCleaner? _cleaner;

    public App()
    {
        Paths = AppPaths.Default;
        UnhandledException += (_, e) => WriteCrashReport(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrashReport(e.ExceptionObject as Exception);

        InitializeComponent();

        SettingsStore = new JsonSettingsStore(new FileSystem(), Paths.SettingsFile);
        Settings = SettingsStore.Load();
    }

    public static new App Current => (App)Application.Current;

    public AppPaths Paths { get; }

    public ISettingsStore SettingsStore { get; }

    /// <summary>The current settings. Replace via <see cref="UpdateSettings"/> so changes are saved.</summary>
    public AppSettings Settings { get; private set; }

    public ThemeService Theme { get; } = new();

    /// <summary>Built-in protections and the user's protected list, shared by every page.</summary>
    public ProtectionService Protection =>
        _protection ??= new ProtectionService(new ProtectedList(new FileSystem(), Paths.ProtectedListFile));

    /// <summary>Shared by every visit to the Apps page, so the scan result survives navigation.</summary>
    public AppsViewModel AppsViewModel => _appsViewModel ??= CreateAppsViewModel();

    /// <summary>Every action Decluttr takes is written here.</summary>
    public ActionLog Log => _log ??= new ActionLog(new FileSystem(), Paths.LogsDirectory);

    /// <summary>What was removed and cleaned, shown on the History page.</summary>
    public HistoryStore History => _history ??= new HistoryStore(new FileSystem(), Paths.HistoryFile);

    /// <summary>Lets Edge's uninstaller run outside the EEA, and puts the settings back.</summary>
    public EdgeUnlock EdgeUnlock => _edgeUnlock ??= new EdgeUnlock(new WindowsEdgeSettings(), new FileSystem(), Paths.EdgeUnlockFile, Log);

    /// <summary>Finds and cleans temp files, caches and the Recycle Bin.</summary>
    public Decluttr.Core.Cleaner.StorageCleaner Cleaner => _cleaner ??= new Decluttr.Core.Cleaner.StorageCleaner(
        new FileSystem(), ScanEnvironment.FromCurrentProcess(), new Decluttr.Core.Cleaner.WindowsProcessChecker(), new Decluttr.Core.Cleaner.WindowsRecycleBin(), Log);

    public RestorePointService RestorePoints => _restorePoints ??= new RestorePointService(new WmiSystemRestore(), Log);

    private AppsViewModel CreateAppsViewModel()
    {
        var fs = new FileSystem();
        var env = ScanEnvironment.FromCurrentProcess();
        Scanners scanners = CreateScanners(fs, env);

        var storePackages = new StorePackageRemover();
        var registryEditor = new WindowsRegistryEditor(env.WindowsDirectory);
        var edgeDirect = new EdgeDirectRemoval(
            fs, registryEditor, new WindowsEdgeSystem(env.WindowsDirectory), new ShellShortcutReader(), env, Log, Paths.BackupsDirectory);
        var queue = new UninstallQueue(
            new UninstallExecutor(storePackages, EdgeUnlock, edgeDirect),
            new ScannerInstallChecker(scanners.BySource),
            Protection,
            Log);

        var registry = new WindowsRegistryReader();
        var guard = new LeftoverGuard(env);
        var leftovers = new LeftoverReviewViewModel(
            new LeftoverFinder(fs, registry, new ShellShortcutReader(), env, guard),
            new LeftoverRemover(fs, registryEditor, guard, Log, Paths.BackupsDirectory, store: storePackages),
            History);

        return new AppsViewModel(
            new InventoryService(scanners.All, scanners.Path),
            new IconCache(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()),
            CreateSizeService(),
            Protection,
            new UninstallPlanner(fs, env, Protection, edgeDirect),
            new QueueViewModel(queue),
            leftovers,
            History);
    }

    private SizeService CreateSizeService()
    {
        var fs = new FileSystem();
        return new SizeService(
            new FootprintBuilder(fs, ScanEnvironment.FromCurrentProcess()),
            new FolderMeasurer(fs),
            new SizeCache(fs, Paths.SizeCacheFile));
    }

    private sealed record Scanners(IReadOnlyList<IAppScanner> All, PathExecutableScanner Path, IReadOnlyDictionary<InstallSource, IAppScanner> BySource);

    private static Scanners CreateScanners(IFileSystem fs, ScanEnvironment env)
    {
        var runner = new ProcessCommandRunner();
        var registry = new WindowsRegistryReader();

        // The same scanners check that an uninstalled item has really gone.
        var bySource = new Dictionary<InstallSource, IAppScanner>
        {
            [InstallSource.Win32] = new Win32AppScanner(registry, icons: new Win32IconResolver(fs, registry)),
            [InstallSource.Store] = new StoreAppScanner(new WindowsStorePackageSource(), fs),
            [InstallSource.Winget] = new WingetScanner(runner, fs, env),
            [InstallSource.Chocolatey] = new ChocolateyScanner(fs, env),
            [InstallSource.Scoop] = new ScoopScanner(fs, env),
            [InstallSource.Npm] = new NpmScanner(runner, fs, env),
            [InstallSource.Pip] = new PipScanner(runner, fs, env),
            [InstallSource.DotnetTool] = new DotnetToolScanner(runner, fs, env),
        };

        // Order matters only for merging: Win32 and Store first, so package-manager rows attach to them.
        IAppScanner[] all =
        [
            bySource[InstallSource.Win32],
            bySource[InstallSource.Store],
            bySource[InstallSource.Winget],
            bySource[InstallSource.Chocolatey],
            bySource[InstallSource.Scoop],
            bySource[InstallSource.Npm],
            bySource[InstallSource.Pip],
            bySource[InstallSource.DotnetTool],
        ];

        return new Scanners(all, new PathExecutableScanner(fs, env), bySource);
    }

    public MainWindow MainWindow => _window ?? throw new InvalidOperationException("The main window has not been created yet.");

    public void UpdateSettings(AppSettings settings)
    {
        if (settings.CreateRestorePointBeforeRemoval != Settings.CreateRestorePointBeforeRemoval)
        {
            Log.Write("settings", "Create a restore point before every removal: " + (settings.CreateRestorePointBeforeRemoval ? "on" : "off"));
        }

        if (settings.Theme != Settings.Theme)
        {
            Log.Write("settings", "Theme: " + settings.Theme);
        }

        Settings = settings;
        SettingsStore.Save(settings);
    }

    private void WriteCrashReport(Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(Paths.LogsDirectory);
            string file = Path.Combine(Paths.LogsDirectory, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(file, $"{DateTime.Now:O}{Environment.NewLine}{exception}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing more we can do while crashing.
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // A previous Edge removal that didn't finish: put the user's region back first.
            EdgeUnlock.RestoreIfInterrupted();
        }
        catch (Exception ex)
        {
            Log.Write("edge", "Couldn't check for an unfinished Edge removal: " + ex.Message);
        }

        _window = new MainWindow();
        Theme.Attach(_window, Settings.Theme);
        _window.Activate();
    }
}
