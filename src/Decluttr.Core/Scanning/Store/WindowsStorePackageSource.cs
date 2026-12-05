using System.Runtime.InteropServices;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace Decluttr.Core.Scanning.Store;

/// <summary>Reads packages through the Windows PackageManager API. Read-only.</summary>
public sealed class WindowsStorePackageSource : IStorePackageSource
{
    public IReadOnlyList<StorePackageInfo> GetUserPackages()
    {
        var manager = new PackageManager();
        // An empty user SID means "the current user".
        return manager.FindPackagesForUser(string.Empty).Select(Describe).OfType<StorePackageInfo>().ToList();
    }

    public IReadOnlyList<StorePackageInfo> GetProvisionedPackages()
    {
        try
        {
            return new PackageManager().FindProvisionedPackages().Select(Describe).OfType<StorePackageInfo>().ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException)
        {
            return []; // Needs admin.
        }
    }

    public IReadOnlyList<StorePackageInfo> GetAllPackages()
    {
        try
        {
            return new PackageManager().FindPackages().Select(Describe).OfType<StorePackageInfo>().ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException)
        {
            return []; // Needs admin.
        }
    }

    private static StorePackageInfo? Describe(Package package)
    {
        try
        {
            PackageId id = package.Id;
            PackageVersion v = id.Version;
            return new StorePackageInfo
            {
                FullName = id.FullName,
                FamilyName = id.FamilyName,
                Name = id.Name,
                DisplayName = Safe(() => package.DisplayName),
                Publisher = Safe(() => package.PublisherDisplayName),
                Version = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}",
                InstalledDate = Safe<DateTimeOffset?>(() => package.InstalledDate),
                InstalledPath = Safe(() => package.InstalledPath),
                LogoPath = Safe(() => package.Logo?.LocalPath),
                IsFramework = package.IsFramework,
                IsResourcePackage = package.IsResourcePackage,
                SignatureKind = (StoreSignatureKind)(int)package.SignatureKind,
            };
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or UnauthorizedAccessException)
        {
            return null; // A broken or half-removed package; skip it.
        }
    }

    private static T? Safe<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or UnauthorizedAccessException or ArgumentException)
        {
            return default;
        }
    }
}
