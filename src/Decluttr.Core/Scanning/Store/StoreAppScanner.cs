using System.IO.Abstractions;
using Decluttr.Core.Models;

namespace Decluttr.Core.Scanning.Store;

/// <summary>
/// Finds Microsoft Store / MSIX / AppX apps for the current user, plus packages provisioned for
/// new users and packages still on the PC for other accounts (or none). Leaves out frameworks,
/// resource packs and Windows' own system packages.
/// </summary>
public sealed class StoreAppScanner : IAppScanner
{
    private readonly IStorePackageSource _source;
    private readonly IFileSystem _fileSystem;

    public StoreAppScanner(IStorePackageSource source, IFileSystem fileSystem)
    {
        _source = source;
        _fileSystem = fileSystem;
    }

    public string Name => "Microsoft Store apps";

    public Task<IReadOnlyList<InstalledItem>> ScanAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Scan(cancellationToken), cancellationToken);

    internal IReadOnlyList<InstalledItem> Scan(CancellationToken cancellationToken)
    {
        IReadOnlyList<StorePackageInfo> user = _source.GetUserPackages();
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<StorePackageInfo> provisioned = _source.GetProvisionedPackages();
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<StorePackageInfo> everyone = _source.GetAllPackages();
        cancellationToken.ThrowIfCancellationRequested();

        var provisionedFamilies = new HashSet<string>(provisioned.Select(p => p.FamilyName), StringComparer.OrdinalIgnoreCase);
        var results = new List<InstalledItem>();
        var seenFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (StorePackageInfo package in user)
        {
            if (IsListable(package) && seenFamilies.Add(package.FamilyName))
            {
                results.Add(ToItem(package, isProvisioned: provisionedFamilies.Contains(package.FamilyName), installedForUser: true));
            }
        }

        // Provisioned for new users but not installed for this one: still takes disk space.
        foreach (StorePackageInfo package in provisioned)
        {
            if (IsListable(package) && seenFamilies.Add(package.FamilyName))
            {
                results.Add(ToItem(package, isProvisioned: true, installedForUser: false));
            }
        }

        // Installed only for other accounts, or left on disk by Windows for none: its files stay
        // in WindowsApps until it's removed for everyone.
        foreach (StorePackageInfo package in everyone)
        {
            if (IsListable(package) && seenFamilies.Add(package.FamilyName))
            {
                results.Add(ToItem(package, isProvisioned: false, installedForUser: false));
            }
        }

        return results;
    }

    internal static bool IsListable(StorePackageInfo package) =>
        !package.IsFramework
        && !package.IsResourcePackage
        && package.SignatureKind != StoreSignatureKind.System;

    private InstalledItem ToItem(StorePackageInfo package, bool isProvisioned, bool installedForUser)
    {
        string name = string.IsNullOrWhiteSpace(package.DisplayName) || package.DisplayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
            ? package.Name
            : package.DisplayName.Trim();

        return new InstalledItem
        {
            Id = "store:" + package.FamilyName,
            Name = name,
            Source = InstallSource.Store,
            Publisher = string.IsNullOrWhiteSpace(package.Publisher) ? null : package.Publisher.Trim(),
            Version = package.Version,
            InstallDate = package.InstalledDate is { } date && date.Year >= 2000 ? DateOnly.FromDateTime(date.LocalDateTime) : null,
            InstallLocation = package.InstalledPath,
            IconPath = StoreLogoResolver.Resolve(_fileSystem, package.LogoPath),
            Store = new StoreRegistration
            {
                PackageFullName = package.FullName,
                PackageFamilyName = package.FamilyName,
                IsProvisioned = isProvisioned,
                IsInstalledForUser = installedForUser,
            },
        };
    }
}
