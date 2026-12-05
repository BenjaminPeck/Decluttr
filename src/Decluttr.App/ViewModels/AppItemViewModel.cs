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

    public InstalledItem Item { get; private set; }

    /// <summary>Replaces the item when a later scan adds detail (e.g. a winget ID), keeping the loaded icon.</summary>
    public void Update(InstalledItem item)
    {
        if (ReferenceEquals(item, Item) || item == Item)
        {
            return;
        }

        Item = item;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>"winget: Vendor.App" style lines for package managers that also track this item.</summary>
    public string ManagedByText => Item.AlsoManagedBy.Count == 0
        ? string.Empty
        : "Also managed by " + string.Join(", ", Item.AlsoManagedBy.Select(p => $"{p.Manager.DisplayName()} ({p.PackageId})"));

    public bool HasManagedBy => Item.AlsoManagedBy.Count > 0;

    public string Name => Item.Name;

    /// <summary>"Publisher · Version", skipping whichever is missing.</summary>
    public string Subtitle => string.Join(" · ", new[] { Item.Publisher, Item.Version }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public bool HasSubtitle => Subtitle.Length > 0;

    /// <summary>Install folder or file; for packages without one, the tool that manages them ("via …\python.exe").</summary>
    public string Location => Item.InstallLocation
        ?? Item.ExecutablePath
        ?? (Item.Package?.ToolPath is string tool ? "via " + tool : string.Empty);

    public bool HasLocation => Location.Length > 0;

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
