using System.IO.Abstractions.TestingHelpers;
using Decluttr.Core.Models;
using Decluttr.Core.Scanning.Store;

namespace Decluttr.Core.Tests.Scanning;

public class StoreAppScannerTests
{
    private sealed class FakeSource(IReadOnlyList<StorePackageInfo> user, IReadOnlyList<StorePackageInfo>? provisioned = null) : IStorePackageSource
    {
        public IReadOnlyList<StorePackageInfo> GetUserPackages() => user;

        public IReadOnlyList<StorePackageInfo> GetProvisionedPackages() => provisioned ?? [];
    }

    private static StorePackageInfo Package(string name, string? displayName = null, bool framework = false, bool resource = false,
        StoreSignatureKind signature = StoreSignatureKind.Store, string? logo = null) => new()
    {
        FullName = $"{name}_1.0.0.0_x64__8wekyb3d8bbwe",
        FamilyName = $"{name}_8wekyb3d8bbwe",
        Name = name,
        DisplayName = displayName ?? name,
        Publisher = "Microsoft Corporation",
        Version = "1.0.0.0",
        InstalledDate = new DateTimeOffset(2025, 4, 2, 10, 0, 0, TimeSpan.Zero),
        InstalledPath = $@"C:\Program Files\WindowsApps\{name}_1.0.0.0_x64__8wekyb3d8bbwe",
        LogoPath = logo,
        IsFramework = framework,
        IsResourcePackage = resource,
        SignatureKind = signature,
    };

    private static IReadOnlyList<InstalledItem> Scan(IStorePackageSource source, MockFileSystem? fs = null) =>
        new StoreAppScanner(source, fs ?? new MockFileSystem()).Scan(CancellationToken.None);

    [Fact]
    public void MapsAPackageToAnItem()
    {
        InstalledItem item = Assert.Single(Scan(new FakeSource([Package("Microsoft.WindowsCalculator", "Calculator")])));

        Assert.Equal("store:Microsoft.WindowsCalculator_8wekyb3d8bbwe", item.Id);
        Assert.Equal("Calculator", item.Name);
        Assert.Equal(InstallSource.Store, item.Source);
        Assert.Equal("Microsoft Corporation", item.Publisher);
        Assert.Equal("1.0.0.0", item.Version);
        Assert.Equal(new DateOnly(2025, 4, 2), item.InstallDate);
        Assert.Equal(@"C:\Program Files\WindowsApps\Microsoft.WindowsCalculator_1.0.0.0_x64__8wekyb3d8bbwe", item.InstallLocation);
        Assert.Equal("Microsoft.WindowsCalculator_1.0.0.0_x64__8wekyb3d8bbwe", item.Store!.PackageFullName);
        Assert.True(item.Store.IsInstalledForUser);
        Assert.False(item.Store.IsProvisioned);
    }

    [Fact]
    public void SkipsFrameworksResourcePacksAndSystemPackages()
    {
        var source = new FakeSource(
        [
            Package("Microsoft.VCLibs.140.00", framework: true),
            Package("Microsoft.LanguageExperiencePackfr-FR", resource: true),
            Package("Microsoft.Windows.ShellExperienceHost", signature: StoreSignatureKind.System),
            Package("Contoso.App"),
        ]);

        Assert.Equal("Contoso.App", Assert.Single(Scan(source)).Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ms-resource:AppName")]
    public void FallsBackToIdentityName_WhenDisplayNameIsUnusable(string displayName)
    {
        Assert.Equal("Contoso.Notes", Assert.Single(Scan(new FakeSource([Package("Contoso.Notes", displayName)]))).Name);
    }

    [Fact]
    public void MarksProvisionedPackages_AndAddsProvisionedOnlyOnes()
    {
        var source = new FakeSource(
            user: [Package("Microsoft.BingNews")],
            provisioned: [Package("Microsoft.BingNews"), Package("Microsoft.XboxApp"), Package("Microsoft.VCLibs", framework: true)]);

        var items = Scan(source).ToDictionary(i => i.Name);

        Assert.Equal(2, items.Count);
        Assert.True(items["Microsoft.BingNews"].Store!.IsProvisioned);
        Assert.True(items["Microsoft.BingNews"].Store!.IsInstalledForUser);
        Assert.True(items["Microsoft.XboxApp"].Store!.IsProvisioned);
        Assert.False(items["Microsoft.XboxApp"].Store!.IsInstalledForUser);
    }

    [Fact]
    public void ListsEachFamilyOnce()
    {
        var source = new FakeSource([Package("Contoso.App"), Package("Contoso.App")]);
        Assert.Single(Scan(source));
    }

    [Fact]
    public void ResolvesScaledLogoVariant()
    {
        const string dir = @"C:\Program Files\WindowsApps\Contoso\Assets";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$@"{dir}\StoreLogo.scale-100.png"] = new(""),
            [$@"{dir}\StoreLogo.scale-200.png"] = new(""),
            [$@"{dir}\StoreLogo.scale-100_contrast-black.png"] = new(""),
            [$@"{dir}\Other.scale-100.png"] = new(""),
        });

        var item = Assert.Single(Scan(new FakeSource([Package("Contoso.App", logo: $@"{dir}\StoreLogo.png")]), fs));

        Assert.Equal($@"{dir}\StoreLogo.scale-100.png", item.IconPath);
    }
}

public class StoreLogoResolverTests
{
    private const string Dir = @"C:\App\Assets";

    private static string? Resolve(params string[] files)
    {
        var fs = new MockFileSystem(files.ToDictionary(f => $@"{Dir}\{f}", _ => new MockFileData("")));
        fs.AddDirectory(Dir);
        return StoreLogoResolver.Resolve(fs, $@"{Dir}\Logo.png");
    }

    [Fact]
    public void ReturnsTheExactFile_WhenItExists() => Assert.Equal($@"{Dir}\Logo.png", Resolve("Logo.png", "Logo.scale-100.png"));

    [Fact]
    public void PrefersTargetSizeNear48() =>
        Assert.Equal($@"{Dir}\Logo.targetsize-48.png", Resolve("Logo.targetsize-16.png", "Logo.targetsize-48.png", "Logo.targetsize-256.png", "Logo.scale-100.png"));

    [Fact]
    public void AvoidsHighContrastVariants() =>
        Assert.Equal($@"{Dir}\Logo.scale-200.png", Resolve("Logo.scale-100_contrast-white.png", "Logo.scale-200.png"));

    [Fact]
    public void ReturnsNull_WhenNoVariantExists() => Assert.Null(Resolve("Different.scale-100.png"));

    [Fact]
    public void ReturnsNull_ForMissingFolderOrPath()
    {
        Assert.Null(StoreLogoResolver.Resolve(new MockFileSystem(), @"C:\Nope\Logo.png"));
        Assert.Null(StoreLogoResolver.Resolve(new MockFileSystem(), null));
    }
}
