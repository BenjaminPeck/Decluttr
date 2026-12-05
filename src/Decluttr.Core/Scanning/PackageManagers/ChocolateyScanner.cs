using System.IO.Abstractions;
using System.Xml;
using System.Xml.Linq;
using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning.PackageManagers;

/// <summary>
/// Reads Chocolatey packages straight from disk: each lives in <c>&lt;root&gt;\lib\&lt;id&gt;</c> with a
/// <c>&lt;id&gt;.nuspec</c> describing it. Root is <c>%ChocolateyInstall%</c> or <c>C:\ProgramData\chocolatey</c>.
/// Many packages just wrap a normal installer; the inventory merges those with the Win32 app.
/// </summary>
public sealed class ChocolateyScanner : IAppScanner
{
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;

    public ChocolateyScanner(IFileSystem fileSystem, ScanEnvironment environment)
    {
        _fileSystem = fileSystem;
        _environment = environment;
    }

    public string Name => "Chocolatey";

    public string Root => _environment.Variable("ChocolateyInstall") ?? Path.Combine(_environment.ProgramData, "chocolatey");

    public Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Scan(cancellationToken), cancellationToken);

    internal IReadOnlyList<InstalledItem> Scan(CancellationToken cancellationToken)
    {
        string lib = Path.Combine(Root, "lib");
        if (!_fileSystem.Directory.Exists(lib))
        {
            return [];
        }

        var items = new List<InstalledItem>();
        foreach (string packageDir in _fileSystem.Directory.EnumerateDirectories(lib))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string folder = _fileSystem.Path.GetFileName(packageDir);
            string? nuspec = _fileSystem.Directory.EnumerateFiles(packageDir, "*.nuspec").FirstOrDefault();
            if (nuspec is null)
            {
                continue; // Leftover or failed install.
            }

            Metadata meta = ReadNuspec(nuspec);
            string id = meta.Id ?? folder;
            items.Add(new InstalledItem
            {
                Id = "choco:" + id,
                Name = meta.Title ?? id,
                Source = InstallSource.Chocolatey,
                Version = meta.Version,
                Publisher = meta.Authors,
                InstallLocation = packageDir,
                Package = new PackageRef { Manager = InstallSource.Chocolatey, PackageId = id },
            });
        }

        return items;
    }

    private sealed record Metadata(string? Id, string? Version, string? Title, string? Authors);

    private Metadata ReadNuspec(string path)
    {
        try
        {
            using Stream stream = _fileSystem.File.OpenRead(path);
            XElement? metadata = XDocument.Load(stream).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
            string? Get(string name) => metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } v ? v : null;
            return new Metadata(Get("id"), Get("version"), Get("title"), Get("authors"));
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return new Metadata(null, null, null, null);
        }
    }
}
