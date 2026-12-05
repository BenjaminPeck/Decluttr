using Decluttr.App.ViewModels;
using Decluttr.Core.Dashboard;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Decluttr.App.Views;

/// <summary>The dashboard. Read-only: every button takes you to the page where things happen.</summary>
public sealed partial class HomePage : Page
{
    public HomePage()
    {
        ViewModel = new DashboardViewModel(App.Current.AppsViewModel, App.Current.History, new WindowsDriveSource());
        InitializeComponent();
    }

    public DashboardViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();

        // Reading the installed apps changes nothing; it's what the dashboard needs. Does nothing once scanned.
        await App.Current.AppsViewModel.EnsureLoadedAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private async void ScanApps_Click(object sender, RoutedEventArgs e)
    {
        AppsViewModel apps = App.Current.AppsViewModel;
        await apps.EnsureLoadedAsync(force: apps.HasScanned);
    }

    private void ReviewLeftovers_Click(object sender, RoutedEventArgs e) => App.Current.MainWindow.NavigateTo("apps");

    private void OpenHistory_Click(object sender, RoutedEventArgs e) => App.Current.MainWindow.NavigateTo("history");

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => App.Current.MainWindow.NavigateTo("settings");

    private void BigApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
        {
            App.Current.AppsViewModel.Show(id);
            App.Current.MainWindow.NavigateTo("apps");
        }
    }
}
