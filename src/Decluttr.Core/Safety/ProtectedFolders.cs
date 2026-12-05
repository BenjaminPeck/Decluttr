using Decluttr.Core.IO;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Safety;

/// <summary>
/// The hard-coded list of folders that are never treated as belonging to one app: drive roots,
/// Windows (and everything inside it), the Program Files and ProgramData roots, the user profile
/// and the AppData roots. A folder <em>inside</em> one of these (other than Windows) can still be an
/// app's folder, e.g. <c>C:\Program Files\Git</c>.
/// Sizing uses this so a bad registry entry can't make an app "own" the whole of Program Files,
/// and removal will use it as the never-delete guard.
/// </summary>
public sealed class ProtectedFolders
{
    private readonly string _windows;
    private readonly IReadOnlyList<string> _roots;

    public ProtectedFolders(ScanEnvironment environment)
    {
        _windows = environment.WindowsDirectory;
        string? usersRoot = Path.GetDirectoryName(PathUtil.Normalize(environment.UserProfile));

        _roots = new[]
        {
            environment.WindowsDirectory,
            environment.ProgramFiles,
            environment.ProgramFilesX86,
            Path.Combine(environment.ProgramFiles, "Common Files"),
            Path.Combine(environment.ProgramFilesX86, "Common Files"),
            Path.Combine(environment.ProgramFiles, "WindowsApps"),
            environment.ProgramData,
            usersRoot,
            environment.UserProfile,
            environment.AppData,
            environment.LocalAppData,
            Path.Combine(environment.UserProfile, "AppData"),
            Path.Combine(environment.UserProfile, "AppData", "LocalLow"),
            Path.Combine(environment.LocalAppData, "Programs"),
            Path.Combine(environment.LocalAppData, "Packages"),
            Path.Combine(environment.LocalAppData, "Temp"),
        }
        .Where(r => !string.IsNullOrWhiteSpace(r))
        .Select(r => PathUtil.Normalize(r!))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    }

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>
    /// True if <paramref name="path"/> is a drive root, one of the protected roots itself, or anywhere
    /// inside the Windows folder.
    /// </summary>
    public bool IsProtected(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || PathUtil.IsVolumeRoot(path))
        {
            return true;
        }

        return PathUtil.IsSameOrUnder(path, _windows) || _roots.Any(r => PathUtil.AreSame(path, r));
    }
}
