using System.IO.Abstractions;
using Decluttr.App.Services;
using Decluttr.App.ViewModels;
using Decluttr.Core;
using Decluttr.Core.Processes;
using Decluttr.Core.Protection;
using Decluttr.Core.Registry;
using Decluttr.Core.Scanning;
using Decluttr.Core.Scanning.PackageManagers;
using Decluttr.Core.Scanning.Store;
using Decluttr.Core.Settings;
using Decluttr.Core.Sizing;
using Microsoft.UI.Xaml;

namespace Decluttr.App;

public partial class App : Application
{
    private MainWindow? _window;
    private AppsViewModel? _appsViewModel;
    private ProtectionService? _protection;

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
    public AppsViewModel AppsViewModel => _appsViewModel ??= new AppsViewModel(
        CreateInventory(),
        new IconCache(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()),
        CreateSizeService(),
        Protection);

    private SizeService CreateSizeService()
    {
        var fs = new FileSystem();
        return new SizeService(
            new FootprintBuilder(fs, ScanEnvironment.FromCurrentProcess()),
            new FolderMeasurer(fs),
            new SizeCache(fs, Paths.SizeCacheFile));
    }

    private static InventoryService CreateInventory()
    {
        var fs = new FileSystem();
        var env = ScanEnvironment.FromCurrentProcess();
        var runner = new ProcessCommandRunner();
        var registry = new WindowsRegistryReader();

        // Order matters only for merging: Win32 and Store first, so package-manager rows attach to them.
        return new InventoryService(
        [
            new Win32AppScanner(registry, icons: new Win32IconResolver(fs, registry)),
            new StoreAppScanner(new WindowsStorePackageSource(), fs),
            new WingetScanner(runner, fs, env),
            new ChocolateyScanner(fs, env),
            new ScoopScanner(fs, env),
            new NpmScanner(runner, fs, env),
            new PipScanner(runner, fs, env),
            new DotnetToolScanner(runner, fs, env),
        ],
        new PathExecutableScanner(fs, env));
    }

    public MainWindow MainWindow => _window ?? throw new InvalidOperationException("The main window has not been created yet.");

    public void UpdateSettings(AppSettings settings)
    {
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
        _window = new MainWindow();
        Theme.Attach(_window, Settings.Theme);
        _window.Activate();
    }
}
