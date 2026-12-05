using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decluttr.Core.Logging;
using Microsoft.Win32;

namespace Decluttr.Core.Uninstall;

/// <summary>The registry values Edge's uninstaller checks (found in its own log: device region and its uninstall switch).</summary>
public enum EdgeValue
{
    /// <summary><c>HKCU\Control Panel\International\Geo\Name</c> (text, e.g. "GB").</summary>
    UserRegionName,

    /// <summary><c>HKCU\Control Panel\International\Geo\Nation</c> (text GeoID, e.g. "242").</summary>
    UserRegionNation,

    /// <summary><c>HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Control Panel\DeviceRegion\DeviceRegion</c> (GeoID). Edge reads this one.</summary>
    DeviceRegion,

    /// <summary><c>HKLM\SOFTWARE\Microsoft\EdgeUpdateDev\AllowUninstall</c> (64-bit view, which Edge's setup reads).</summary>
    AllowUninstall64,

    /// <summary><c>HKLM\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdateDev\AllowUninstall</c>.</summary>
    AllowUninstall32,
}

/// <summary>The Windows settings Edge's uninstaller checks. Behind an interface so the unlock can be tested.</summary>
public interface IEdgeSettings
{
    /// <summary>The value as text (numbers as decimal), or null when it isn't set.</summary>
    string? Get(EdgeValue value);

    /// <summary>Sets the value, or deletes it when <paramref name="data"/> is null.</summary>
    void Set(EdgeValue value, string? data);

    /// <summary>
    /// Microsoft's documented policy that stops Windows Update installing Edge again:
    /// <c>HKLM\SOFTWARE\Microsoft\EdgeUpdate\DoNotUpdateToEdgeWithChromium = 1</c>.
    /// </summary>
    void BlockReinstall();
}

/// <summary>What was there before the unlock, saved to disk so a crash can't leave Windows changed.</summary>
public sealed record EdgeUnlockState(Dictionary<EdgeValue, string?> Values);

/// <summary>
/// Lets Edge's own uninstaller run outside the EEA by changing a few settings only while it runs:
/// the user's and the device's region (set to Ireland, an EEA country) and Edge's AllowUninstall
/// switch. No Windows files are touched. The previous values are written to a file first and
/// always put back afterwards; if Decluttr stops half-way, <see cref="RestoreIfInterrupted"/>
/// puts them back on the next start.
/// </summary>
public sealed class EdgeUnlock
{
    public const string EeaRegionName = "IE";
    public const string EeaGeoId = "68"; // Windows GeoID for Ireland.

