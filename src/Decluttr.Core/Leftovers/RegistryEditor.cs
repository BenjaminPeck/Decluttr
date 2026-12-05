using System.Diagnostics;
using Microsoft.Win32;

namespace Decluttr.Core.Leftovers;

/// <summary>The only registry writes Decluttr makes: back up a key, then delete it.</summary>
public interface IRegistryEditor
{
    bool KeyExists(RegistryLocation location);

    /// <summary>Exports the key and its subkeys to a .reg file. Throws if the export didn't produce a file.</summary>
    void Export(RegistryLocation location, string file);

    /// <summary>Deletes the key and its subkeys.</summary>
    void DeleteTree(RegistryLocation location);
}

/// <summary>Backs up with Windows' own <c>reg.exe export</c>, so the file restores with a double-click.</summary>
public sealed class WindowsRegistryEditor : IRegistryEditor
{
    private readonly string _regExe;

    public WindowsRegistryEditor(string windowsDirectory)
    {
        _regExe = Path.Combine(windowsDirectory, "System32", "reg.exe");
    }

    public bool KeyExists(RegistryLocation location)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(location.Hive, location.View);
        using RegistryKey? key = root.OpenSubKey(location.KeyPath, writable: false);
        return key is not null;
    }

    public void Export(RegistryLocation location, string file)
    {
        string hive = location.Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
        var start = new ProcessStartInfo(_regExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("export");
        start.ArgumentList.Add($@"{hive}\{location.KeyPath}");
        start.ArgumentList.Add(file);
        start.ArgumentList.Add("/y");
        start.ArgumentList.Add(location.View == RegistryView.Registry32 ? "/reg:32" : "/reg:64");

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("reg.exe didn't start.");
        string error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(60_000))
        {
            process.Kill();
            throw new TimeoutException("reg.exe export took too long.");
        }

        if (process.ExitCode != 0 || !File.Exists(file) || new FileInfo(file).Length == 0)
        {
            throw new IOException($"reg.exe export failed (exit code {process.ExitCode}). {error.Trim()}");
        }
    }

    public void DeleteTree(RegistryLocation location)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(location.Hive, location.View);
        root.DeleteSubKeyTree(location.KeyPath, throwOnMissingSubKey: false);
    }
}
