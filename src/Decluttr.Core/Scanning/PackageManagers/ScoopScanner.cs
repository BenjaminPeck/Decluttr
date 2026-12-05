using System.IO.Abstractions;
using System.Text.Json;
using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning.PackageManagers;

/// <summary>
/// Reads Scoop apps straight from disk (no need to run scoop): each app lives in
/// <c>&lt;root&gt;\apps\&lt;name&gt;</c> with its manifest in <c>current\manifest.json</c>.
/// Checks the user root (<c>%SCOOP%</c> or <c>~\scoop</c>) and the global root.
/// </summary>
public sealed class ScoopScanner : IAppScanner
{
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;

    public ScoopScanner(IFileSystem fileSystem, ScanEnvironment environment)
    {
        _fileSystem = fileSystem;
        _environment = environment;
    }

    public string Name => "Scoop";

    /// <summary>The Scoop roots and their scope.</summary>
    public IEnumerable<(string Root, string Scope)> Roots()
    {
        yield return (_environment.Variable("SCOOP") ?? Path.Combine(_environment.UserProfile, "scoop"), "user");
        yield return (_environment.Variable("SCOOP_GLOBAL") ?? Path.Combine(_environment.ProgramData, "scoop"), "global");
    }

    public Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Scan(cancellationToken), cancellationToken);

    internal IReadOnlyList<InstalledItem> Scan(CancellationToken cancellationToken)
    {
        var items = new List<InstalledItem>();
        foreach ((string root, string scope) in Roots())
        {
            string apps = Path.Combine(root, "apps");
            if (!_fileSystem.Directory.Exists(apps))
            {
                continue;
            }

            foreach (string appDir in _fileSystem.Directory.EnumerateDirectories(apps))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = _fileSystem.Path.GetFileName(appDir);
                string manifest = Path.Combine(appDir, "current", "manifest.json");
                if (!_fileSystem.File.Exists(manifest))
                {
                    continue; // Broken or half-installed app.
                }

                (string? version, string? homepage) = ReadManifest(manifest);
                items.Add(new InstalledItem
                {
                    Id = $"scoop:{scope}:{name}",
                    Name = name,
                    Source = InstallSource.Scoop,
                    Version = version,
                    Publisher = homepage is null ? null : HostOf(homepage),
                    InstallLocation = appDir,
                    Package = new PackageRef { Manager = InstallSource.Scoop, PackageId = name, Scope = scope },
                });
            }
        }

        return items;
    }

    private (string? Version, string? Homepage) ReadManifest(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(_fileSystem.File.ReadAllText(path));
            return (Str(doc.RootElement, "version"), Str(doc.RootElement, "homepage"));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host.Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase) : null;
}
