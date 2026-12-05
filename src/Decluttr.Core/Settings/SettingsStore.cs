using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decluttr.Core.Settings;

public interface ISettingsStore
{
    /// <summary>Loads settings. Never throws: a missing or unreadable file gives defaults.</summary>
    AppSettings Load();

    void Save(AppSettings settings);
}

/// <summary>Stores <see cref="AppSettings"/> as JSON on disk.</summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IFileSystem _fileSystem;
    private readonly string _path;

    public JsonSettingsStore(IFileSystem fileSystem, string path)
    {
        _fileSystem = fileSystem;
        _path = path;
    }

    public AppSettings Load()
    {
        try
        {
            if (!_fileSystem.File.Exists(_path))
            {
                return new AppSettings();
            }

            string json = _fileSystem.File.ReadAllText(_path);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A broken settings file should never stop the app from starting.
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = _fileSystem.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            _fileSystem.Directory.CreateDirectory(directory);
        }

        // Write to a temp file first so a crash mid-write can't leave a half-written file.
        string tempPath = _path + ".tmp";
        _fileSystem.File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, JsonOptions));
        _fileSystem.File.Move(tempPath, _path, overwrite: true);
    }
}
