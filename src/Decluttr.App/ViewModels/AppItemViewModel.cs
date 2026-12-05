using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Formatting;
using Decluttr.Core.Models;
using Microsoft.UI.Xaml.Media;

namespace Decluttr.App.ViewModels;

/// <summary>One row in the Apps list.</summary>
public sealed partial class AppItemViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private ImageSource? _icon;

    public AppItemViewModel(InstalledItem item)
    {
        Item = item;
    }

    public InstalledItem Item { get; }

    public string Name => Item.Name;

    /// <summary>"Publisher · Version", skipping whichever is missing.</summary>
    public string Subtitle => string.Join(" · ", new[] { Item.Publisher, Item.Version }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public bool HasSubtitle => Subtitle.Length > 0;

    public string Location => Item.InstallLocation ?? string.Empty;

    public bool HasLocation => Item.InstallLocation is not null;

    public string SourceLabel => Item.Source.DisplayName();

    public string InstallDateText => Item.InstallDate?.ToString("d MMM yyyy", CultureInfo.CurrentCulture) ?? "—";

    /// <summary>Size used for sorting. Measured sizes replace this in a later phase.</summary>
    public long? SizeBytes => Item.EstimatedSizeBytes;

    public string SizeText => SizeBytes is long bytes ? "≈ " + ByteSize.Format(bytes) : "—";

    public string SizeToolTip => SizeBytes is null
        ? "Size not known yet"
        : "Estimated by the app's installer. Decluttr will measure the real size.";

    public bool HasIcon => Icon is not null;
}
