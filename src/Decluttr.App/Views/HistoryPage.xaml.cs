using System.Diagnostics;
using Decluttr.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Decluttr.App.Views;

public sealed partial class HistoryPage : Page
{
    public HistoryPage()
    {
        ViewModel = new HistoryViewModel(App.Current.History);
        InitializeComponent();
    }

    public HistoryViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Load();
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenFolder(App.Current.Paths.LogsDirectory);

    private void OpenBackups_Click(object sender, RoutedEventArgs e) => OpenFolder(App.Current.Paths.BackupsDirectory);

    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    /// <summary>Asks first; Cancel is the default. Logs and registry backups are kept.</summary>
    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Clear history?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = "This removes the list on this page. The logs and registry backups are kept.",
            },
            PrimaryButtonText = "Clear history",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            ViewModel.Clear();
        }
    }
}
