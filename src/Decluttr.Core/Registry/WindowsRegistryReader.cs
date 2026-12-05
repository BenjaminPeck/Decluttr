using System.Security;
using Microsoft.Win32;

namespace Decluttr.Core.Registry;

/// <summary>Reads the real Windows registry. Never writes.</summary>
public sealed class WindowsRegistryReader : IRegistryReader
{
    public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string path)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = root.OpenSubKey(path, writable: false);
            return key?.GetSubKeyNames() ?? [];
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return [];
        }
    }

    public IReadOnlyDictionary<string, object?>? GetValues(RegistryHive hive, RegistryView view, string path)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = root.OpenSubKey(path, writable: false);
            if (key is null)
            {
                return null;
            }

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in key.GetValueNames())
            {
                values[name] = key.GetValue(name);
            }

            return values;
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return null;
        }
    }

    public bool KeyExists(RegistryHive hive, RegistryView view, string path)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = root.OpenSubKey(path, writable: false);
            return key is not null;
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return false;
        }
    }

    private static bool IsAccessProblem(Exception ex) =>
        ex is SecurityException or UnauthorizedAccessException or IOException;
}
