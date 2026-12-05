using System.IO.Abstractions;
using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning;

/// <summary>
/// Finds standalone .exe files in PATH folders that don't belong to anything else in the list,
/// e.g. a tool someone unzipped into <c>C:\Tools</c>.
/// Only looks outside Windows, Program Files and ProgramData: PATH folders there almost always
/// belong to drivers, runtimes or hidden system components, and listing those would be guesswork.
/// </summary>
public sealed class PathExecutableScanner
{
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;
    private readonly Func<string, (string? Company, string? Version)> _versionInfo;

    public PathExecutableScanner(IFileSystem fileSystem, ScanEnvironment environment, Func<string, (string? Company, string? Version)>? versionInfo = null)
    {
        _fileSystem = fileSystem;
        _environment = environment;
        _versionInfo = versionInfo ?? ReadVersionInfo;
    }

    /// <summary>Folders that are never reported: system locations and the package managers' own folders.</summary>
    public IReadOnlyList<string> ExcludedRoots =>
    [
        _environment.WindowsDirectory,
        _environment.ProgramFiles,
        _environment.ProgramFilesX86,
        _environment.ProgramData,
        Path.Combine(_environment.LocalAppData, "Microsoft", "WindowsApps"),
        _environment.Variable("SCOOP") ?? Path.Combine(_environment.UserProfile, "scoop"),
        _environment.Variable("SCOOP_GLOBAL") ?? Path.Combine(_environment.ProgramData, "scoop"),
        _environment.Variable("ChocolateyInstall") ?? Path.Combine(_environment.ProgramData, "chocolatey"),
        Path.Combine(_environment.AppData, "npm"),
        Path.Combine(_environment.UserProfile, ".dotnet", "tools"),
        Path.Combine(_environment.AppData, "Python"),
        Path.Combine(_environment.LocalAppData, "Programs", "Python"),
        Path.Combine(_environment.LocalAppData, "Python"),
    ];

    /// <param name="ownedFolders">Folders that belong to items already in the list (install folders, tool folders).</param>
    public IReadOnlyList<InstalledItem> Scan(IEnumerable<string> ownedFolders, CancellationToken cancellationToken)
    {
        List<string> excluded = ExcludedRoots.Concat(ownedFolders)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(Normalize)
            .Where(f => f.Length > 3) // Never treat a whole drive as "owned".
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = new List<InstalledItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string directory in _environment.PathDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string dir = Normalize(directory);
            if (excluded.Any(root => IsSameOrUnder(dir, root)) || !SafeDirectoryExists(dir))
            {
                continue;
            }

            foreach (string exe in SafeEnumerateExes(dir))
            {
                if (!seen.Add(exe))
                {
                    continue;
                }

                (string? company, string? version) = _versionInfo(exe);
                items.Add(new InstalledItem
                {
                    Id = "path:" + exe.ToLowerInvariant(),
                    Name = _fileSystem.Path.GetFileNameWithoutExtension(exe),
                    Source = InstallSource.Path,
                    Publisher = string.IsNullOrWhiteSpace(company) ? null : company.Trim(),
                    Version = string.IsNullOrWhiteSpace(version) ? null : version.Trim(),
                    InstallDate = SafeCreationDate(exe),
                    ExecutablePath = exe,
                    IconPath = exe,
                });
            }
        }

        return items;
    }

    /// <summary>True if <paramref name="path"/> is <paramref name="root"/> or inside it (whole folder names only).</summary>
    public static bool IsSameOrUnder(string path, string root)
    {
        string p = Normalize(path);
        string r = Normalize(root);
        return p.Equals(r, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r.EndsWith('\\') ? r : r + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path)
    {
        string trimmed = path.Trim().Trim('"').Replace('/', '\\');
        return trimmed.Length > 3 ? trimmed.TrimEnd('\\') : trimmed;
    }

    private bool SafeDirectoryExists(string dir)
    {
        try
        {
            return _fileSystem.Directory.Exists(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private IEnumerable<string> SafeEnumerateExes(string dir)
    {
        try
        {
            return _fileSystem.Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private DateOnly? SafeCreationDate(string file)
    {
        try
        {
            return DateOnly.FromDateTime(_fileSystem.File.GetCreationTime(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (string? Company, string? Version) ReadVersionInfo(string file)
    {
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(file);
            return (info.CompanyName, info.ProductVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            return (null, null);
        }
    }
}
