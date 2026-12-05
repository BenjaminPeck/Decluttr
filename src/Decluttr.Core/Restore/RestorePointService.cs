using System.Globalization;
using Decluttr.Core.Logging;

namespace Decluttr.Core.Restore;

public sealed record RestorePointInfo(uint SequenceNumber, string Description, DateTimeOffset CreatedAt);

/// <summary>Windows System Restore, behind an interface so the decisions around it can be tested.</summary>
public interface ISystemRestore
{
    /// <summary>The existing restore points. Throws if they can't be read.</summary>
    IReadOnlyList<RestorePointInfo> List();

    /// <summary>Asks Windows for a new restore point. Returns Windows' result code (0 means it accepted the request).</summary>
    uint Create(string description);
}

public enum RestorePointOutcome
{
    /// <summary>A new restore point was made.</summary>
    Created,

    /// <summary>
    /// Windows skipped it because it made one in the last 24 hours (its normal limit); that one is
    /// recent enough to undo this change.
    /// </summary>
    CoveredByRecent,

    /// <summary>System Protection is turned off.</summary>
    Disabled,

    Failed,
}

public sealed record RestorePointResult(RestorePointOutcome Outcome, string Message, RestorePointInfo? Point)
{
    /// <summary>There's a restore point to go back to.</summary>
    public bool IsCovered => Outcome is RestorePointOutcome.Created or RestorePointOutcome.CoveredByRecent;
}

/// <summary>
/// Makes a restore point and checks it really exists: Windows reports success even when it
/// silently skips a point because one was made in the last 24 hours, so the list is compared
/// before and after. Never changes Windows' settings.
/// </summary>
public sealed class RestorePointService
{
    // Windows' default: at most one restore point per 24 hours.
    private static readonly TimeSpan RecentWindow = TimeSpan.FromHours(24);

    // ERROR_SERVICE_DISABLED, plain and as an HRESULT.
    private static readonly HashSet<uint> DisabledCodes = [1058, 0x80070422];

    private readonly ISystemRestore _system;
    private readonly ActionLog _log;
    private readonly Func<DateTimeOffset> _now;

    public RestorePointService(ISystemRestore system, ActionLog log, Func<DateTimeOffset>? now = null)
    {
        _system = system;
        _log = log;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>Runs off the calling thread; it can take a minute.</summary>
    public Task<RestorePointResult> CreateAsync(string description) => Task.Run(() => Create(description));

    public RestorePointResult Create(string description)
    {
        _log.Write("restore", $"Creating a restore point: {description}");
        RestorePointResult result = Decide(description);
        _log.Write("restore", $"{result.Outcome}: {result.Message}");
        return result;
    }

    private RestorePointResult Decide(string description)
    {
        IReadOnlyList<RestorePointInfo> before;
        try
        {
            before = _system.List();
        }
        catch (Exception ex)
        {
            before = [];
            _log.Write("restore", "Couldn't list restore points before creating one: " + ex.Message);
        }

        uint code;
        try
        {
            code = _system.Create(description);
        }
        catch (Exception ex)
        {
            return new RestorePointResult(RestorePointOutcome.Failed, "Windows couldn't create a restore point. " + Sentence(ex.Message), null);
        }

        IReadOnlyList<RestorePointInfo> after;
        try
        {
            after = _system.List();
        }
        catch (Exception ex)
        {
            return new RestorePointResult(RestorePointOutcome.Failed, "Decluttr couldn't check whether a restore point was made. " + Sentence(ex.Message), null);
        }

        var known = before.Select(p => p.SequenceNumber).ToHashSet();
        if (after.Where(p => !known.Contains(p.SequenceNumber)).MaxBy(p => p.SequenceNumber) is { } created)
        {
            return new RestorePointResult(RestorePointOutcome.Created, $"Restore point created at {Time(created)}.", created);
        }

        if (DisabledCodes.Contains(code))
        {
            return new RestorePointResult(RestorePointOutcome.Disabled,
                "System Protection is turned off for drive C:, so Windows can't make restore points. "
                + "You can turn it on in Settings › System › About › System protection.", null);
        }

        DateTimeOffset now = _now();
        if (after.Where(p => p.CreatedAt <= now && now - p.CreatedAt <= RecentWindow).MaxBy(p => p.CreatedAt) is { } recent)
        {
            return new RestorePointResult(RestorePointOutcome.CoveredByRecent,
                $"Windows makes at most one restore point a day, so it used the one from {Time(recent)}.", recent);
        }

        return new RestorePointResult(RestorePointOutcome.Failed,
            code == 0
                ? "Windows accepted the request but no restore point appeared."
                : $"Windows couldn't create a restore point (code 0x{code:X8}).",
            null);
    }

    /// <summary>Trims an error message and makes sure it ends like a sentence.</summary>
    private static string Sentence(string message)
    {
        string trimmed = message.Trim();
        return trimmed.Length == 0 || ".!?".Contains(trimmed[^1]) ? trimmed : trimmed + ".";
    }

    private static string Time(RestorePointInfo point) =>
        point.CreatedAt.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture);
}
