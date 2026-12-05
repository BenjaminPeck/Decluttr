using System.IO.Abstractions;
using Decluttr.Core.Models;
using Decluttr.Core.Processes;

namespace Decluttr.Core.Scanning.PackageManagers;

/// <summary>.NET global tools, from <c>dotnet tool list -g</c>.</summary>
public sealed class DotnetToolScanner : IAppScanner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ICommandRunner _runner;
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;

    public DotnetToolScanner(ICommandRunner runner, IFileSystem fileSystem, ScanEnvironment environment)
    {
        _runner = runner;
        _fileSystem = fileSystem;
        _environment = environment;
    }

    public string Name => ".NET tools";

    public string ToolsDirectory => Path.Combine(_environment.UserProfile, ".dotnet", "tools");

    public async Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken)
    {
        string? dotnet = _environment.FindOnPath(_fileSystem, "dotnet.exe")
            ?? (_fileSystem.File.Exists(Path.Combine(_environment.ProgramFiles, "dotnet", "dotnet.exe")) ? Path.Combine(_environment.ProgramFiles, "dotnet", "dotnet.exe") : null);
        if (dotnet is null || !_fileSystem.Directory.Exists(ToolsDirectory))
        {
            return []; // No .NET SDK, or no global tools ever installed.
        }

        CommandResult result = await _runner.RunAsync(
            dotnet, ["tool", "list", "-g"], Timeout, cancellationToken,
            new Dictionary<string, string> { ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" }).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return []; // Usually "no SDK installed" (runtime only): nothing to list.
        }

        return ParseList(result.StandardOutput).Select(t => new InstalledItem
        {
            Id = "dotnet-tool:" + t.Id,
            Name = t.Id,
            Source = InstallSource.DotnetTool,
            Version = t.Version,
            InstallLocation = Path.Combine(ToolsDirectory, ".store", t.Id.ToLowerInvariant()),
            Package = new PackageRef { Manager = InstallSource.DotnetTool, PackageId = t.Id, Scope = "global", ToolPath = dotnet },
        }).ToList();
    }

    /// <summary>Parses the table: header, dashed line, then "id  version  commands" rows.</summary>
    internal static IReadOnlyList<(string Id, string? Version)> ParseList(string output)
    {
        string[] lines = output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        int separator = Array.FindIndex(lines, l => l.Trim().Length >= 5 && l.Trim().All(c => c == '-'));
        if (separator < 0)
        {
            return [];
        }

        return lines.Skip(separator + 1)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 2)
            .Select(parts => (parts[0], (string?)parts[1]))
            .ToList();
    }
}
