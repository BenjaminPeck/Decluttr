using Decluttr.Core.Restore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Decluttr.App.Services;

/// <summary>
/// Runs before every removal. When the setting is on, makes a restore point and, if that fails,
/// asks whether to continue without one (Cancel is the default).
/// </summary>
public static class RestorePointGate
{
    /// <returns>
    /// Whether to go ahead, and the restore point result (null when the setting is off).
    /// </returns>
    public static async Task<(bool Proceed, RestorePointResult? Result)> EnsureAsync(XamlRoot root, string description)
    {
        App app = App.Current;
        if (!app.Settings.CreateRestorePointBeforeRemoval)
        {
            app.Log.Write("restore", "Skipped: restore points are turned off in Settings.");
            return (true, null);
        }

        var progress = new ContentDialog
        {
            XamlRoot = root,
            Title = "Creating a restore point…",
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new ProgressBar { IsIndeterminate = true },
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = "This can take a minute. Nothing is removed until it's done.",
                    },
                },
            },
        };

        Task<ContentDialogResult> showing = progress.ShowAsync().AsTask();
        RestorePointResult result;
        try
        {
            result = await app.RestorePoints.CreateAsync(description);
        }
        finally
        {
            progress.Hide();
            await showing;
        }

        if (result.IsCovered)
        {
            return (true, result);
        }

        var ask = new ContentDialog
        {
            XamlRoot = root,
            Title = "No restore point was made",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = result.Message + "\n\nIf you continue, you won't be able to undo this with System Restore.",
            },
            PrimaryButtonText = "Continue without a restore point",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        bool proceed = await ask.ShowAsync() == ContentDialogResult.Primary;
        app.Log.Write("restore", proceed ? "You chose to continue without a restore point." : "You cancelled because there was no restore point.");
        return (proceed, result);
    }

}
