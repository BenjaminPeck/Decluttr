namespace Decluttr.Core.Scanning.Store;

/// <summary>How a package is signed; mirrors Windows.ApplicationModel.PackageSignatureKind.</summary>
public enum StoreSignatureKind
{
    None,
    Developer,
    Enterprise,
    Store,
    System,
}

/// <summary>What Decluttr needs to know about one AppX/MSIX package, independent of the WinRT API.</summary>
public sealed record StorePackageInfo
{
    public required string FullName { get; init; }
    public required string FamilyName { get; init; }

    /// <summary>The package identity name, e.g. <c>Microsoft.WindowsCalculator</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The friendly name, e.g. "Calculator". May be empty or an unresolved <c>ms-resource:</c> string.</summary>
    public string? DisplayName { get; init; }

    public string? Publisher { get; init; }
    public string? Version { get; init; }
    public DateTimeOffset? InstalledDate { get; init; }
    public string? InstalledPath { get; init; }

    /// <summary>The logo path from the manifest; the file itself may only exist as scaled variants.</summary>
    public string? LogoPath { get; init; }

    public bool IsFramework { get; init; }
    public bool IsResourcePackage { get; init; }
    public StoreSignatureKind SignatureKind { get; init; }
}

/// <summary>Lists AppX/MSIX packages. Behind an interface so the scanner's rules can be tested.</summary>
public interface IStorePackageSource
{
    /// <summary>Packages installed for the current user.</summary>
    IReadOnlyList<StorePackageInfo> GetUserPackages();

    /// <summary>Packages provisioned for all new users. Needs admin; returns empty if not allowed.</summary>
    IReadOnlyList<StorePackageInfo> GetProvisionedPackages();

    /// <summary>
    /// Every package on the PC, for any account or none (Windows can keep a package's files after
    /// the last account removes it). Needs admin; returns empty if not allowed.
    /// </summary>
    IReadOnlyList<StorePackageInfo> GetAllPackages() => [];
}
