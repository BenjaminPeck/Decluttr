using Decluttr.App.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;

namespace Decluttr.App;

public sealed partial class MainWindow : Window
{
    private const int DefaultWidth = 1280;
    private const int DefaultHeight = 840;
    private const int MinimumWidth = 900;
    private const int MinimumHeight = 600;

    private static readonly Dictionary<string, Type> Pages = new()
    {
        ["home"] = typeof(HomePage),
        ["apps"] = typeof(AppsPage),
        ["cleaner"] = typeof(CleanerPage),
        ["history"] = typeof(HistoryPage),
        ["settings"] = typeof(SettingsPage),
    };

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Decluttr.ico"));
        Activated += OnActivated;

        SizeAndCenter();

        NavView.SelectedItem = NavView.MenuItems[0];
    }

    /// <summary>Navigates to a page by its tag: home, apps, cleaner, history or settings.</summary>
    public void NavigateTo(string tag)
    {
        if (tag == "settings")
        {
            NavView.SelectedItem = NavView.SettingsItem;
            return;
        }

        NavView.SelectedItem = NavView.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(item => (string)item.Tag == tag);
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        string? tag = args.IsSettingsSelected ? "settings" : (args.SelectedItem as NavigationViewItem)?.Tag as string;
        if (tag is null || !Pages.TryGetValue(tag, out Type? pageType) || ContentFrame.CurrentSourcePageType == pageType)
        {
            return;
        }

        ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        // Dim the title text when the window loses focus, like built-in Windows apps.
        // Opacity rather than a brush, so it keeps following the current theme.
        AppTitleText.Opacity = args.WindowActivationState == WindowActivationState.Deactivated ? 0.5 : 1.0;
    }

    private void SizeAndCenter()
    {
        double scale = GetDpiScale();

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(MinimumWidth * scale);
            presenter.PreferredMinimumHeight = (int)(MinimumHeight * scale);
        }

        DisplayArea display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        RectInt32 work = display.WorkArea;

        int width = Math.Min((int)(DefaultWidth * scale), work.Width);
        int height = Math.Min((int)(DefaultHeight * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(
            work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2,
            width,
            height));
    }

    private double GetDpiScale()
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return NativeMethods.GetDpiForWindow(hwnd) / 96.0;
    }
}
