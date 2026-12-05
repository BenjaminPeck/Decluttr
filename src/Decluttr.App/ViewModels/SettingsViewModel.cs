using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Settings;

namespace Decluttr.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly App _app;

    [ObservableProperty]
    private int _themeIndex;

    [ObservableProperty]
    private bool _createRestorePoint;

    public SettingsViewModel(App app)
    {
        _app = app;
        _themeIndex = (int)app.Settings.Theme;
        _createRestorePoint = app.Settings.CreateRestorePointBeforeRemoval;
    }

    /// <summary>Theme choices, in the same order as <see cref="AppTheme"/>.</summary>
    public IReadOnlyList<string> ThemeOptions { get; } = ["Use system setting", "Light", "Dark"];

    public string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "unknown";

    public string LogsFolder => _app.Paths.LogsDirectory;

    partial void OnThemeIndexChanged(int value)
    {
        if (!Enum.IsDefined(typeof(AppTheme), value))
        {
            return;
        }

        var theme = (AppTheme)value;
        _app.Theme.Apply(theme);
        _app.UpdateSettings(_app.Settings with { Theme = theme });
    }

    partial void OnCreateRestorePointChanged(bool value)
    {
        _app.UpdateSettings(_app.Settings with { CreateRestorePointBeforeRemoval = value });
    }
}
