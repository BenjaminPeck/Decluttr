using Decluttr.Core.Models;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Tests.Scanning;

public class InstalledItemQueryTests
{
    private static InstalledItem Item(string name, InstallSource source = InstallSource.Win32, string? publisher = null, long? size = null, DateOnly? date = null) =>
        new() { Id = name, Name = name, Source = source, Publisher = publisher, EstimatedSizeBytes = size, InstallDate = date };

    private static readonly InstalledItem[] Items =
    [
        Item("Zoom", publisher: "Zoom Video", size: 300, date: new(2024, 1, 1)),
        Item("7-Zip", publisher: "Igor Pavlov", size: 5, date: new(2025, 6, 1)),
        Item("node", InstallSource.Npm, size: null, date: null),
        Item("Adobe Reader", publisher: "Adobe", size: 900, date: new(2023, 2, 2)),
        Item("Calculator", InstallSource.Store, publisher: "Microsoft", size: 50, date: new(2025, 1, 1)),
    ];

    private static List<string> Names(IEnumerable<InstalledItem> items) => items.Select(i => i.Name).ToList();

    [Fact]
    public void SortsByName_IgnoringCase()
    {
        var result = InstalledItemQuery.Apply(Items, null, null, AppSortKey.Name, descending: false);
        Assert.Equal(["7-Zip", "Adobe Reader", "Calculator", "node", "Zoom"], Names(result));
    }

    [Fact]
    public void SortsByNameDescending()
    {
        var result = InstalledItemQuery.Apply(Items, null, null, AppSortKey.Name, descending: true);
        Assert.Equal(["Zoom", "node", "Calculator", "Adobe Reader", "7-Zip"], Names(result));
    }

    [Theory]
    [InlineData(true, new[] { "Adobe Reader", "Zoom", "Calculator", "7-Zip", "node" })]
    [InlineData(false, new[] { "7-Zip", "Calculator", "Zoom", "Adobe Reader", "node" })]
    public void SortsBySize_WithUnknownSizesLast(bool descending, string[] expected)
    {
        var result = InstalledItemQuery.Apply(Items, null, null, AppSortKey.Size, descending);
        Assert.Equal(expected, Names(result));
    }

    [Theory]
    [InlineData(true, new[] { "7-Zip", "Calculator", "Zoom", "Adobe Reader", "node" })]
    [InlineData(false, new[] { "Adobe Reader", "Zoom", "Calculator", "7-Zip", "node" })]
    public void SortsByInstallDate_WithUnknownDatesLast(bool descending, string[] expected)
    {
        var result = InstalledItemQuery.Apply(Items, null, null, AppSortKey.InstallDate, descending);
        Assert.Equal(expected, Names(result));
    }

    [Fact]
    public void FiltersBySource()
    {
        var result = InstalledItemQuery.Apply(Items, null, InstallSource.Store, AppSortKey.Name, false);
        Assert.Equal(["Calculator"], Names(result));
    }

    [Theory]
    [InlineData("zip", new[] { "7-Zip" })]
    [InlineData("MICROSOFT", new[] { "Calculator" })] // matches publisher
    [InlineData("adobe reader", new[] { "Adobe Reader" })] // all words must match
    [InlineData("adobe zoom", new string[0])]
    [InlineData("   ", new[] { "7-Zip", "Adobe Reader", "Calculator", "node", "Zoom" })]
    public void SearchesNameAndPublisher(string search, string[] expected)
    {
        var result = InstalledItemQuery.Apply(Items, search, null, AppSortKey.Name, false);
        Assert.Equal(expected, Names(result));
    }

    [Fact]
    public void CombinesSearchFilterAndSort()
    {
        var result = InstalledItemQuery.Apply(Items, "o", InstallSource.Win32, AppSortKey.Size, descending: true);
        Assert.Equal(["Adobe Reader", "Zoom", "7-Zip"], Names(result));
    }

    [Fact]
    public void UsesCustomSizeSelector()
    {
        // Measured sizes (later phase) override the installer's estimate.
        var measured = new Dictionary<string, long> { ["Zoom"] = 1, ["Adobe Reader"] = 2 };
        var result = InstalledItemQuery.Apply(
            Items.Where(i => measured.ContainsKey(i.Name)), x => x, null, null, AppSortKey.Size, false, x => measured[x.Name]);
        Assert.Equal(["Zoom", "Adobe Reader"], Names(result));
    }
}
