using Decluttr.App.Services;
using Decluttr.App.ViewModels;
using Decluttr.Core.Cleaner;
using Decluttr.Core.Formatting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Decluttr.App.Views;

public sealed partial class CleanerPage : Page
{
    private static CleanerViewModel? _shared;

    public CleanerPage()
    {
        // Shared across visits, so ticks and results survive navigation.
        ViewModel = _shared ??= new CleanerViewModel(App.Current.Cleaner, App.Current.History);
        InitializeComponent();
    }

    public CleanerViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (ViewModel.Categories.Count == 0)
        {
            await ViewModel.ScanAsync(); // Reading only.
        }
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await ViewModel.ScanAsync();

    /// <summary>Lists every ticked category, its folders and size. Cancel is the default.</summary>
    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        List<CleanCategoryViewModel> ticked = ViewModel.Ticked();
        if (ticked.Count == 0)
        {
            return;
        }

        var secondary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "These are deleted permanently, not moved to the Recycle Bin. Files in use are skipped. "
                + (App.Current.Settings.CreateRestorePointBeforeRemoval ? "A restore point is made first." : "Restore points are turned off in Settings, so none is made."),
        });

        foreach (CleanCategoryViewModel row in ticked)
        {
            CategoryScan scan = row.Scan!;
            string count = scan.Category.Kind == CleanKind.RecycleBin ? $"{scan.ItemCount:N0} items" : $"{scan.Files.Count:N0} files";
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(new TextBlock
            {
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Text = $"{row.Name} · {ByteSize.Format(scan.TotalBytes)} · {count}",
                TextWrapping = TextWrapping.Wrap,
            });
            item.Children.Add(new TextBlock
            {
                Style = caption,
                Foreground = secondary,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                Text = row.FoldersText,
            });
            panel.Children.Add(item);
        }

        panel.Children.Add(new TextBlock
        {
            Style = caption,
            Foreground = secondary,
            TextWrapping = TextWrapping.Wrap,
            Text = "Expand a category on the page to see every file it would delete.",
        });

        long total = ticked.Sum(t => t.Scan!.TotalBytes);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Clean {ByteSize.Format(total)}?",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420, Padding = new Thickness(0, 0, 16, 0) },
            PrimaryButtonText = "Clean",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        (bool proceed, Decluttr.Core.Restore.RestorePointResult? restorePoint) = await RestorePointGate.EnsureAsync(XamlRoot, "Decluttr: before cleaning storage");
        if (proceed)
        {
            await ViewModel.CleanAsync(restorePoint);
        }
    }
}
