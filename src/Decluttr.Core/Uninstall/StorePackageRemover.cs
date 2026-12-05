using Windows.Management.Deployment;

namespace Decluttr.Core.Uninstall;

/// <summary>Removes a Store/MSIX package for the current user only (never for all users, never deprovisions).</summary>
public static class StorePackageRemover
{
    public static async Task RemoveAsync(string packageFullName)
    {
        var manager = new PackageManager();
        DeploymentResult result = await manager.RemovePackageAsync(packageFullName).AsTask().ConfigureAwait(false);
        if (result.ExtendedErrorCode is { } error && error.HResult != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.ErrorText) ? error.Message : result.ErrorText, error);
        }
    }
}
