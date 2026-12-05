using System.IO.Abstractions;

namespace Decluttr.Core.Scanning;

/// <summary>
/// The folders and environment variables scanners depend on, gathered in one place so tests
/// can describe a pretend machine.
/// </summary>
public sealed record ScanEnvironment
{
    public required string UserProfile { get; init; }
    public required string AppData { get; init; }
    public required string LocalAppData { get; init; }
    public required string ProgramData { get; init; }
    public required string ProgramFiles { get; init; }
    public required string ProgramFilesX86 { get; init; }
    public required string WindowsDirectory { get; init; }

    /// <summary>The PATH variable (directories separated by <c>;</c>).</summary>
    public string PathVariable { get; init; } = string.Empty;

    /// <summary>PATHEXT, e.g. <c>.COM;.EXE;.BAT;.CMD</c>.</summary>
    public string PathExtensions { get; init; } = ".COM;.EXE;.BAT;.CMD";

    /// <summary>Other environment variables scanners read (SCOOP, SCOOP_GLOBAL, ChocolateyInstall).</summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>();

    public string? Variable(string name) =>
        Variables.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>The PATH directories, expanded, trimmed and without duplicates.</summary>
    public IReadOnlyList<string> PathDirectories =>
        PathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => Environment.ExpandEnvironmentVariables(d.Trim('"')).TrimEnd('\\'))
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static ScanEnvironment FromCurrentProcess()
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] { "SCOOP", "SCOOP_GLOBAL", "ChocolateyInstall" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                variables[name] = value;
            }
        }

        return new ScanEnvironment
        {
            UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ProgramFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            WindowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            PathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
            PathExtensions = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD",
            Variables = variables,
        };
    }

    /// <summary>
    /// Finds <paramref name="command"/> (e.g. "npm") on PATH, trying each PATHEXT extension,
    /// like the command prompt does. Returns the full path or null.
    /// </summary>
    public string? FindOnPath(IFileSystem fileSystem, string command, Func<string, bool>? accept = null)
    {
        string[] extensions = Path.HasExtension(command)
            ? [string.Empty]
            : PathExtensions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string directory in PathDirectories)
        {
            foreach (string extension in extensions)
            {
                string candidate = Path.Combine(directory, command + extension.ToLowerInvariant());
                if (fileSystem.File.Exists(candidate) && (accept?.Invoke(candidate) ?? true))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
