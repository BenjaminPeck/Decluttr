using System.ComponentModel;
using System.Diagnostics;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using Decluttr.Core.IO;
using Decluttr.Core.Leftovers;
using Decluttr.Core.Logging;
using Decluttr.Core.Scanning;
using Microsoft.Win32;

namespace Decluttr.Core.Uninstall;

/// <summary>The parts of Windows the direct Edge removal needs beyond files and registry keys.</summary>
public interface IEdgeSystem
{
    /// <summary>A registry value as text, or null. <paramref name="name"/> null means the key's default value.</summary>
    string? ReadString(RegistryHive hive, RegistryView view, string keyPath, string? name);

    /// <summary>Deletes one registry value (not the key).</summary>
    void DeleteValue(RegistryHive hive, RegistryView view, string keyPath, string name);

    /// <summary>Ids of running processes whose program is inside <paramref name="folder"/>.</summary>
    IReadOnlyList<int> ProcessesInside(string folder);

    void Kill(int processId);

    /// <summary>Stops the Windows service if it's running, then deletes it.</summary>
    void StopAndDeleteService(string name);

    /// <summary>How many names (hard links) the file has. Deleting one of several frees no space.</summary>
    int HardLinkCount(string file);

    /// <summary>Asks Windows to delete the file or empty folder when it next starts.</summary>
    void DeleteAtRestart(string path);
}

/// <summary>Exactly what the direct removal will touch, found before anything is done and shown in the confirmation.</summary>
public sealed record EdgeRemovalTargets
{
    /// <summary><c>…\Program Files (x86)\Microsoft\Edge</c>. Never EdgeWebView, EdgeCore or EdgeUpdate.</summary>
    public required string ProgramFolder { get; init; }

    public IReadOnlyList<string> Shortcuts { get; init; } = [];

    /// <summary>Registry keys that point into Edge's folder (backed up to .reg files first).</summary>
    public IReadOnlyList<RegistryLocation> RegistryKeys { get; init; } = [];

    /// <summary>Windows services whose program is inside Edge's folder.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>The "Microsoft Edge" value in <c>HKLM\SOFTWARE\RegisteredApplications</c>.</summary>
    public bool RegisteredApplication { get; init; }

    /// <summary>One line per thing, for the confirmation.</summary>
    public IEnumerable<string> Describe()
    {
        yield return ProgramFolder + @"\ (the whole folder)";
        foreach (string service in Services)
        {
            yield return "Service: " + service;
        }

        foreach (string shortcut in Shortcuts)
        {
            yield return shortcut;
        }

        foreach (RegistryLocation key in RegistryKeys)
        {
            yield return key.Display;
        }

        if (RegisteredApplication)
        {
            yield return @"HKLM\SOFTWARE\RegisteredApplications → value ""Microsoft Edge""";
        }
    }
}

public sealed record EdgeRemovalResult(long FreedBytes, bool RestartNeeded, IReadOnlyList<string> Problems);

/// <summary>
/// Removes Edge without its own uninstaller, for when that refuses (outside the EEA it always
/// does, and Windows guards the setting it checks). Only Edge's own things are touched, and only
/// ones that point into Edge's folder:
/// <list type="bullet">
/// <item>its program folder, <c>Program Files (x86)\Microsoft\Edge</c>. WebView2 lives in EdgeWebView
/// and shares files with Edge only through hard links, so deleting Edge's names leaves WebView2's copies;</item>
/// <item>its Start menu, desktop and taskbar shortcuts;</item>
/// <item>its elevation service, Installed-apps entry, Edge Update record, App Paths and browser
/// registrations, each backed up to a .reg file first.</item>
/// </list>
/// Files that are in use are deleted when Windows next starts. WebView2, Edge Update, EdgeCore and
/// the user's Edge profile are left alone.
/// </summary>
public sealed class EdgeDirectRemoval
{
    /// <summary>Edge Stable's id in Edge Update (the same on every PC).</summary>
    public const string EdgeAppId = "{56EB18F8-B008-4CBD-B6D2-8C97FE7E9062}";

    /// <summary>Edge's Active Setup component (the same on every PC).</summary>
    public const string EdgeActiveSetupId = "{9459C573-B17A-45AE-9F64-1857B5D58CEE}";

    private readonly IFileSystem _fileSystem;
    private readonly IRegistryEditor _registry;
    private readonly IEdgeSystem _system;
    private readonly IShortcutReader _shortcuts;
    private readonly ScanEnvironment _environment;
    private readonly ActionLog _log;
    private readonly string _backupFolder;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, Task> _delay;

