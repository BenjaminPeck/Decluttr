using System.Text.RegularExpressions;
using Windows.Management.Deployment;

namespace Decluttr.Core.Uninstall;

/// <summary>Removes Store/MSIX packages through Windows. Behind an interface so the rules around it can be tested.</summary>
public interface IStorePackageRemoval
{
    /// <summary>
    /// Stops Windows adding the package to new accounts, then removes every version of it for
    /// every account. Windows deletes its files in WindowsApps itself. Needs admin.
    /// </summary>
    Task RemoveEverywhereAsync(string packageFullName, string packageFamilyName);
}

/// <summary>
/// The package's own removal, through Windows' package manager: Decluttr never deletes files in
/// WindowsApps itself, because Windows keeps a database of them and owns the folder.
/// </summary>
public sealed partial class StorePackageRemover : IStorePackageRemoval
{
    // ERROR_NOT_FOUND / package not found: it's already gone.
    private static readonly HashSet<int> NotFound = [unchecked((int)0x80073CF1), unchecked((int)0x80070490)];

    public async Task RemoveEverywhereAsync(string packageFullName, string packageFamilyName)
    {
        var manager = new PackageManager();
        try
        {
            if (manager.FindProvisionedPackages().Any(p => p.Id.FamilyName.Equals(packageFamilyName, StringComparison.OrdinalIgnoreCase)))
            {
                Check(await manager.DeprovisionPackageForAllUsersAsync(packageFamilyName).AsTask().ConfigureAwait(false));
            }

            var fullNames = manager.FindPackages(packageFamilyName).Select(p => p.Id.FullName)
                .Append(packageFullName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (string fullName in fullNames)
            {
                Check(await manager.RemovePackageAsync(fullName, RemovalOptions.RemoveForAllUsers).AsTask().ConfigureAwait(false));
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Windows only lets an administrator remove an app for every account. Run Decluttr as administrator.");
        }
    }

    private static void Check(DeploymentResult result)
    {
        if (result.ExtendedErrorCode is { } error && error.HResult != 0 && !NotFound.Contains(error.HResult))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.ErrorText) ? error.Message : result.ErrorText.Trim(), error);
        }
    }

    /// <summary>
    /// True for a well-formed package full name (Name_Version_Arch_ResourceId_PublisherId), the
    /// form WindowsApps folders are named in.
    /// </summary>
    public static bool IsPackageFullName(string name) => FullName().IsMatch(name);

    /// <summary>The family name (Name_PublisherId) of a package full name, or null if it isn't one.</summary>
    public static string? FamilyOf(string fullName)
    {
        Match match = FullName().Match(fullName);
        return match.Success ? match.Groups["name"].Value + "_" + match.Groups["publisher"].Value : null;
    }

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9.\-]{3,50})_\d+(\.\d+){3}_(x86|x64|arm|arm64|neutral)_[A-Za-z0-9.\-~]{0,30}_(?<publisher>[a-z0-9]{13})$", RegexOptions.CultureInvariant)]
    private static partial Regex FullName();
}
