using System.IO.Abstractions;
using System.Text.Json;
using System.Text.RegularExpressions;
using Decluttr.Core.Models;
using Decluttr.Core.Processes;

namespace Decluttr.Core.Scanning.PackageManagers;

/// <summary>
/// pip packages for every Python on the PC (found with the <c>py</c> launcher and on PATH),
/// both user (<c>--user</c>) and system installs.
/// Never runs the <c>python.exe</c> stubs in WindowsApps, which open the Microsoft Store.
/// </summary>
public sealed partial class PipScanner : IAppScanner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static readonly IReadOnlyDictionary<string, string> PythonEnvironment = new Dictionary<string, string>
    {
        ["PYTHONUTF8"] = "1",
        ["PYTHONIOENCODING"] = "utf-8",
        ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
        ["PIP_NO_INPUT"] = "1",
    };

    private const string InfoScript =
        "import sys,site,json;print(json.dumps({'version':'%d.%d'%sys.version_info[:2],'user':site.getusersitepackages()}))";

    private readonly ICommandRunner _runner;
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;

    public PipScanner(ICommandRunner runner, IFileSystem fileSystem, ScanEnvironment environment)
    {
        _runner = runner;
        _fileSystem = fileSystem;
        _environment = environment;
    }

    public string Name => "pip";

    public async Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken)
    {
        var items = new List<InstalledItem>();
        foreach (string python in await FindInterpretersAsync(cancellationToken).ConfigureAwait(false))
        {
            CommandResult info = await _runner.RunAsync(python, ["-c", InfoScript], Timeout, cancellationToken, PythonEnvironment).ConfigureAwait(false);
            (string? version, string? userSite) = ParseInfo(info.StandardOutput);

            CommandResult list = await _runner.RunAsync(
                python, ["-m", "pip", "list", "--format=json", "--verbose"], Timeout, cancellationToken, PythonEnvironment).ConfigureAwait(false);
            if (!list.Succeeded)
            {
                continue; // pip isn't installed for this Python.
            }

            foreach (PipPackage package in ParseList(list.StandardOutput))
            {
                bool isUser = userSite is not null && package.Location is not null
                    && string.Equals(package.Location.TrimEnd('\\'), userSite.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

                items.Add(new InstalledItem
                {
                    Id = $"pip:{python.ToLowerInvariant()}|{package.Name.ToLowerInvariant()}",
                    Name = package.Name,
                    Source = InstallSource.Pip,
                    Version = package.Version,
                    Publisher = version is null ? "Python" : $"Python {version}" + (isUser ? " (user)" : string.Empty),
                    Package = new PackageRef
                    {
                        Manager = InstallSource.Pip,
                        PackageId = package.Name,
                        Scope = isUser ? "user" : "system",
                        ToolPath = python,
                        SharedLocation = package.Location,
                    },
                });
            }
        }

        return items;
    }

    /// <summary>All distinct python.exe paths from <c>py -0p</c> and PATH, minus WindowsApps stubs.</summary>
    internal async Task<IReadOnlyList<string>> FindInterpretersAsync(CancellationToken cancellationToken)
    {
        var found = new List<string>();

        string? py = _environment.FindOnPath(_fileSystem, "py.exe");
        if (py is not null)
        {
            CommandResult result = await _runner.RunAsync(py, ["-0p"], Timeout, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                found.AddRange(ParseLauncherList(result.StandardOutput));
            }
        }

        if (_environment.FindOnPath(_fileSystem, "python.exe", p => !IsStoreStub(p)) is { } onPath)
        {
            found.Add(onPath);
        }

        return found
            .Where(p => !IsStoreStub(p) && _fileSystem.File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static bool IsStoreStub(string path) =>
        path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Paths from <c>py -0p</c> lines like <c> -V:3.13 *   C:\Python313\python.exe</c>.</summary>
    internal static IEnumerable<string> ParseLauncherList(string output) =>
        output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n')
            .Select(l => LauncherPath().Match(l))
            .Where(m => m.Success)
            .Select(m => m.Groups["path"].Value.Trim());

    internal static (string? Version, string? UserSite) ParseInfo(string output)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(output);
            return (doc.RootElement.GetProperty("version").GetString(), doc.RootElement.GetProperty("user").GetString());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    internal sealed record PipPackage(string Name, string? Version, string? Location, string? Installer);

    internal static IReadOnlyList<PipPackage> ParseList(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("name", out _))
                .Select(e => new PipPackage(
                    e.GetProperty("name").GetString() ?? string.Empty,
                    Str(e, "version"),
                    Str(e, "location"),
                    Str(e, "installer")))
                .Where(p => p.Name.Length > 0)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"(?<path>[A-Za-z]:\\.*?python[w]?\.exe)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LauncherPath();
}
