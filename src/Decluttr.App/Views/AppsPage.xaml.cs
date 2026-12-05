using Decluttr.App.ViewModels;
using Decluttr.Core.Protection;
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

        var toggle = new MenuFlyoutItem
        {
            Text = item.IsProtected ? "Remove protection" : "Protect",
            Icon = new FontIcon { Glyph = item.IsProtected ? "" : "" },
        };
        toggle.Click += (_, _) => ViewModel.ToggleProtection(item);
        menu.Items.Add(toggle);
        return menu;
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            ViewModel.SearchText = sender.Text;
        }
    }
}
