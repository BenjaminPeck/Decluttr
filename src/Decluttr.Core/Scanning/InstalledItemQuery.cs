using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning;

public enum AppSortKey
{
    Name,
    Size,
    InstallDate,
}

/// <summary>Search, source filter and sort for the Apps list.</summary>
public static class InstalledItemQuery
{
    /// <summary>
    /// Filters and sorts <paramref name="items"/>.
    /// Search matches the name or publisher (case-insensitive, all words must match).
    /// Items with no size or date always sort last, whichever direction is chosen; ties sort by name.
    /// </summary>
    /// <param name="sizeOf">How to get an item's size; defaults to <see cref="InstalledItem.EstimatedSizeBytes"/>.</param>
    public static IReadOnlyList<T> Apply<T>(
        IEnumerable<T> items,
        Func<T, InstalledItem> itemOf,
        string? search,
        InstallSource? source,
        AppSortKey sortKey,
        bool descending,
        Func<T, long?>? sizeOf = null)
    {
        sizeOf ??= x => itemOf(x).EstimatedSizeBytes;
        string[] words = (search ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IEnumerable<T> filtered = items.Where(x =>
        {
            InstalledItem item = itemOf(x);
            return (source is null || item.Source == source) && words.All(w => Matches(item, w));
        });

        StringComparer names = StringComparer.CurrentCultureIgnoreCase;

        IOrderedEnumerable<T> sorted = sortKey switch
        {
            AppSortKey.Size => filtered
                .OrderBy(x => sizeOf(x) is null)
                .ThenBy(x => sizeOf(x) ?? 0, descending),
            AppSortKey.InstallDate => filtered
                .OrderBy(x => itemOf(x).InstallDate is null)
                .ThenBy(x => itemOf(x).InstallDate ?? DateOnly.MinValue, descending),
            _ => filtered.OrderBy(x => itemOf(x).Name, names, descending),
        };

        return sorted.ThenBy(x => itemOf(x).Name, names).ThenBy(x => itemOf(x).Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Convenience overload for plain <see cref="InstalledItem"/> lists.</summary>
    public static IReadOnlyList<InstalledItem> Apply(
        IEnumerable<InstalledItem> items, string? search, InstallSource? source, AppSortKey sortKey, bool descending) =>
        Apply(items, x => x, search, source, sortKey, descending);

    private static bool Matches(InstalledItem item, string word) =>
        item.Name.Contains(word, StringComparison.CurrentCultureIgnoreCase)
        || (item.Publisher?.Contains(word, StringComparison.CurrentCultureIgnoreCase) ?? false);

    private static IOrderedEnumerable<T> OrderBy<T, TKey>(this IEnumerable<T> source, Func<T, TKey> key, IComparer<TKey> comparer, bool descending) =>
        descending ? source.OrderByDescending(key, comparer) : source.OrderBy(key, comparer);

    private static IOrderedEnumerable<T> ThenBy<T, TKey>(this IOrderedEnumerable<T> source, Func<T, TKey> key, bool descending) =>
        descending ? source.ThenByDescending(key) : source.ThenBy(key);
}
