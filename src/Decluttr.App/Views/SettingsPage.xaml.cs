using System.Diagnostics;
using Decluttr.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Decluttr.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        ViewModel = new SettingsViewModel(App.Current);
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    private void RemovalHistory_Click(object sender, RoutedEventArgs e)
    {
        App.Current.MainWindow.NavigateTo("history");
    }

    private void RemoveProtection_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ProtectedEntryViewModel item)
        {
            ViewModel.RemoveProtection(item);
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        string folder = ViewModel.LogsFolder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }
}
