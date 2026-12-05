using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Decluttr.Core.Uninstall;
using Microsoft.UI.Xaml.Media;

namespace Decluttr.App.ViewModels;

/// <summary>One item in the running uninstall queue.</summary>
public sealed partial class QueueRowViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(Glyph), nameof(IsActive), nameof(IsFinished))]
    private QueueItemState _state = QueueItemState.Waiting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    private string? _message;

    public QueueRowViewModel(UninstallPlan plan, ImageSource? icon)
    {
        Plan = plan;
        Icon = icon;
    }

    public UninstallPlan Plan { get; }

    public ImageSource? Icon { get; }

    public string Name => Plan.Item.Name;

    /// <summary>Extra detail worth showing; a plain "Removed." just repeats the state.</summary>
    public bool HasMessage => !string.IsNullOrEmpty(Message) && Message != "Removed.";

    public bool IsActive => State is QueueItemState.Running or QueueItemState.Checking;

    public bool IsFinished => !IsActive;

    public string StateText => State switch
    {
        QueueItemState.Waiting => "Waiting",
        QueueItemState.Running => Plan.IsQuiet || Plan.Kind == UninstallKind.StorePackage ? "Uninstalling…" : "Uninstalling… (check for its window)",
        QueueItemState.Checking => "Checking it's gone…",
        QueueItemState.Removed => "Removed",
        QueueItemState.StillInstalled => "Still installed",
        QueueItemState.Failed => "Failed",
        QueueItemState.Skipped => "Skipped",
        _ => State.ToString(),
    };

    public string Glyph => State switch
    {
        QueueItemState.Removed => "\uE73E",
        QueueItemState.StillInstalled => "\uE7BA",
        QueueItemState.Failed => "\uEA39",
        QueueItemState.Skipped => "\uE711",
        _ => "\uE916",
    };
}

/// <summary>The uninstall queue panel on the Apps page.</summary>
public sealed partial class QueueViewModel : ObservableObject
{
    private readonly UninstallQueue _queue;
    private CancellationTokenSource? _stop;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsFinished))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _stopRequested;

    [ObservableProperty]
    private string _summary = string.Empty;

    public QueueViewModel(UninstallQueue queue)
    {
        _queue = queue;
    }

    /// <summary>Raised when the user closes the finished queue, so the list can be scanned again.</summary>
    public event EventHandler? Closed;

    public ObservableCollection<QueueRowViewModel> Rows { get; } = [];

    public string Title => IsRunning ? "Uninstalling" : "Uninstall finished";

    public bool IsFinished => !IsRunning;

    /// <summary>The queue has finished and removed something, so there may be leftovers to review.</summary>
    [ObservableProperty]
    private bool _canReviewLeftovers;

    /// <summary>Items the queue confirmed were removed.</summary>
    public List<Decluttr.Core.Models.InstalledItem> RemovedItems() =>
        Rows.Where(r => r.State == QueueItemState.Removed).Select(r => r.Plan.Item).ToList();

    public async Task<IReadOnlyList<QueueResult>> RunAsync(IReadOnlyList<QueueRowViewModel> rows)
    {
        Rows.Clear();
        foreach (QueueRowViewModel row in rows)
        {
            Rows.Add(row);
        }

        var byId = rows.ToDictionary(r => r.Plan.Item.Id, StringComparer.Ordinal);
        _stop = new CancellationTokenSource();
        StopRequested = false;
        CanReviewLeftovers = false;
        IsVisible = true;
        IsRunning = true;
        UpdateSummary();

        // Created on the UI thread, so updates arrive on it.
        var progress = new Progress<QueueUpdate>(update =>
        {
            if (byId.TryGetValue(update.ItemId, out QueueRowViewModel? row))
            {
                row.State = update.State;
                row.Message = update.Message;
                UpdateSummary();
            }
        });

        try
        {
            return await _queue.RunAsync(rows.Select(r => r.Plan).ToList(), progress, _stop.Token);
        }
        finally
        {
            IsRunning = false;
            CanReviewLeftovers = Rows.Any(r => r.State == QueueItemState.Removed);
            UpdateSummary();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        StopRequested = true;
        _stop?.Cancel();
        UpdateSummary();
    }

    private bool CanStop() => IsRunning && !StopRequested;

    [RelayCommand]
    private void Close()
    {
        if (IsRunning)
        {
            return;
        }

        IsVisible = false;
        Rows.Clear();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSummary()
    {
        int done = Rows.Count(r => r.State is not (QueueItemState.Waiting or QueueItemState.Running or QueueItemState.Checking));
        int removed = Rows.Count(r => r.State == QueueItemState.Removed);
        int problems = Rows.Count(r => r.State is QueueItemState.Failed or QueueItemState.StillInstalled);

        if (IsRunning)
        {
            Summary = $"{done} of {Rows.Count} done"
                + (StopRequested ? " · Stopping after the current one" : string.Empty)
                + ". Uninstallers can't be interrupted safely, so the current one always finishes.";
            return;
        }

        Summary = $"{removed} of {Rows.Count} removed"
            + (problems > 0 ? $" · {problems} need attention" : string.Empty)
            + (removed > 0 ? ". Review leftovers to clear out what they left behind." : ".") + " Details are in the log.";
    }
}
