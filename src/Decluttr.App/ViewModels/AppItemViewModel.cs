using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Decluttr.Core.Formatting;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Sizing;
using Decluttr.Core.Uninstall;
using Microsoft.UI.Xaml.Media;

namespace Decluttr.App.ViewModels;

/// <summary>One row in the Apps list.</summary>
public sealed partial class AppItemViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private ImageSource? _icon;

    /// <summary>Why this item can't be removed, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProtected), nameof(ProtectionToolTip))]
    private ItemProtection? _protection;

    public bool IsProtected => Protection is not null;

    public string ProtectionToolTip => Protection is null
        ? string.Empty
        : "Protected: " + Protection.Reason + (Protection.Kind == ProtectionKind.User ? " Right-click to remove protection." : string.Empty);

    /// <summary>How it would be uninstalled, or why it can't be.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect), nameof(SelectToolTip))]
    private PlanResult? _uninstall;

    /// <summary>Ticked for uninstalling. Only possible when <see cref="CanSelect"/>.</summary>
    [ObservableProperty]
    private bool _isSelected;

    public bool CanSelect => Uninstall?.Plan is not null;

    public string SelectToolTip => Uninstall?.NotPossibleReason is string reason
        ? "Can't uninstall: " + reason + (MissingFolder is not null && !IsProtected ? " Right-click it to clean up what's left." : string.Empty)
        : "Select to uninstall";

    partial void OnUninstallChanged(PlanResult? value)
    {
        if (value?.Plan is null)
        {
            IsSelected = false;
        }
    }

    partial void OnIsSelectedChanged(bool value)
    {
        // Belt and braces: the checkbox is disabled too.
        if (value && !CanSelect)
        {
            IsSelected = false;
        }
    }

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

    /// <summary>The measured size, once known (may be an older measurement while re-measuring).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeBytes), nameof(SizeText), nameof(SizeToolTip), nameof(IsSizeSuspicious))]
    private ItemSize? _measured;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(SizeToolTip))]
    private bool _isMeasuring;

    /// <summary>The install folder the registry names, when it no longer exists.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(SizeToolTip), nameof(SelectToolTip))]
    private string? _missingFolder;

    /// <summary>A measurement worth showing: something was found, or everything could be read.</summary>
    private ItemSize? UsableMeasurement => Measured is { } m && (m.Bytes > 0 || !m.IsPartial) ? m : null;

    /// <summary>Size used for sorting: measured if possible, otherwise the installer's estimate.</summary>
    public long? SizeBytes => UsableMeasurement?.Bytes ?? Item.EstimatedSizeBytes;

    public string SizeText
    {
        get
        {
            if (UsableMeasurement is { } m)
            {
                return (m.IsPartial ? "≥ " : string.Empty) + ByteSize.Format(m.Bytes);
            }

            if (IsMeasuring)
            {
                return "Measuring…";
            }

            if (MissingFolder is not null)
            {
                return "Folder missing";
            }

            return Item.EstimatedSizeBytes is long estimate ? "≈ " + ByteSize.Format(estimate) : "—";
        }
    }

    /// <summary>
    /// The folder turned out far bigger than the installer said: it probably holds more than this
    /// app (e.g. a launcher whose folder also holds games).
    /// </summary>
    public bool IsSizeSuspicious => UsableMeasurement is { } m
        && Item.EstimatedSizeBytes is long estimate and > 0
        && m.Bytes > estimate * 10
        && m.Bytes - estimate > 1L << 30;

    public string SizeToolTip
    {
        get
        {
            if (UsableMeasurement is not { } m)
            {
                if (IsMeasuring)
                {
                    return "Measuring how much space this uses…";
                }

                if (MissingFolder is not null)
                {
                    return "Its install folder no longer exists:" + Environment.NewLine + MissingFolder + Environment.NewLine
                        + "It may already have been removed or moved, leaving this entry behind.";
                }

                string why = Measured is { IsPartial: true }
                    ? "Decluttr couldn't read its files."
                    : "Decluttr doesn't know where its files are, so it can't measure it.";
                return Item.EstimatedSizeBytes is null ? why : "Estimated by the app's installer. " + why;
            }

            var lines = new List<string>();
            if (m.Parts.Count > 1)
            {
                lines.AddRange(m.Parts.Select(p => $"{p.Label}: {ByteSize.Format(p.Bytes)}"));
            }

            lines.AddRange(m.Parts.Select(p => p.Path));

            if (m.Excluded.Count > 0)
            {
                lines.Add("Not counted (listed as separate items):");
                lines.AddRange(m.Excluded.Select(e => "  " + e));
            }

            if (m.IsPartial)
            {
                lines.Add("Some files couldn't be read, so the real size may be larger.");
            }

            if (IsSizeSuspicious)
            {
                lines.Add($"Much bigger than the installer said (≈ {ByteSize.Format(Item.EstimatedSizeBytes!.Value)}). "
                    + "This folder may also hold other things, such as games or downloads.");
            }

            lines.Add(IsMeasuring
                ? "Measuring again…"
                : "Measured " + m.MeasuredAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
            return string.Join(Environment.NewLine, lines);
        }
    }

    public bool HasIcon => Icon is not null;
}
