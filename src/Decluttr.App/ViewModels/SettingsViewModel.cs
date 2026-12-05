using System.Globalization;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Settings;

namespace Decluttr.App.ViewModels;

/// <summary>One row in Settings' protected items list.</summary>
public sealed record ProtectedEntryViewModel(ProtectedEntry Entry)
{
    public string Name => Entry.Name;

    public string Details => Entry.Source.DisplayName()
        + (Entry.AddedAt == default ? string.Empty : " · Protected " + Entry.AddedAt.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture));
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly App _app;

    [ObservableProperty]
    private int _themeIndex;

    [ObservableProperty]
    private bool _createRestorePoint;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProtectedSummary))]
    private IReadOnlyList<ProtectedEntryViewModel> _protectedItems = [];

    [ObservableProperty]
    private string? _protectionError;

    public SettingsViewModel(App app)
    {
        _app = app;
        _themeIndex = (int)app.Settings.Theme;
        _createRestorePoint = app.Settings.CreateRestorePointBeforeRemoval;
        LoadProtectedItems();
        if (app.Protection.UserList.LoadFailed)
        {
            _protectionError = "The saved protected list couldn't be read, so it's empty for now. "
                + "The old file will be kept as protected.json.damaged next time you change the list.";
        }
    }

    /// <summary>Theme choices, in the same order as <see cref="AppTheme"/>.</summary>
    public IReadOnlyList<string> ThemeOptions { get; } = ["Use system setting", "Light", "Dark"];

    public string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "unknown";

    public string LogsFolder => _app.Paths.LogsDirectory;

    public string DataFolder => _app.Paths.DataRoot;

    public string ProtectedSummary => ProtectedItems.Count switch
    {
        0 => "Nothing yet. Right-click an item on the Apps page and choose Protect.",
        1 => "1 item you protected. Decluttr won't offer to remove it.",
        int n => $"{n} items you protected. Decluttr won't offer to remove them.",
    };

    public void RemoveProtection(ProtectedEntryViewModel item)
    {
        try
        {
            _app.Protection.UserList.Remove(item.Entry.ItemId);
            _app.Log.Write("protection", $"Removed protection: {item.Entry.Name} ({item.Entry.ItemId})");
            ProtectionError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ProtectionError = "Decluttr couldn't save the protected list. " + ex.Message;
        }

        LoadProtectedItems();
    }

    private void LoadProtectedItems() =>
        ProtectedItems = _app.Protection.UserList.Entries.Select(e => new ProtectedEntryViewModel(e)).ToList();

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
