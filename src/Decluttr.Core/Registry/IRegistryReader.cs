using Microsoft.Win32;

namespace Decluttr.Core.Registry;

/// <summary>
/// Read-only access to the Windows registry, behind an interface so scanners can be
/// tested against an in-memory registry.
/// </summary>
public interface IRegistryReader
{
    /// <summary>Names of the subkeys of <paramref name="path"/>; empty if the key is missing or unreadable.</summary>
    IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string path);

    /// <summary>
    /// All values of the key at <paramref name="path"/>, keyed case-insensitively by value name;
    /// <c>null</c> if the key is missing or unreadable. REG_EXPAND_SZ values are expanded.
    /// </summary>
    IReadOnlyDictionary<string, object?>? GetValues(RegistryHive hive, RegistryView view, string path);

    /// <summary>True if the key exists and can be opened for reading.</summary>
    bool KeyExists(RegistryHive hive, RegistryView view, string path);
}