    /// <summary>What's set while Edge's uninstaller runs.</summary>
    public static IReadOnlyDictionary<EdgeValue, string> Unlocked { get; } = new Dictionary<EdgeValue, string>
    {
        [EdgeValue.UserRegionName] = EeaRegionName,
        [EdgeValue.UserRegionNation] = EeaGeoId,
        [EdgeValue.DeviceRegion] = EeaGeoId,
        [EdgeValue.AllowUninstall64] = "1",
        [EdgeValue.AllowUninstall32] = "1",
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new JsonStringEnumConverter() } };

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

        var saved = new EdgeUnlockState(Unlocked.Keys.ToDictionary(v => v, _settings.Get));
        Save(saved);
        _log.Write("edge", $"Saved {Describe(saved.Values)} to {_stateFile}.");

        int exitCode;
        try
        {
            foreach ((EdgeValue value, string data) in Unlocked)
            {
                try
                {
                    _settings.Set(value, data);
                }
                catch (Exception ex) when (value == EdgeValue.DeviceRegion && ex is UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Windows guards this value beyond its permissions. Leave it alone and rely on the uninstall switch.
                    _log.Write("edge", "Windows protects the device region, so it was left as it is: " + ex.Message);
                }
            }

            _log.Write("edge", "Region set to Ireland (and the device region, where Windows allowed it) and AllowUninstall turned on while Edge's uninstaller runs.");
            exitCode = await uninstall().ConfigureAwait(false);
        }
        finally
        {
            Restore(saved);
        }

        if (exitCode == 0)
        {
            BlockReinstall();
        }

        return exitCode;
    }

    /// <summary>Sets Microsoft's policies that stop Edge Update and Windows Update installing Edge again. Never throws.</summary>
    public void BlockReinstall()
    {
        try
        {
            _settings.BlockReinstall();
            _log.Write("edge", "Set the policies that stop Edge Update and Windows Update reinstalling Edge (DoNotUpdateToEdgeWithChromium, Install" + EdgeDirectRemoval.EdgeAppId + "=0).");
        }
        catch (Exception ex)
        {
            _log.Write("edge", "Couldn't set the policies that stop Edge being reinstalled: " + ex.Message);
        }
    }

    /// <summary>Puts back settings left changed by a run that didn't finish. Safe to call any time.</summary>
    public bool RestoreIfInterrupted()
    {
        EdgeUnlockState? saved = Load();
        if (saved is null)
        {
            return false;
        }

        _log.Write("edge", "A previous Edge removal didn't finish; putting the saved settings back.");
        Restore(saved);
        return true;
    }

    private void Restore(EdgeUnlockState saved)
    {
        bool ok = true;
        foreach ((EdgeValue value, string? data) in saved.Values)
        {
            try
            {
                // Skip what's already right: also means no admin rights are needed for values that never changed.
                if (_settings.Get(value) != data)
                {
                    _settings.Set(value, data);
                }
            }
            catch (Exception ex)
            {
                ok = false;
                _log.Write("edge", $"Couldn't put {value} back: {ex.Message}");
            }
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

            _log.Write("edge", $"Restored {Describe(saved.Values)}.");
        }
    }

    private static string Describe(IReadOnlyDictionary<EdgeValue, string?> values) =>
        string.Join(", ", values.Select(kv => $"{kv.Key}={kv.Value ?? "(none)"}"));

    private void Save(EdgeUnlockState state)
    {
        string? folder = _fileSystem.Path.GetDirectoryName(_stateFile);
        if (!string.IsNullOrEmpty(folder))
        {
            _fileSystem.Directory.CreateDirectory(folder);
        }

        // If this throws, nothing has been changed yet and the removal doesn't start.
        _fileSystem.File.WriteAllText(_stateFile, JsonSerializer.Serialize(state, JsonOptions));
    }

    private EdgeUnlockState? Load()
    {
        try
        {
            if (!_fileSystem.File.Exists(_stateFile))
            {
                return null;
            }

            EdgeUnlockState? state = JsonSerializer.Deserialize<EdgeUnlockState>(_fileSystem.File.ReadAllText(_stateFile), JsonOptions);
            if (state?.Values is null)
            {
                // A file from an earlier version of this feature: it only held the user's region and the 32-bit switch.
                LegacyState? legacy = JsonSerializer.Deserialize<LegacyState>(_fileSystem.File.ReadAllText(_stateFile));
                return legacy is null ? null : new EdgeUnlockState(new Dictionary<EdgeValue, string?>
                {
                    [EdgeValue.UserRegionName] = legacy.RegionName,
                    [EdgeValue.UserRegionNation] = legacy.RegionNation,
                    [EdgeValue.AllowUninstall32] = legacy.AllowUninstall?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
            }

            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Write("edge", "Couldn't read the saved Edge settings: " + ex.Message);
            return null;
        }
    }

    private sealed record LegacyState(string? RegionName, string? RegionNation, int? AllowUninstall);
}

/// <summary>The real registry.</summary>
public sealed class WindowsEdgeSettings : IEdgeSettings
{
    private const string PolicyKey = @"SOFTWARE\Microsoft\EdgeUpdate";

    public string? Get(EdgeValue value)
    {
        (RegistryKey root, string path, string name, _) = Where(value);
        using RegistryKey? key = root.OpenSubKey(path);
        return key?.GetValue(name) switch
        {
            null => null,
            int number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            object other => other.ToString(),
        };
    }

    public void Set(EdgeValue value, string? data)
    {
        (RegistryKey root, string path, string name, RegistryValueKind kind) = Where(value);
        if (data is null)
        {
            using RegistryKey? existing = root.OpenSubKey(path, writable: true);
            existing?.DeleteValue(name, throwOnMissingValue: false);
            return;
        }

        using RegistryKey key = root.CreateSubKey(path);
        if (kind == RegistryValueKind.DWord)
        {
            key.SetValue(name, int.Parse(data, System.Globalization.CultureInfo.InvariantCulture), kind);
        }
        else
        {
            key.SetValue(name, data, kind);
        }
    }

    public void BlockReinstall()
    {
        using (RegistryKey key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(PolicyKey))
        {
            key.SetValue("DoNotUpdateToEdgeWithChromium", 1, RegistryValueKind.DWord);
        }

        // Edge Update's documented per-app policy: 0 = don't install Edge Stable. WebView2 has its own id and is unaffected.
        using RegistryKey policies = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\EdgeUpdate");
        policies.SetValue("Install" + EdgeDirectRemoval.EdgeAppId, 0, RegistryValueKind.DWord);
    }

    private static (RegistryKey Root, string Path, string Name, RegistryValueKind Kind) Where(EdgeValue value)
    {
        // Explicit 64-bit view, so the WOW6432Node path is used exactly as written.
        RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return value switch
        {
            EdgeValue.UserRegionName => (Microsoft.Win32.Registry.CurrentUser, @"Control Panel\International\Geo", "Name", RegistryValueKind.String),
            EdgeValue.UserRegionNation => (Microsoft.Win32.Registry.CurrentUser, @"Control Panel\International\Geo", "Nation", RegistryValueKind.String),
            EdgeValue.DeviceRegion => (machine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Control Panel\DeviceRegion", "DeviceRegion", RegistryValueKind.DWord),
            EdgeValue.AllowUninstall64 => (machine, @"SOFTWARE\Microsoft\EdgeUpdateDev", "AllowUninstall", RegistryValueKind.DWord),
            EdgeValue.AllowUninstall32 => (machine, @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdateDev", "AllowUninstall", RegistryValueKind.DWord),
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
    }
}
