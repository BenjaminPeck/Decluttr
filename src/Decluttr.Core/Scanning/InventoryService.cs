using System.Text.RegularExpressions;
using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning;

public sealed record ScanFailure(string Scanner, string Message);

/// <summary>The inventory so far: items, which scanners are still running, and which failed.</summary>
public sealed record InventorySnapshot(
    IReadOnlyList<InstalledItem> Items,
    IReadOnlyList<string> Pending,
    IReadOnlyList<ScanFailure> Failures,
    bool IsComplete);

/// <summary>
/// Runs every scanner in parallel and merges the results into one list, reporting a snapshot each
/// time a scanner finishes so the UI can show results as they arrive.
/// winget and Chocolatey entries that are really a Win32 or Store app already in the list are
/// attached to that app (<see cref="InstalledItem.AlsoManagedBy"/>) instead of being listed twice.
/// Standalone PATH executables are found last, once everything else is known.
/// </summary>
public sealed partial class InventoryService
{
    private readonly IReadOnlyList<IAppScanner> _scanners;
    private readonly PathExecutableScanner? _pathScanner;

    public InventoryService(IReadOnlyList<IAppScanner> scanners, PathExecutableScanner? pathScanner = null)
    {
        _scanners = scanners;
        _pathScanner = pathScanner;
    }

    public async Task<InventorySnapshot> ScanAsync(IProgress<InventorySnapshot>? progress, CancellationToken cancellationToken)
    {
        var results = new Dictionary<IAppScanner, IReadOnlyList<InstalledItem>>();
        var failures = new List<ScanFailure>();
        var running = _scanners.ToDictionary(s => RunAsync(s, cancellationToken), s => s);

        while (running.Count > 0)
        {
            Task<IReadOnlyList<InstalledItem>> done = await Task.WhenAny(running.Keys).ConfigureAwait(false);
            IAppScanner scanner = running[done];
            running.Remove(done);

            try
            {
                results[scanner] = await done.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One broken source must never stop the others.
                failures.Add(new ScanFailure(scanner.Name, ex.Message));
            }

            List<string> pending = running.Values.Select(s => s.Name).ToList();
            if (running.Count == 0 && _pathScanner is not null)
            {
                pending.Add("PATH");
            }

            progress?.Report(new InventorySnapshot(Merge(OrderedResults(results)), pending, failures.ToList(), IsComplete: false));
        }

        IReadOnlyList<InstalledItem> merged = Merge(OrderedResults(results));

        if (_pathScanner is not null)
        {
            try
            {
                IEnumerable<string> owned = merged
                    .SelectMany(i => new[] { i.InstallLocation, Path.GetDirectoryName(i.Package?.ToolPath ?? string.Empty) })
                    .OfType<string>();
                IReadOnlyList<InstalledItem> loose = await Task.Run(() => _pathScanner.Scan(owned, cancellationToken), cancellationToken).ConfigureAwait(false);
                merged = [.. merged, .. loose];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new ScanFailure("PATH", ex.Message));
            }
        }

        var final = new InventorySnapshot(merged, [], failures, IsComplete: true);
        progress?.Report(final);
        return final;
    }

    private static Task<IReadOnlyList<InstalledItem>> RunAsync(IAppScanner scanner, CancellationToken cancellationToken) =>
        Task.Run(() => scanner.ScanAsync(cancellationToken), cancellationToken);

    /// <summary>Results in scanner order, so merging is deterministic whatever order scanners finish in.</summary>
    private IEnumerable<InstalledItem> OrderedResults(Dictionary<IAppScanner, IReadOnlyList<InstalledItem>> results) =>
        _scanners.Where(results.ContainsKey).SelectMany(s => results[s]);

    /// <summary>Merges package-manager duplicates into the Win32/Store items they describe.</summary>
    public static IReadOnlyList<InstalledItem> Merge(IEnumerable<InstalledItem> items)
    {
        List<InstalledItem> all = items.ToList();
        var bases = all.Where(i => i.Source is InstallSource.Win32 or InstallSource.Store).ToList();
        var extraRefs = new Dictionary<string, List<PackageRef>>(StringComparer.Ordinal);
        var output = new List<InstalledItem>(bases);

        var byName = bases
            .GroupBy(b => NormalizeName(b.Name))
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (InstalledItem item in all.Where(i => i.Source is not (InstallSource.Win32 or InstallSource.Store)))
        {
            InstalledItem? match = item.Source is InstallSource.Winget or InstallSource.Chocolatey && item.Package is not null
                ? FindMatch(item, byName)
                : null;

            if (match is null)
            {
                output.Add(item);
                continue;
            }

            if (!extraRefs.TryGetValue(match.Id, out List<PackageRef>? refs))
            {
                extraRefs[match.Id] = refs = [];
            }

            refs.Add(item.Package!);
        }

        return output
            .Select(i => extraRefs.TryGetValue(i.Id, out List<PackageRef>? refs) ? i with { AlsoManagedBy = [.. i.AlsoManagedBy, .. refs] } : i)
            .DistinctBy(i => i.Id)
            .ToList();
    }

    private static InstalledItem? FindMatch(InstalledItem item, Dictionary<string, List<InstalledItem>> byName)
    {
        string key = NormalizeName(item.Name);
        if (key.Length == 0)
        {
            return null;
        }

        if (byName.TryGetValue(key, out List<InstalledItem>? candidates))
        {
            return candidates.FirstOrDefault(c => c.Version is not null && c.Version == item.Version) ?? candidates[0];
        }

        // winget shortens long names ("Microsoft Visual C++ 2015-2022 Redistributable…"): accept a unique prefix match.
        if (key.Length >= 12)
        {
            var prefixed = byName.Where(kv => kv.Key.StartsWith(key, StringComparison.Ordinal)).SelectMany(kv => kv.Value).Take(2).ToList();
            if (prefixed.Count == 1)
            {
                return prefixed[0];
            }
        }

        return null;
    }

    /// <summary>Lowercase letters and digits only, without bracketed parts like "(64-bit)".</summary>
    public static string NormalizeName(string name)
    {
        string withoutBrackets = Brackets().Replace(name, " ");
        return new string(withoutBrackets.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Brackets();
}