    public EdgeDirectRemoval(
        IFileSystem fileSystem,
        IRegistryEditor registry,
        IEdgeSystem system,
        IShortcutReader shortcuts,
        ScanEnvironment environment,
        ActionLog log,
        string backupFolder,
        Func<DateTimeOffset>? now = null,
        Func<TimeSpan, Task>? delay = null)
    {
        _fileSystem = fileSystem;
        _registry = registry;
        _system = system;
        _shortcuts = shortcuts;
        _environment = environment;
        _log = log;
        _backupFolder = backupFolder;
        _now = now ?? (() => DateTimeOffset.Now);
        _delay = delay ?? Task.Delay;
    }

    private string ProgramFolder => PathUtil.Normalize(Path.Combine(_environment.ProgramFilesX86, "Microsoft", "Edge"));

    private string ApplicationFolder => Path.Combine(ProgramFolder, "Application");

    /// <summary>What would be removed now, or null if Edge's folder isn't there (or isn't a real folder).</summary>
    public EdgeRemovalTargets? Inspect()
    {
        string folder = ProgramFolder;
        if (!_fileSystem.Directory.Exists(folder)
            || _fileSystem.DirectoryInfo.New(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return null;
        }

        var keys = new List<RegistryLocation>();
        void AddIf(RegistryView view, string keyPath, string? valueName, string? subKeyForValue = null)
        {
            string? value = _system.ReadString(RegistryHive.LocalMachine, view, subKeyForValue is null ? keyPath : keyPath + "\\" + subKeyForValue, valueName);
            if (PointsIntoEdge(value))
            {
                keys.Add(new RegistryLocation(RegistryHive.LocalMachine, view, keyPath));
            }
        }

        AddIf(RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Microsoft Edge", "InstallLocation");
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            AddIf(view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe", null);
            AddIf(view, @"SOFTWARE\Clients\StartMenuInternet\Microsoft Edge", null, @"shell\open\command");
        }

        // Runs Edge's setup for each new Windows account; without Edge it would point at nothing.
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            AddIf(view, @"SOFTWARE\Microsoft\Active Setup\Installed Components\" + EdgeActiveSetupId, "StubPath");
        }

        foreach (string progId in new[] { "MSEdgeHTM", "MSEdgePDF", "MSEdgeMHT" })
        {
            AddIf(RegistryView.Registry64, @"SOFTWARE\Classes\" + progId, null, @"shell\open\command");
        }

        // Edge Update's record of Edge: without it, Edge Update doesn't repair or reinstall Edge.
        string clients = $@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{EdgeAppId}";
        if (string.Equals(_system.ReadString(RegistryHive.LocalMachine, RegistryView.Registry32, clients, "name"), "Microsoft Edge", StringComparison.Ordinal))
        {
            keys.Add(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry32, clients));
            string state = $@"SOFTWARE\Microsoft\EdgeUpdate\ClientState\{EdgeAppId}";
            if (_registry.KeyExists(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry32, state)))
            {
                keys.Add(new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry32, state));
            }
        }

        var services = new List<string>();
        foreach (string service in new[] { "MicrosoftEdgeElevationService" })
        {
            string? image = _system.ReadString(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\CurrentControlSet\Services\" + service, "ImagePath");
            if (PointsIntoEdge(image))
            {
                services.Add(service);
            }
        }

        string? registered = _system.ReadString(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\RegisteredApplications", "Microsoft Edge");

        return new EdgeRemovalTargets
        {
            ProgramFolder = folder,
            Shortcuts = FindShortcuts(),
            RegistryKeys = keys,
            Services = services,
            RegisteredApplication = registered is not null
                && registered.Contains(@"StartMenuInternet\Microsoft Edge", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Removes what <paramref name="approved"/> lists (what the user saw), and only what's still
    /// true now: everything is checked again first.
    /// </summary>
    public async Task<EdgeRemovalResult> RemoveAsync(EdgeRemovalTargets approved)
    {
        EdgeRemovalTargets? now = Inspect();
        if (now is null || !PathUtil.AreSame(now.ProgramFolder, approved.ProgramFolder))
        {
            return new EdgeRemovalResult(0, false, ["Edge's folder isn't where it was when you confirmed, so nothing was removed."]);
        }

        var problems = new List<string>();
        _log.Write("edge", "Edge's uninstaller refused, so Decluttr is removing Edge directly.");

        // 1. Close Edge.
        foreach (int id in _system.ProcessesInside(ApplicationFolder))
        {
            try
            {
                _system.Kill(id);
            }
            catch (Exception ex)
            {
                _log.Write("edge", $"Couldn't close Edge process {id}: {ex.Message}");
            }
        }

        if (_system.ProcessesInside(ApplicationFolder).Count > 0)
        {
            await _delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        // 2. Its service (backed up first).
        foreach (string service in approved.Services.Intersect(now.Services, StringComparer.OrdinalIgnoreCase))
        {
            var key = new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\CurrentControlSet\Services\" + service);
            if (Backup(key, problems) is null)
            {
                continue;
            }

            try
            {
                _system.StopAndDeleteService(service);
                _log.Write("edge", "Removed the service " + service + ".");
            }
            catch (Exception ex)
            {
                problems.Add($"Couldn't remove the service {service}: {ex.Message}");
            }
        }

        // 3. Its files. In-use files are deleted when Windows next starts.
        var tally = new FileTally();
        DeleteFolder(_fileSystem.DirectoryInfo.New(now.ProgramFolder), tally);
        _log.Write("edge", $"Deleted {tally.Deleted} files; {tally.AtRestart} will be deleted at the next restart; {ByteText(tally.FreedBytes)} freed (files shared with WebView2 free no space).");
        problems.AddRange(tally.Problems.Take(5));
        if (tally.Problems.Count > 5)
        {
            problems.Add($"…and {tally.Problems.Count - 5} more files couldn't be deleted.");
        }

        if (tally.Problems.Count > 0)
        {
            // Keep the registrations, so Edge still shows as installed and can be tried again.
            problems.Add("Edge's registry entries were kept because some files couldn't be removed.");
            return new EdgeRemovalResult(tally.FreedBytes, tally.AtRestart > 0, problems);
        }

        // 4. Shortcuts.
        foreach (string shortcut in approved.Shortcuts.Intersect(now.Shortcuts, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                _fileSystem.File.Delete(shortcut);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"Couldn't delete the shortcut {shortcut}: {ex.Message}");
            }
        }

        // 5. Registry, each key backed up first.
        var stillThere = now.RegistryKeys.Select(k => k.Display).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (RegistryLocation key in approved.RegistryKeys.Where(k => stillThere.Contains(k.Display)))
        {
            // Some keys are shared by both registry views, so one may already be gone.
            if (!_registry.KeyExists(key) || Backup(key, problems) is null)
            {
                continue;
            }

            try
            {
                _registry.DeleteTree(key);
            }
            catch (Exception ex)
            {
                problems.Add($"Couldn't delete {key.Display}: {ex.Message}");
            }
        }

        if (approved.RegisteredApplication && now.RegisteredApplication)
        {
            var registeredApps = new RegistryLocation(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\RegisteredApplications");
            if (Backup(registeredApps, problems) is not null)
            {
                try
                {
                    _system.DeleteValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\RegisteredApplications", "Microsoft Edge");
                }
                catch (Exception ex)
                {
                    problems.Add(@"Couldn't remove Edge from HKLM\SOFTWARE\RegisteredApplications: " + ex.Message);
                }
            }
        }

        _log.Write("edge", problems.Count == 0 ? "Edge removed." : "Edge removed, with problems: " + string.Join(" ", problems));
        return new EdgeRemovalResult(tally.FreedBytes, tally.AtRestart > 0, problems);
    }

    private bool PointsIntoEdge(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string path = value.Trim();
        if (path.StartsWith('"'))
        {
            int end = path.IndexOf('"', 1);
            path = end > 0 ? path[1..end] : path.Trim('"');
        }
        else if (path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is int exe and > 0)
        {
            path = path[..(exe + 4)];
        }

        return PathUtil.IsSameOrUnder(path.TrimEnd('\\'), ApplicationFolder);
    }

    private List<string> FindShortcuts()
    {
        string quickLaunch = Path.Combine(_environment.AppData, "Microsoft", "Internet Explorer", "Quick Launch");
        var found = new List<string>();
        foreach (string folder in new[] { _environment.StartMenuPrograms, _environment.CommonStartMenuPrograms, _environment.Desktop, _environment.CommonDesktop, quickLaunch })
        {
            if (!_fileSystem.Directory.Exists(folder))
            {
                continue;
            }

            IEnumerable<string> links;
            try
            {
                links = _fileSystem.Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string link in links)
            {
                if (PointsIntoEdge(_shortcuts.GetTarget(link)))
                {
                    found.Add(link);
                }
            }
        }

        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Deletes everything in the folder and the folder itself. Never follows links: a link is left
    /// exactly as it is (and so is every folder around it), and reported.
    /// </summary>
    /// <returns>False when something was left in place, so the folder can't go.</returns>
    private bool DeleteFolder(IDirectoryInfo folder, FileTally tally)
    {
        IFileSystemInfo[] entries;
        try
        {
            entries = folder.GetFileSystemInfos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tally.Problems.Add($"Couldn't read {folder.FullName}: {ex.Message}");
            return false;
        }

        bool clean = true;
        foreach (IFileSystemInfo entry in entries)
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                tally.Problems.Add($"Left the link {entry.FullName} in place: Decluttr never follows links.");
                clean = false;
                continue;
            }

            if (entry is IDirectoryInfo sub)
            {
                clean &= DeleteFolder(sub, tally);
                continue;
            }

            clean &= RemoveOrSchedule(entry, tally);
        }

        return clean && RemoveOrSchedule(folder, tally);
    }

    /// <summary>Deletes the file or empty folder now, or asks Windows to at the next restart. False if neither worked.</summary>
    private bool RemoveOrSchedule(IFileSystemInfo entry, FileTally tally)
    {
        long bytes = 0;
        if (entry is IFileInfo file)
        {
            try
            {
                bytes = _system.HardLinkCount(file.FullName) <= 1 ? file.Length : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                bytes = 0;
            }
        }

        try
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }

            if (entry is IDirectoryInfo dir)
            {
                dir.Refresh();
                if (!dir.Exists)
                {
                    return true;
                }

                if (dir.EnumerateFileSystemInfos().Any())
                {
                    // Something inside is waiting for the restart; the folder goes after it.
                    _system.DeleteAtRestart(dir.FullName);
                    tally.AtRestart++;
                    return true;
                }

                dir.Delete(recursive: false);
                return true;
            }

            entry.Delete();
            tally.Deleted++;
            tally.FreedBytes += bytes;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                _system.DeleteAtRestart(entry.FullName);
                tally.AtRestart++;
                return true;
            }
            catch (Exception scheduleError)
            {
                tally.Problems.Add($"Couldn't delete {entry.FullName}: {ex.Message} ({scheduleError.Message})");
                return false;
            }
        }
    }

    private string? Backup(RegistryLocation key, List<string> problems)
    {
        if (!_registry.KeyExists(key))
        {
            return string.Empty;
        }

        try
        {
            _fileSystem.Directory.CreateDirectory(_backupFolder);
            string name = new string(key.Display.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '(' or ')' ? c : '_').ToArray());
            string file = Path.Combine(_backupFolder, $"{_now():yyyyMMdd-HHmmss} {name[..Math.Min(name.Length, 120)]}.reg");
            _registry.Export(key, file);
            _log.Write("edge", $"Backed up {key.Display} to {file}.");
            return file;
        }
        catch (Exception ex)
        {
            problems.Add($"Kept {key.Display}: its backup failed. {ex.Message}");
            return null;
        }
    }

    private static string ByteText(long bytes) => Formatting.ByteSize.Format(bytes);

    private sealed class FileTally
    {
        public int Deleted { get; set; }

        public int AtRestart { get; set; }

        public long FreedBytes { get; set; }

        public List<string> Problems { get; } = [];
    }
}

/// <summary>The real Windows calls.</summary>
public sealed class WindowsEdgeSystem : IEdgeSystem
{
    private readonly string _scExe;

