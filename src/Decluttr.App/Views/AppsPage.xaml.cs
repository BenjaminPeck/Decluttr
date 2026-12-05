using Decluttr.App.ViewModels;
using Decluttr.Core.Protection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    /// <summary>Builds the row's menu for the item it was opened on.</summary>
    private void RowMenu_Opening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        if ((menu.Target as FrameworkElement)?.DataContext is not AppItemViewModel item)
        {
            return;
        }

        if (item.Protection?.Kind == ProtectionKind.BuiltIn)
        {
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = "Always protected: " + item.Protection.Reason,
                Icon = new FontIcon { Glyph = "" },
                IsEnabled = false,
            });
            return;
        }

        var toggle = new MenuFlyoutItem
        {
            Text = item.IsProtected ? "Remove protection" : "Protect",
            Icon = new FontIcon { Glyph = item.IsProtected ? "" : "" },
        };
        toggle.Click += (_, _) => ViewModel.ToggleProtection(item);
        menu.Items.Add(toggle);
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            ViewModel.SearchText = sender.Text;
        }
    }
}
