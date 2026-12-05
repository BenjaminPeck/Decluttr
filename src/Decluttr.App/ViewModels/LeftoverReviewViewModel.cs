using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Decluttr.Core.Formatting;
using Decluttr.Core.History;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Models;
using Decluttr.Core.Restore;

namespace Decluttr.App.ViewModels;

/// <summary>One leftover on the review screen.</summary>
public sealed partial class LeftoverRowViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusGlyph), nameof(HasStatusGlyph), nameof(CanSelect))]
    private RemovalState? _result;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(CanSelect))]
    private bool _isWorking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultMessage))]
    private string? _resultMessage;

    public LeftoverRowViewModel(Leftover leftover)
    {
        Leftover = leftover;
        _isSelected = leftover.StartsTicked;
    }

    public Leftover Leftover { get; }

    /// <summary>Only removable items, and only before they've been dealt with.</summary>
    public bool CanSelect => Leftover.CanRemove && Result is null && !IsWorking;

    public string Path => Leftover.Path;

    public string Details => $"{Leftover.ItemName} · {Leftover.Reason}";

    public bool IsKept => Leftover.KeepReason is not null;

    public string KeepText => Leftover.KeepReason is string reason ? "Kept. " + reason : string.Empty;

    public string SelectToolTip => Leftover.KeepReason ?? "Tick to delete permanently";

    public string SizeText => Leftover.SizeBytes is long size ? ByteSize.Format(size) : string.Empty;

    public bool HasResultMessage => !string.IsNullOrEmpty(ResultMessage) && ResultMessage != "Deleted.";

    public string KindGlyph => Leftover.Kind switch
    {
        LeftoverKind.Folder => "",
        LeftoverKind.File => "",
        LeftoverKind.Shortcut => "",
        LeftoverKind.StorePackage => "",
        _ => "",
    };

    public string KindText => Leftover.Kind switch
    {
        LeftoverKind.Folder => "Folder",
        LeftoverKind.File => "File",
        LeftoverKind.Shortcut => "Shortcut",
        LeftoverKind.RegistryKey => "Registry key",
        LeftoverKind.UninstallEntry => "Installed apps entry",
        LeftoverKind.StorePackage => "Store package (removed through Windows)",
        _ => string.Empty,
    };

    public string StatusText => IsWorking
        ? "Deleting…"
        : Result switch
        {
            RemovalState.Deleted => "Deleted",
            RemovalState.PartlyDeleted => "Partly deleted",
            RemovalState.AlreadyGone => "Already gone",
            RemovalState.Finishing => "Windows is finishing",
            RemovalState.Kept => "Kept",
            RemovalState.Failed => "Failed",
            _ => Leftover.Confidence == LeftoverConfidence.High ? "Sure" : "Likely",
        };

    public string ConfidenceToolTip => Leftover.Confidence == LeftoverConfidence.High
        ? "Clearly this app's (its folder, its publisher's folder or a shortcut into it)."
        : "Only the name matches. Check the path before ticking it.";

    public string StatusGlyph => Result switch
    {
        RemovalState.Deleted or RemovalState.AlreadyGone => "",
        RemovalState.PartlyDeleted => "",
        RemovalState.Kept => "",
        RemovalState.Failed => "",
        RemovalState.Finishing => "",
        _ => string.Empty,
    };

    public bool HasStatusGlyph => Result is not null;
}

