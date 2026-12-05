using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Decluttr.Core.Leftovers;

/// <summary>Reads where a .lnk shortcut points.</summary>
public interface IShortcutReader
{
    /// <summary>
    /// The target path, or null if it can't be read or has no file target (e.g. Windows Installer
    /// "advertised" shortcuts). Never resolves or searches for a moved target.
    /// </summary>
    string? GetTarget(string shortcutPath);
}

/// <summary>Reads shortcuts through the Windows shell's ShellLink object.</summary>
public sealed class ShellShortcutReader : IShortcutReader
{
    private const int StgmRead = 0;
    private const int MaxPath = 32768;

    public string? GetTarget(string shortcutPath)
    {
        object? link = null;
        try
        {
            link = new ShellLink();
            ((IPersistFile)link).Load(shortcutPath, StgmRead);
            var buffer = new StringBuilder(MaxPath);
            ((IShellLinkW)link).GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            string target = buffer.ToString();
            return string.IsNullOrWhiteSpace(target) ? null : Environment.ExpandEnvironmentVariables(target);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (link is not null)
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
    }
}
