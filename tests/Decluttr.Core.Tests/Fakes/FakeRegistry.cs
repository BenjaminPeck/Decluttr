using Decluttr.Core.Registry;
using Microsoft.Win32;

namespace Decluttr.Core.Tests.Fakes;

/// <summary>
/// In-memory registry for tests. Keys are created by adding values to them. Like the real
/// registry, lookups ignore case but key names keep the casing they were created with.
/// </summary>
public sealed class FakeRegistry : IRegistryReader
{
    private readonly List<FakeKey> _keys = [];

    public FakeRegistry AddKey(RegistryHive hive, RegistryView view, string path, object values)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in values.GetType().GetProperties())
        {
            dict[prop.Name] = prop.GetValue(values);
        }

        _keys.Add(new FakeKey(hive, view, path.Trim('\\'), dict));
        return this;
    }

    /// <summary>A key that is listed as a subkey but can't be opened (GetValues returns null).</summary>
    public FakeRegistry AddUnreadableKey(RegistryHive hive, RegistryView view, string path)
    {
        _keys.Add(new FakeKey(hive, view, path.Trim('\\'), null));
        return this;
    }

    public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string path)
    {
        string prefix = path.Trim('\\') + "\\";
        return _keys
            .Where(k => k.Hive == hive && k.View == view && k.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k.Path[prefix.Length..].Split('\\')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyDictionary<string, object?>? GetValues(RegistryHive hive, RegistryView view, string path) =>
        _keys.FirstOrDefault(k => k.Hive == hive && k.View == view && string.Equals(k.Path, path.Trim('\\'), StringComparison.OrdinalIgnoreCase))?.Values;

    public bool KeyExists(RegistryHive hive, RegistryView view, string path)
    {
        string p = path.Trim('\\');
        return _keys.Any(k => k.Hive == hive && k.View == view
            && (string.Equals(k.Path, p, StringComparison.OrdinalIgnoreCase) || k.Path.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)));
    }

    private sealed record FakeKey(RegistryHive Hive, RegistryView View, string Path, Dictionary<string, object?>? Values);
}
