using Decluttr.Core.Logging;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Uninstall;

/// <summary>Runs one plan. Returns the exit code (0 for a Store removal that worked).</summary>
public interface IUninstallExecutor
{
    Task<int> RunAsync(UninstallPlan plan);
}

/// <summary>Says whether an item is still installed, by scanning its source again.</summary>
public interface IInstallChecker
{
    Task<bool> IsStillInstalledAsync(InstalledItem item, CancellationToken cancellationToken);
}

public enum QueueItemState
{
    Waiting,
    Running,
    Checking,
    Removed,
    StillInstalled,
    Failed,

    /// <summary>Not started because the queue was stopped.</summary>
    Skipped,
}

public sealed record QueueUpdate(string ItemId, QueueItemState State, string? Message = null);

public sealed record QueueResult(InstalledItem Item, QueueItemState State, string Message, int? ExitCode);

/// <summary>
/// Removes items one at a time (uninstallers clash when run together). A failure is recorded and
/// the queue moves on. Stopping takes effect between items: a running uninstaller is never
/// interrupted, because killing one half-way can leave an app half-removed.
/// After each uninstaller finishes, the item's source is scanned again to check it's really gone.
/// </summary>
public sealed class UninstallQueue
{
    // Windows Installer and common uninstaller exit codes.
    private const int ErrorSuccessRebootRequired = 3010;
    private const int ErrorSuccessRebootInitiated = 1641;
    private const int ErrorInstallUserExit = 1602;
    private const int ErrorUnknownProduct = 1605;

    // Edge's setup.exe: uninstalling isn't allowed for this Windows region.
    private const int EdgeUninstallNotAllowed = 93;

    private readonly IUninstallExecutor _executor;
    private readonly IInstallChecker _checker;
    private readonly ProtectionService _protection;
    private readonly ActionLog _log;
    private readonly Func<TimeSpan, Task> _delay;

    public UninstallQueue(IUninstallExecutor executor, IInstallChecker checker, ProtectionService protection, ActionLog log, Func<TimeSpan, Task>? delay = null)
    {
        _executor = executor;
        _checker = checker;
        _protection = protection;
        _log = log;
        _delay = delay ?? (t => Task.Delay(t));
    }

    /// <param name="stop">Stops the queue before the next item. Never interrupts the running one.</param>
    public async Task<IReadOnlyList<QueueResult>> RunAsync(IReadOnlyList<UninstallPlan> plans, IProgress<QueueUpdate>? progress, CancellationToken stop)
    {
        var results = new List<QueueResult>();
        _log.Write("uninstall", $"Queue started with {plans.Count} item(s).");

        foreach (UninstallPlan plan in plans)
        {
            progress?.Report(new QueueUpdate(plan.Item.Id, QueueItemState.Waiting));
        }

        foreach (UninstallPlan plan in plans)
        {
            QueueResult result = stop.IsCancellationRequested
                ? new QueueResult(plan.Item, QueueItemState.Skipped, "Not started: you stopped the queue.", null)
                : await RunOneAsync(plan, progress).ConfigureAwait(false);

            results.Add(result);
            progress?.Report(new QueueUpdate(plan.Item.Id, result.State, result.Message));
            _log.Write("uninstall", $"{result.State}: {Describe(plan.Item)}. {result.Message}"
                + (result.ExitCode is int code ? $" (exit code {code})" : string.Empty));
        }

        _log.Write("uninstall", "Queue finished: " + string.Join(", ", results.GroupBy(r => r.State).Select(g => $"{g.Count()} {g.Key}")));
        return results;
    }

