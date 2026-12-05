using Decluttr.Core.Settings;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace Decluttr.App.Services;

/// <summary>
/// Applies the user's theme choice (System / Light / Dark) to the window content
/// and to the title bar caption buttons, which Windows draws itself.
/// </summary>
public sealed class ThemeService
{
    private Window? _window;

    public AppTheme CurrentTheme { get; private set; } = AppTheme.System;

    public void Attach(Window window, AppTheme theme)
    {
        _window = window;
        if (window.Content is FrameworkElement root)
        {
            // Caption buttons must follow the *actual* theme, which changes with Windows when set to System.
            root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        }

        Apply(theme);
    }

    public void Apply(AppTheme theme)
    {
        CurrentTheme = theme;
        if (_window?.Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                AppTheme.Light => ElementTheme.Light,
                AppTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        UpdateCaptionButtons();
    }

    private void UpdateCaptionButtons()
    {
        if (_window?.Content is not FrameworkElement root || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        bool dark = root.ActualTheme == ElementTheme.Dark;
        AppWindowTitleBar titleBar = _window.AppWindow.TitleBar;

        Color foreground = dark ? Colors.White : Colors.Black;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = dark ? Color.FromArgb(0xFF, 0x80, 0x80, 0x80) : Color.FromArgb(0xFF, 0x90, 0x90, 0x90);

        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonHoverBackgroundColor = dark ? Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
        titleBar.ButtonPressedBackgroundColor = dark ? Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0A, 0x00, 0x00, 0x00);
    }
}
