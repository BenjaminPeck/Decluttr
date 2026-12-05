using System.IO.Abstractions;
using System.Text.Json;
using Decluttr.Core.Models;
using Decluttr.Core.Processes;

namespace Decluttr.Core.Scanning.PackageManagers;

/// <summary>Global npm packages, from <c>npm ls -g --depth=0 --json</c> and <c>npm root -g</c>.</summary>
public sealed class NpmScanner : IAppScanner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ICommandRunner _runner;
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;

    public NpmScanner(ICommandRunner runner, IFileSystem fileSystem, ScanEnvironment environment)
    {
        _runner = runner;
        _fileSystem = fileSystem;
        _environment = environment;
    }

    public string Name => "npm";

    public async Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken)
    {
        string? npm = _environment.FindOnPath(_fileSystem, "npm");
        if (npm is null)
        {
            return [];
        }

        CommandResult list = await _runner.RunAsync(npm, ["ls", "-g", "--depth=0", "--json"], Timeout, cancellationToken).ConfigureAwait(false);
        CommandResult root = await _runner.RunAsync(npm, ["root", "-g"], Timeout, cancellationToken).ConfigureAwait(false);

        // npm ls exits non-zero for warnings like peer-dependency problems but still prints the JSON.
        IReadOnlyList<(string Name, string? Version)> packages = ParseList(list.StandardOutput);
        if (packages.Count == 0 && !list.Succeeded && !string.IsNullOrWhiteSpace(list.StandardError))
        {
            throw new InvalidOperationException("npm ls failed: " + list.StandardError.Trim().Split('\n')[0]);
        }

        string? rootDir = root.Succeeded ? root.StandardOutput.Trim().Split('\n')[0].Trim() : null;

        return packages.Select(p => new InstalledItem
        {
            Id = "npm:" + p.Name,
            Name = p.Name,
            Source = InstallSource.Npm,
            Version = p.Version,
            InstallLocation = string.IsNullOrEmpty(rootDir) ? null : Path.Combine(rootDir, p.Name.Replace('/', '\\')),
            Package = new PackageRef { Manager = InstallSource.Npm, PackageId = p.Name, Scope = "global", ToolPath = npm },
        }).ToList();
    }

    internal static IReadOnlyList<(string Name, string? Version)> ParseList(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("dependencies", out JsonElement deps) || deps.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            return deps.EnumerateObject()
                .Select(p => (p.Name, p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
