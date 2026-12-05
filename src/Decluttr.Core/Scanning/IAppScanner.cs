using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning;

/// <summary>Finds installed items from one source (Win32 registry, Store, winget, ...).</summary>
public interface IAppScanner
{
    /// <summary>A short name for logs and error messages, e.g. "Win32 registry".</summary>
    string Name { get; }

    Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken);
}
