using Decluttr.App.Services;
using Decluttr.App.ViewModels;
using Decluttr.Core.Formatting;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Protection;
using Decluttr.Core.Uninstall;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Decluttr.App.Views;

public sealed partial class AppsPage : Page
{
    public AppsPage()
    {
        ViewModel = App.Current.AppsViewModel;
        InitializeComponent();
    }

    public AppsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // The search can be set from elsewhere (e.g. a biggest app on Home), so show it.
        SearchBox.Text = ViewModel.SearchText;
        await ViewModel.EnsureLoadedAsync();
    }

    /// <summary>
    /// Right-click (or Shift+F10 / the menu key) on a row. The menu is built before it's shown:
    /// items added while a flyout is opening aren't laid out, which leaves an empty menu.
    /// </summary>
    private void Row_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppItemViewModel item)
        {
            return;
        }

        MenuFlyout menu = BuildRowMenu(item);
        var options = new FlyoutShowOptions();
        if (args.TryGetPosition(sender, out Windows.Foundation.Point point))
        {
            options.Position = point;
        }

        menu.ShowAt(sender, options);
        args.Handled = true;
    }

    private MenuFlyout BuildRowMenu(AppItemViewModel item)
    {
        var menu = new MenuFlyout();

        if (item.Protection?.Kind == ProtectionKind.BuiltIn)
        {
            // Menu items don't wrap: keep just the first sentence; the shield's tooltip has the rest.
            string reason = item.Protection.Reason;
            int stop = reason.IndexOf(". ", StringComparison.Ordinal);
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = "Always protected: " + (stop > 0 ? reason[..(stop + 1)] : reason),
                Icon = new FontIcon { Glyph = "" },
                IsEnabled = false,
            });
            return menu;
        }

        if (ViewModel.LeftoverSearchFor(item) is LeftoverSearch search)
        {
            var clean = new MenuFlyoutItem
            {
                Text = search == LeftoverSearch.PathProgram ? "Remove…" : "Clean up leftovers…",
                Icon = new FontIcon { Glyph = "\uE74D" },
                IsEnabled = !ViewModel.IsPanelOpen,
            };
            clean.Click += async (_, _) => await ViewModel.ReviewLeftoversForAsync(item);
            menu.Items.Add(clean);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var toggle = new MenuFlyoutItem
        {
            Text = item.IsProtected ? "Remove protection" : "Protect",
            Icon = new FontIcon { Glyph = item.IsProtected ? "" : "" },
        };
        toggle.Click += (_, _) => ViewModel.ToggleProtection(item);
        menu.Items.Add(toggle);
        return menu;
    }

    /// <summary>
    /// Shows exactly what will run for each ticked item and only starts if the user presses
    /// Uninstall. Cancel is the default button, so Enter doesn't start anything.
    /// </summary>
    private async void UninstallSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Queue.IsRunning)
        {
            return;
        }

        (List<QueueRowViewModel> rows, List<string> dropped) = ViewModel.PrepareUninstall();
        if (rows.Count == 0)
        {
            await ShowMessageAsync("Nothing to uninstall", dropped.Count > 0
                ? "None of the selected items can be uninstalled now:\n" + string.Join("\n", dropped)
                : "Select one or more apps first.");
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = rows.Count == 1 ? $"Uninstall {rows[0].Name}?" : $"Uninstall {rows.Count} items?",
            Content = BuildConfirmContent(rows, dropped),
            PrimaryButtonText = rows.Count == 1 ? "Uninstall" : $"Uninstall {rows.Count}",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        string names = string.Join(", ", rows.Select(r => r.Name));
        (bool proceed, Decluttr.Core.Restore.RestorePointResult? restorePoint) = await RestorePointGate.EnsureAsync(XamlRoot, "Decluttr: before uninstalling " + names);
        if (proceed)
        {
            await ViewModel.UninstallAsync(rows, restorePoint);
        }
    }

    private UIElement BuildConfirmContent(List<QueueRowViewModel> rows, List<string> dropped)
    {
        var panel = new StackPanel { Spacing = 12 };
        var secondary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Each uninstaller runs one at a time. Some open their own window and may ask you questions. "
                + (App.Current.Settings.CreateRestorePointBeforeRemoval
                    ? "A restore point is made first."
                    : "Restore points are turned off in Settings, so none is made."),
        });

        var selected = ViewModel.SelectedItems().ToDictionary(v => v.Item.Id, StringComparer.Ordinal);
        foreach (QueueRowViewModel row in rows)
        {
            UninstallPlan plan = row.Plan;
            AppItemViewModel? vm = selected.GetValueOrDefault(plan.Item.Id);
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(new TextBlock
            {
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                Text = plan.Item.Name + (vm?.SizeBytes is long size ? $" · {vm.SizeText}" : string.Empty),
            });
            item.Children.Add(new TextBlock { Style = caption, Foreground = secondary, TextWrapping = TextWrapping.Wrap, Text = plan.Description });
            if (plan.Warning is string warning)
            {
                item.Children.Add(new TextBlock
                {
                    Style = caption,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
                    TextWrapping = TextWrapping.Wrap,
                    Text = warning,
                });
            }
            item.Children.Add(new TextBlock
            {
                Style = caption,
                Foreground = secondary,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                Text = plan.DisplayCommand,
            });
            if (plan.EdgeTargets is { } edge)
            {
                item.Children.Add(new TextBlock
                {
                    Style = caption,
                    Margin = new Thickness(0, 6, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    Text = "If Edge's uninstaller refuses, Decluttr removes exactly these itself:",
                });
                item.Children.Add(new TextBlock
                {
                    Style = caption,
                    Foreground = secondary,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                    IsTextSelectionEnabled = true,
                    TextWrapping = TextWrapping.Wrap,
                    Text = string.Join("\n", edge.Describe()),
                });
            }

            panel.Children.Add(item);
        }

        if (dropped.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
                TextWrapping = TextWrapping.Wrap,
                Text = "Left out, because they can't be uninstalled now:\n" + string.Join("\n", dropped),
            });
        }

        return new ScrollViewer { Content = panel, MaxHeight = 420, Padding = new Thickness(0, 0, 16, 0) };
    }

    private async void ReviewLeftovers_Click(object sender, RoutedEventArgs e) => await ViewModel.ReviewLeftoversAfterQueueAsync();

    /// <summary>
    /// Lists every ticked path and says plainly that deletion is permanent. Cancel is the default
    /// button, so Enter deletes nothing.
    /// </summary>
    private async void DeleteLeftovers_Click(object sender, RoutedEventArgs e)
    {
        List<LeftoverRowViewModel> ticked = ViewModel.Leftovers.Ticked();
        if (ticked.Count == 0 || !ViewModel.Leftovers.IsReviewing)
        {
            return;
        }

        long size = ticked.Sum(r => r.Leftover.SizeBytes ?? 0);
        bool hasKeys = ticked.Any(r => r.Leftover.Registry is not null);
        var secondary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "These are deleted permanently, not moved to the Recycle Bin. This can't be undone."
                + (hasKeys ? " Registry keys are backed up to .reg files first." : string.Empty)
                + " Links inside folders are left alone."
                + (App.Current.Settings.CreateRestorePointBeforeRemoval
                    ? " A restore point is made first, but System Restore can't bring back files in AppData or your user folder."
                    : string.Empty),
        });

        foreach (LeftoverRowViewModel row in ticked)
        {
            var item = new StackPanel { Spacing = 1 };
            item.Children.Add(new TextBlock
            {
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                Text = row.Path,
            });
            item.Children.Add(new TextBlock
            {
                Style = caption,
                Foreground = secondary,
                TextWrapping = TextWrapping.Wrap,
                Text = row.KindText + (row.SizeText.Length > 0 ? " · " + row.SizeText : string.Empty) + " · " + row.Details,
            });
            panel.Children.Add(item);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Permanently delete {ticked.Count} item{(ticked.Count == 1 ? string.Empty : "s")}" + (size > 0 ? $" ({ByteSize.Format(size)})?" : "?"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 420, Padding = new Thickness(0, 0, 16, 0) },
            PrimaryButtonText = "Delete permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        string apps = string.Join(", ", ticked.Select(r => r.Leftover.ItemName).Distinct(StringComparer.OrdinalIgnoreCase));
        (bool proceed, Decluttr.Core.Restore.RestorePointResult? restorePoint) = await RestorePointGate.EnsureAsync(XamlRoot, "Decluttr: before deleting leftovers of " + apps);
        if (proceed)
        {
            await ViewModel.Leftovers.DeleteTickedAsync(restorePoint);
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SearchBox.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            ViewModel.SearchText = sender.Text;
        }
    }
}
