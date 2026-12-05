using System.IO.Abstractions;
using System.Text.Json;
using Decluttr.Core.Logging;
using Microsoft.Win32;

namespace Decluttr.Core.Uninstall;

/// <summary>The Windows settings Edge's uninstaller checks. Behind an interface so the unlock can be tested.</summary>
public interface IEdgeSettings
{
    /// <summary>The user's region: <c>HKCU\Control Panel\International\Geo</c> values Name and Nation.</summary>
    (string? Name, string? Nation) GetRegion();

    void SetRegion(string? name, string? nation);

    /// <summary>Edge's own developer switch, <c>HKLM\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdateDev\AllowUninstall</c>. Null when absent.</summary>
    int? GetAllowUninstall();

    /// <summary>Sets the switch, or deletes the value when <paramref name="value"/> is null.</summary>
    void SetAllowUninstall(int? value);

    /// <summary>
    /// Microsoft's documented policy that stops Windows Update installing Edge again:
    /// <c>HKLM\SOFTWARE\Microsoft\EdgeUpdate\DoNotUpdateToEdgeWithChromium = 1</c>.
    /// </summary>
    void BlockReinstall();
}

/// <summary>What was there before the unlock, saved to disk so a crash can't leave Windows changed.</summary>
public sealed record EdgeUnlockState(string? RegionName, string? RegionNation, int? AllowUninstall);

/// <summary>
/// Lets Edge's own uninstaller run outside the EEA by changing two settings for as long as it
/// runs, and nothing else: the user's region (set to Ireland, an EEA country) and Edge's
/// AllowUninstall switch. No Windows files are touched. The previous values are written to a file
/// first and always put back afterwards; if Decluttr stops half-way, <see cref="RestoreIfInterrupted"/>
/// puts them back on the next start.
/// </summary>
public sealed class EdgeUnlock
{
    public const string EeaRegionName = "IE";
    public const string EeaRegionNation = "68"; // Windows GeoID for Ireland.

    private readonly IEdgeSettings _settings;
    private readonly IFileSystem _fileSystem;
    private readonly string _stateFile;
    private readonly ActionLog _log;

    public EdgeUnlock(IEdgeSettings settings, IFileSystem fileSystem, string stateFile, ActionLog log)
    {
        _settings = settings;
        _fileSystem = fileSystem;
        _stateFile = stateFile;
        _log = log;
    }

    /// <summary>
    /// Runs <paramref name="uninstall"/> with the settings unlocked and restores them afterwards,
    /// whatever happens. When it returns 0, also stops Windows Update reinstalling Edge.
    /// </summary>
    public async Task<int> RunUnlockedAsync(Func<Task<int>> uninstall)
    {
        RestoreIfInterrupted();

        (string? name, string? nation) = _settings.GetRegion();
        var saved = new EdgeUnlockState(name, nation, _settings.GetAllowUninstall());
        Save(saved);
        _log.Write("edge", $"Saved region {name ?? "(none)"}/{nation ?? "(none)"} and AllowUninstall {saved.AllowUninstall?.ToString() ?? "(none)"} to {_stateFile}.");

        int exitCode;
        try
        {
            _settings.SetRegion(EeaRegionName, EeaRegionNation);
            _settings.SetAllowUninstall(1);
            _log.Write("edge", "Region set to Ireland and AllowUninstall turned on while Edge's uninstaller runs.");
            exitCode = await uninstall().ConfigureAwait(false);
        }
        finally
        {
            Restore(saved);
        }

        if (exitCode == 0)
        {
            try
            {
                _settings.BlockReinstall();
                _log.Write("edge", "Set DoNotUpdateToEdgeWithChromium so Windows Update doesn't reinstall Edge.");
            }
            catch (Exception ex)
            {
                _log.Write("edge", "Couldn't set the policy that stops Windows Update reinstalling Edge: " + ex.Message);
            }
        }

        return exitCode;
    }

    /// <summary>Puts back settings left changed by a run that didn't finish. Safe to call any time.</summary>
    public bool RestoreIfInterrupted()
    {
        EdgeUnlockState? saved = Load();
        if (saved is null)
        {
            return false;
        }

        _log.Write("edge", "A previous Edge removal didn't finish; putting the region and AllowUninstall back.");
        Restore(saved);
        return true;
    }

    private void Restore(EdgeUnlockState saved)
    {
        bool ok = true;
        try
        {
            _settings.SetRegion(saved.RegionName, saved.RegionNation);
        }
        catch (Exception ex)
        {
            ok = false;
            _log.Write("edge", "Couldn't put the region back: " + ex.Message);
        }

        try
        {
            _settings.SetAllowUninstall(saved.AllowUninstall);
        }
        catch (Exception ex)
        {
            ok = false;
            _log.Write("edge", "Couldn't put AllowUninstall back: " + ex.Message);
        }

        if (ok)
        {
            // Only forget the saved values once they're back, so a failure is retried next start.
            try
            {
                _fileSystem.File.Delete(_stateFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            _log.Write("edge", $"Restored region {saved.RegionName ?? "(none)"}/{saved.RegionNation ?? "(none)"} and AllowUninstall {saved.AllowUninstall?.ToString() ?? "(none)"}.");
        }
    }

    private void Save(EdgeUnlockState state)
    {
        string? folder = _fileSystem.Path.GetDirectoryName(_stateFile);
        if (!string.IsNullOrEmpty(folder))
        {
            _fileSystem.Directory.CreateDirectory(folder);
        }

        // If this throws, nothing has been changed yet and the removal doesn't start.
        _fileSystem.File.WriteAllText(_stateFile, JsonSerializer.Serialize(state));
    }

    private EdgeUnlockState? Load()
    {
        try
        {
            return _fileSystem.File.Exists(_stateFile)
                ? JsonSerializer.Deserialize<EdgeUnlockState>(_fileSystem.File.ReadAllText(_stateFile))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Write("edge", "Couldn't read the saved Edge settings: " + ex.Message);
            return null;
        }
    }
}

/// <summary>The real registry.</summary>
public sealed class WindowsEdgeSettings : IEdgeSettings
{
    private const string GeoKey = @"Control Panel\International\Geo";
    private const string DevKey = @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdateDev";
    private const string PolicyKey = @"SOFTWARE\Microsoft\EdgeUpdate";

    public (string? Name, string? Nation) GetRegion()
    {
        using RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(GeoKey);
        return (key?.GetValue("Name") as string, key?.GetValue("Nation") as string);
    }

    public void SetRegion(string? name, string? nation)
    {
        using RegistryKey key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(GeoKey);
        SetOrDelete(key, "Name", name);
        SetOrDelete(key, "Nation", nation);
    }

    public int? GetAllowUninstall()
    {
        using RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DevKey);
        return key?.GetValue("AllowUninstall") is int value ? value : null;
    }

    public void SetAllowUninstall(int? value)
    {
        if (value is int set)
        {
            using RegistryKey key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(DevKey);
            key.SetValue("AllowUninstall", set, RegistryValueKind.DWord);
            return;
        }

        // Nothing to put back (and no admin rights needed) when the value was never set.
        if (GetAllowUninstall() is null)
        {
            return;
        }

        using RegistryKey? existing = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DevKey, writable: true);
        existing?.DeleteValue("AllowUninstall", throwOnMissingValue: false);
    }

    public void BlockReinstall()
    {
        using RegistryKey key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(PolicyKey);
        key.SetValue("DoNotUpdateToEdgeWithChromium", 1, RegistryValueKind.DWord);
    }

    private static void SetOrDelete(RegistryKey key, string name, string? value)
    {
        if (value is null)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }
    }
}