    public WindowsEdgeSystem(string windowsDirectory)
    {
        _scExe = Path.Combine(windowsDirectory, "System32", "sc.exe");
    }

    public string? ReadString(RegistryHive hive, RegistryView view, string keyPath, string? name)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
        using RegistryKey? key = root.OpenSubKey(keyPath);
        return key?.GetValue(name ?? string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
    }

    public void DeleteValue(RegistryHive hive, RegistryView view, string keyPath, string name)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
        using RegistryKey? key = root.OpenSubKey(keyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    public IReadOnlyList<int> ProcessesInside(string folder)
    {
        var ids = new List<int>();
        foreach (Process process in Process.GetProcesses())
        {
            try
            {
                string? path = process.MainModule?.FileName;
                if (path is not null && PathUtil.IsStrictlyUnder(path, folder))
                {
                    ids.Add(process.Id);
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // A process we can't inspect (system, or already gone).
            }
            finally
            {
                process.Dispose();
            }
        }

        return ids;
    }

    public void Kill(int processId)
    {
        using Process process = Process.GetProcessById(processId);
        process.Kill(entireProcessTree: false);
        process.WaitForExit(5000);
    }

    public void StopAndDeleteService(string name)
    {
        Run("stop", name, acceptCodes: [0, 1062]); // 1062: not running.
        Run("delete", name, acceptCodes: [0, 1072]); // 1072: already marked for deletion.
    }

    public int HardLinkCount(string file)
    {
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return (int)info.NumberOfLinks;
    }

    public void DeleteAtRestart(string path)
    {
        if (!MoveFileEx(path, null, MoveFileDelayUntilReboot))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private void Run(string verb, string service, int[] acceptCodes)
    {
        var start = new ProcessStartInfo(_scExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(verb);
        start.ArgumentList.Add(service);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("sc.exe didn't start.");
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        if (!acceptCodes.Contains(process.ExitCode))
        {
            throw new InvalidOperationException($"sc {verb} failed (code {process.ExitCode}). {output.Trim()}");
        }
    }

    private const int MoveFileDelayUntilReboot = 0x4;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existingFileName, string? newFileName, int flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