/// <summary>The leftovers review panel: find, review, then delete only what's ticked and confirmed.</summary>
public sealed partial class LeftoverReviewViewModel : ObservableObject
{
    private readonly LeftoverFinder _finder;
    private readonly LeftoverRemover _remover;
    private readonly HistoryStore _history;
    private CancellationTokenSource? _search;
    private IReadOnlyList<InstalledItem> _installed = [];

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsReviewing), nameof(CanClose), nameof(CanDelete))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsReviewing), nameof(CanClose), nameof(CanDelete))]
    private bool _isDeleting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsReviewing), nameof(CloseText), nameof(CanDelete))]
    private bool _isFinished;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private int _tickedCount;

    [ObservableProperty]
    private string _summary = string.Empty;

    public LeftoverReviewViewModel(LeftoverFinder finder, LeftoverRemover remover, HistoryStore history)
    {
        _history = history;
        _finder = finder;
        _remover = remover;
    }

    /// <summary>Raised when the panel closes; true if anything was deleted.</summary>
    public event EventHandler<bool>? Closed;

    public ObservableCollection<LeftoverRowViewModel> Rows { get; } = [];

    public string Title => IsSearching ? "Looking for leftovers…"
        : IsDeleting ? "Deleting…"
        : IsFinished ? "Clean-up finished"
        : "Review leftovers";

    public bool IsReviewing => !IsSearching && !IsDeleting && !IsFinished;

    public bool CanDelete => IsReviewing && TickedCount > 0;

    public bool CanClose => !IsDeleting;

    public string CloseText => IsFinished ? "Done" : "Cancel";

    /// <summary>Looks for leftovers of <paramref name="targets"/> (off the UI thread) and shows them.</summary>
    /// <param name="installed">Everything installed now, to spot what's shared.</param>
    public async Task OpenAsync(IReadOnlyList<LeftoverTarget> targets, IReadOnlyList<InstalledItem> installed)
    {
        if (IsDeleting)
        {
            return;
        }

        _search?.Cancel();
        _search = new CancellationTokenSource();
        CancellationToken token = _search.Token;
        _installed = installed;

        ClearRows();
        IsFinished = false;
        IsVisible = true;
        IsSearching = true;
        Summary = targets.Count == 1 ? $"Checking what {targets[0].Item.Name} left behind…" : $"Checking what {targets.Count} apps left behind…";

        try
        {
            IReadOnlyList<Leftover> found = await Task.Run(() => _finder.Find(targets, installed, token), token);
            foreach (Leftover leftover in found)
            {
                var row = new LeftoverRowViewModel(leftover);
                row.PropertyChanged += Row_PropertyChanged;
                Rows.Add(row);
            }

            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Summary = "Decluttr couldn't finish looking for leftovers. " + ex.Message;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsSearching = false;
            }
        }
    }

    /// <summary>The ticked rows, for the confirm dialog.</summary>
    public List<LeftoverRowViewModel> Ticked() => Rows.Where(r => r.IsSelected && r.CanSelect).ToList();

    /// <summary>Permanently deletes the ticked rows. Call only after the user has confirmed.</summary>
    /// <param name="restorePoint">The restore point made beforehand, or null if they're turned off.</param>
    public async Task DeleteTickedAsync(RestorePointResult? restorePoint)
    {
        List<LeftoverRowViewModel> ticked = Ticked();
        if (!IsReviewing || ticked.Count == 0)
        {
            return;
        }

        var byLeftover = ticked.ToDictionary(r => r.Leftover);
        List<Leftover> approved = ticked.Select(r => r.Leftover).ToList();
        IReadOnlyList<InstalledItem> installed = _installed;
        IsDeleting = true;

        // Created on the UI thread, so updates arrive on it.
        var progress = new Progress<RemovalUpdate>(update =>
        {
            if (byLeftover.TryGetValue(update.Leftover, out LeftoverRowViewModel? row))
            {
                row.IsWorking = update.State is null;
                row.Result = update.State;
                row.ResultMessage = update.Message;
            }
        });

        try
        {
            IReadOnlyList<RemovalResult> results = await _remover.RemoveAsync(approved, l => _finder.Recheck(l, installed, approved), progress);
            long freed = results.Sum(r => r.FreedBytes);
            int problems = results.Count(r => r.State is RemovalState.Failed or RemovalState.PartlyDeleted or RemovalState.Kept);
            AnythingDeleted = results.Any(r => r.State is RemovalState.Deleted or RemovalState.PartlyDeleted or RemovalState.Finishing);
            bool saved = _history.Append(HistoryEntry.FromRemoval(results, restorePoint, DateTimeOffset.Now));
            Summary = $"Freed {ByteSize.Format(freed)}."
                + (problems > 0 ? $" {problems} item(s) need a look." : string.Empty)
                + (saved ? " Details are in History and the log." : " Couldn't save this to History; details are in the log.");
        }
        catch (Exception ex)
        {
            Summary = "Deleting stopped unexpectedly. " + ex.Message;
        }
        finally
        {
            foreach (LeftoverRowViewModel row in ticked)
            {
                row.IsWorking = false;
            }

            IsDeleting = false;
            IsFinished = true;
        }
    }

    public bool AnythingDeleted { get; private set; }

    [RelayCommand]
    private void TickSure()
    {
        foreach (LeftoverRowViewModel row in Rows.Where(r => r.CanSelect))
        {
            row.IsSelected = row.Leftover.Confidence == LeftoverConfidence.High;
        }
    }

    [RelayCommand]
    private void Close()
    {
        if (IsDeleting)
        {
            return;
        }

        _search?.Cancel();
        bool deleted = AnythingDeleted;
        IsVisible = false;
        IsSearching = false;
        IsFinished = false;
        AnythingDeleted = false;
        ClearRows();
        Closed?.Invoke(this, deleted);
    }

    private void ClearRows()
    {
        foreach (LeftoverRowViewModel row in Rows)
        {
            row.PropertyChanged -= Row_PropertyChanged;
        }

        Rows.Clear();
        TickedCount = 0;
    }

    private void Row_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftoverRowViewModel.IsSelected) && IsReviewing)
        {
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        List<LeftoverRowViewModel> ticked = Ticked();
        TickedCount = ticked.Count;
        if (Rows.Count == 0)
        {
            Summary = "Nothing left behind was found.";
            return;
        }

        int kept = Rows.Count(r => r.IsKept);
        long size = ticked.Sum(r => r.Leftover.SizeBytes ?? 0);
        Summary = $"{Rows.Count} found · {ticked.Count} ticked" + (size > 0 ? $" ({ByteSize.Format(size)})" : string.Empty)
            + (kept > 0 ? $" · {kept} kept because they're shared or protected" : string.Empty)
            + ". Ticked items are deleted permanently.";
    }
}