    private async Task<QueueResult> RunOneAsync(UninstallPlan plan, IProgress<QueueUpdate>? progress)
    {
        InstalledItem item = plan.Item;

        // Checked again here, in case the list changed after the plan was made.
        if (_protection.Check(item) is { } protection)
        {
            return new QueueResult(item, QueueItemState.Failed, "Protected: " + protection.Reason, null);
        }

        progress?.Report(new QueueUpdate(item.Id, QueueItemState.Running));
        _log.Write("uninstall", $"Starting: {Describe(item)} via {plan.DisplayCommand}");

        int exitCode;
        try
        {
            exitCode = await _executor.RunAsync(plan).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new QueueResult(item, QueueItemState.Failed, "Couldn't run the uninstaller: " + ex.Message, null);
        }

        progress?.Report(new QueueUpdate(item.Id, QueueItemState.Checking));
        bool stillInstalled;
        try
        {
            stillInstalled = await StillInstalledAfterSettlingAsync(item).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new QueueResult(item, QueueItemState.Failed, "The uninstaller finished, but Decluttr couldn't check the result: " + ex.Message, exitCode);
        }

        if (!stillInstalled)
        {
            string message = exitCode is ErrorSuccessRebootRequired or ErrorSuccessRebootInitiated
                ? "Removed. Restart Windows to finish."
                : "Removed.";
            return new QueueResult(item, QueueItemState.Removed, message, exitCode);
        }

        bool isEdge = item.Name.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase);
        string why = exitCode switch
        {
            EdgeUninstallNotAllowed when isEdge =>
                "Edge still refused (code 93), even with the region unlocked. This Edge version checks something else; your region has been put back.",
            ErrorInstallUserExit => "The uninstaller was cancelled.",
            ErrorUnknownProduct => "Windows Installer doesn't recognise it any more, but it's still listed.",
            ErrorSuccessRebootRequired or ErrorSuccessRebootInitiated => "Restart Windows, then check again.",
            0 => "The uninstaller finished, but it's still installed. It may have been cancelled, or still be finishing in another window.",
            _ => "The uninstaller reported an error.",
        };
        return new QueueResult(item, QueueItemState.StillInstalled, why, exitCode);
    }

    /// <summary>Some uninstallers remove their registration a moment after exiting, so check a few times.</summary>
    private async Task<bool> StillInstalledAfterSettlingAsync(InstalledItem item)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (!await _checker.IsStillInstalledAsync(item, CancellationToken.None).ConfigureAwait(false))
            {
                return false;
            }

            if (attempt == 2)
            {
                return true;
            }

            await _delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    private static string Describe(InstalledItem item) => $"{item.Name} [{item.Source.DisplayName()}] ({item.Id})";
}

/// <summary>Checks by running the item's own scanner again and looking for the same id.</summary>
public sealed class ScannerInstallChecker : IInstallChecker
{
    private readonly IReadOnlyDictionary<InstallSource, IAppScanner> _scanners;

    public ScannerInstallChecker(IReadOnlyDictionary<InstallSource, IAppScanner> scanners)
    {
        _scanners = scanners;
    }

    public async Task<bool> IsStillInstalledAsync(InstalledItem item, CancellationToken cancellationToken)
    {
        if (!_scanners.TryGetValue(item.Source, out IAppScanner? scanner))
        {
            throw new InvalidOperationException($"No way to check {item.Source.DisplayName()} items.");
        }

        IReadOnlyList<InstalledItem> found = await scanner.ScanAsync(cancellationToken).ConfigureAwait(false);

        // Store apps are removed for every account, so any listing (yours, provisioned or another
        // account's) means it's still there.
        return found.Any(i => i.Id == item.Id);
    }
}

/// <summary>Runs plans for real: programs in a job object, Store packages through Windows' package manager.</summary>
public sealed class UninstallExecutor : IUninstallExecutor
{
    private const int ErrorSuccessRebootRequired = 3010;

    // Edge's setup.exe: uninstalling isn't allowed for this device's region.
    private const int EdgeRefused = 93;

    private readonly IStorePackageRemoval _store;
    private readonly EdgeUnlock? _edge;
    private readonly EdgeDirectRemoval? _edgeDirect;

    public UninstallExecutor(IStorePackageRemoval store, EdgeUnlock? edge = null, EdgeDirectRemoval? edgeDirect = null)
    {
        _store = store;
        _edge = edge;
        _edgeDirect = edgeDirect;
    }

    public async Task<int> RunAsync(UninstallPlan plan)
    {
        if (plan.Kind == UninstallKind.StorePackage)
        {
            await _store.RemoveEverywhereAsync(plan.PackageFullName!, plan.PackageFamilyName!).ConfigureAwait(false);
            return 0;
        }

        if (plan.Kind == UninstallKind.EdgeUnlocked)
        {
            if (_edge is null)
            {
                throw new InvalidOperationException("Removing Edge isn't available here.");
            }

            int code = await _edge.RunUnlockedAsync(
                () => JobProcess.RunAndWaitForTreeAsync(plan.Program!, plan.Arguments, plan.IsQuiet)).ConfigureAwait(false);
            if (code != EdgeRefused || plan.EdgeTargets is null || _edgeDirect is null)
            {
                return code;
            }

            // Edge's uninstaller refused: remove exactly what the confirmation listed.
            EdgeRemovalResult removed = await _edgeDirect.RemoveAsync(plan.EdgeTargets).ConfigureAwait(false);
            if (removed.Problems.Count > 0)
            {
                throw new InvalidOperationException("Edge's uninstaller refused, and removing it directly didn't fully work. " + string.Join(" ", removed.Problems));
            }

            _edge.BlockReinstall();
            return removed.RestartNeeded ? ErrorSuccessRebootRequired : 0;
        }

        return await JobProcess.RunAndWaitForTreeAsync(plan.Program!, plan.Arguments, plan.IsQuiet).ConfigureAwait(false);
    }
}
