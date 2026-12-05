using System.IO.Abstractions;
using System.Text.RegularExpressions;
using Decluttr.Core.Models;
using Decluttr.Core.Protection;
using Decluttr.Core.Scanning;

namespace Decluttr.Core.Uninstall;

public enum UninstallKind
{
    /// <summary>Run a program (an uninstaller or a package manager command).</summary>
    Command,

    /// <summary>Remove a Store/MSIX package for every account through Windows' package manager.</summary>
    StorePackage,

    /// <summary>
    /// Edge's own uninstaller, run with <see cref="EdgeUnlock"/>: the region and Edge's
    /// AllowUninstall switch are changed while it runs, then put back.
    /// </summary>
    EdgeUnlocked,
}

/// <summary>Exactly how one item will be removed. Shown to the user before anything runs.</summary>
public sealed record UninstallPlan
{
    public required InstalledItem Item { get; init; }

    public required UninstallKind Kind { get; init; }

    /// <summary>Plain-language summary, e.g. "Runs its uninstaller quietly".</summary>
    public required string Description { get; init; }

    /// <summary>The program to run (full path) for <see cref="UninstallKind.Command"/>.</summary>
    public string? Program { get; init; }

    /// <summary>The arguments, already quoted, for <see cref="UninstallKind.Command"/>.</summary>
    public string Arguments { get; init; } = string.Empty;

    /// <summary>Runs without a window (console tools and quiet uninstallers).</summary>
    public bool IsQuiet { get; init; }

    /// <summary>For <see cref="UninstallKind.StorePackage"/>.</summary>
    public string? PackageFullName { get; init; }

    /// <summary>For <see cref="UninstallKind.StorePackage"/>.</summary>
    public string? PackageFamilyName { get; init; }

    /// <summary>Something to know before removing it, shown in the confirmation. Null when there's nothing.</summary>
    public string? Warning { get; init; }

    /// <summary>
    /// For <see cref="UninstallKind.EdgeUnlocked"/>: what Decluttr removes itself if Edge's uninstaller
    /// refuses. Shown in full in the confirmation; nothing else is touched.
    /// </summary>
    public EdgeRemovalTargets? EdgeTargets { get; init; }

    /// <summary>What will run, as shown in the confirmation.</summary>
    public string DisplayCommand => Kind == UninstallKind.StorePackage
        ? "Remove package " + PackageFullName + " for every account"
        : CommandLine.Build(Program!, Arguments);
}

/// <summary>Either a plan, or the reason the item can't be removed (yet).</summary>
public sealed record PlanResult(UninstallPlan? Plan, string? NotPossibleReason)
{
    public static PlanResult Ok(UninstallPlan plan) => new(plan, null);

    public static PlanResult No(string reason) => new(null, reason);
}

/// <summary>
/// Decides how to remove each item, always with the item's own uninstall mechanism: the
/// uninstaller registered with Windows, Windows' package manager for Store apps, or the package
/// manager that installed it. Decluttr itself deletes nothing here.
/// </summary>
public sealed partial class UninstallPlanner
{
    private readonly IFileSystem _fileSystem;
    private readonly ScanEnvironment _environment;
    private readonly ProtectionService _protection;
    private readonly string _system32;
    private readonly EdgeDirectRemoval? _edgeRemoval;

    public UninstallPlanner(IFileSystem fileSystem, ScanEnvironment environment, ProtectionService protection, EdgeDirectRemoval? edgeRemoval = null)
    {
        _fileSystem = fileSystem;
        _environment = environment;
        _protection = protection;
        _edgeRemoval = edgeRemoval;
        _system32 = Path.Combine(environment.WindowsDirectory, "System32");
    }

    /// <param name="forConfirmation">
    /// True when the user is about to confirm: Edge's plan then also lists what the direct removal
    /// would touch, which reads the disk and registry, so it isn't done for every scan.
    /// </param>
    public PlanResult Plan(InstalledItem item, bool forConfirmation = false)
    {
        if (_protection.Check(item) is { } protection)
        {
            return PlanResult.No("Protected: " + protection.Reason);
        }

        return item.Source switch
        {
            InstallSource.Win32 when forConfirmation => WithEdgeTargets(WithWarning(PlanWin32(item))),
            InstallSource.Win32 => WithWarning(PlanWin32(item)),
            InstallSource.Store => PlanStore(item),
            InstallSource.Path => PlanResult.No("A loose program has no uninstaller. Right-click it and choose Remove… to review and delete its file."),
            _ => PlanPackage(item),
        };
    }

    /// <summary>
    /// Apps Windows hides the Uninstall button for can still be removed, but say so first. Edge's
    /// uninstaller refuses outside the EEA, so it runs unlocked (see <see cref="EdgeUnlock"/>).
    /// </summary>
    private static PlanResult WithWarning(PlanResult result)
    {
        if (result.Plan is not { } plan)
        {
            return result;
        }

        InstalledItem item = plan.Item;
        if (IsEdge(item) && plan.Kind == UninstallKind.Command
            && Path.GetFileName(plan.Program ?? string.Empty).Equals("setup.exe", StringComparison.OrdinalIgnoreCase))
        {
            string args = plan.Arguments.Contains("--force-uninstall", StringComparison.OrdinalIgnoreCase)
                ? plan.Arguments
                : (plan.Arguments + " --force-uninstall").Trim();
            return PlanResult.Ok(plan with
            {
                Kind = UninstallKind.EdgeUnlocked,
                Arguments = args,
                IsQuiet = true,
                Description = "Runs Edge's own uninstaller with your region set to Ireland, then puts it back. If Edge still refuses, Decluttr removes it directly",
                Warning = "Microsoft only lets Edge be uninstalled in the EEA. While its uninstaller runs (a few seconds), Decluttr sets your region (and this PC's "
                    + "device region, if Windows allows it) to Ireland and turns on Edge's AllowUninstall switch, then puts them all back, even if something fails. "
                    + "If Edge's uninstaller still refuses, Decluttr closes Edge and removes the items listed below itself, backing up each registry key to a .reg file first; "
                    + "files in use are deleted at the next restart. Once Edge is gone, Decluttr sets Microsoft's policies that stop Edge Update and Windows Update reinstalling it. "
                    + "Some Windows links (Help, Widgets) will open in your default browser or stop working. If Edge is your default browser, choose another in Settings › Default apps. "
                    + "WebView2, Edge Update and your Edge profile are kept.",
            });
        }

        string? warning = item.Win32?.NoRemove == true
            ? "This app asked Windows to hide its Uninstall button. Decluttr uses its own uninstaller anyway, which may refuse."
            : null;
        return warning is null ? result : PlanResult.Ok(plan with { Warning = warning });
    }

    /// <summary>Works out, before anything runs, exactly what the direct Edge removal would touch.</summary>
    private PlanResult WithEdgeTargets(PlanResult result)
    {
        if (result.Plan is not { Kind: UninstallKind.EdgeUnlocked } plan || _edgeRemoval is null)
        {
            return result;
        }

        try
        {
            return PlanResult.Ok(plan with { EdgeTargets = _edgeRemoval.Inspect() });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return result; // Only Edge's own uninstaller is tried then.
        }
    }

    private static bool IsEdge(InstalledItem item) =>
        item.Source == InstallSource.Win32 && item.Name.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase);

    private PlanResult PlanWin32(InstalledItem item)
    {
        Win32Registration? reg = item.Win32;
        if (reg is null)
        {
            return PlanResult.No("No uninstall information.");
        }

        // Windows Installer: always "/x" (remove). Registered strings often say "/I" (modify/repair).
        string? productCode = reg.ProductCode ?? MsiProductCode(reg.UninstallString);
        if (productCode is not null && (reg.IsWindowsInstaller || IsMsiexec(reg.UninstallString)))
        {
            return PlanResult.Ok(new UninstallPlan
            {
                Item = item,
                Kind = UninstallKind.Command,
                Description = "Removes it with Windows Installer, showing progress",
                Program = Path.Combine(_system32, "msiexec.exe"),
                Arguments = $"/x {productCode} /passive /norestart",
                IsQuiet = false, // /passive shows a progress bar and needs no clicks.
            });
        }

        // The user chose quiet uninstalls where the app supports them.
        if (CommandLine.Split(reg.QuietUninstallString) is var (quietProgram, quietArgs) && FileExists(quietProgram))
        {
            return PlanResult.Ok(new UninstallPlan
            {
                Item = item,
                Kind = UninstallKind.Command,
                Description = "Runs its uninstaller quietly",
                Program = quietProgram,
                Arguments = quietArgs,
                IsQuiet = true,
            });
        }

        if (CommandLine.Split(reg.UninstallString) is not var (program, args))
        {
            return PlanResult.No("It doesn't register an uninstaller.");
        }

        if (!FileExists(program))
        {
            return PlanResult.No("Its uninstaller is missing: " + program);
        }

        return PlanResult.Ok(new UninstallPlan
        {
            Item = item,
            Kind = UninstallKind.Command,
            Description = "Opens its uninstaller (you may need to click through it)",
            Program = program,
            Arguments = args,
        });
    }

    private static PlanResult PlanStore(InstalledItem item)
    {
        if (item.Store is not { } store)
        {
            return PlanResult.No("No package information.");
        }

        // Removed for every account, and no longer added to new ones: removing it for one account
        // leaves its files in WindowsApps while any other account (or new-account setup) uses it.
        return PlanResult.Ok(new UninstallPlan
        {
            Item = item,
            Kind = UninstallKind.StorePackage,
            Description = "Removes the app for every account on this PC and stops Windows adding it to new ones",
            PackageFullName = store.PackageFullName,
            PackageFamilyName = store.PackageFamilyName,
        });
    }

    private PlanResult PlanPackage(InstalledItem item)
    {
        if (item.Package is not { } package)
        {
            return PlanResult.No("No package information.");
        }

        if (!SafePackageId().IsMatch(package.PackageId))
        {
            return PlanResult.No("Its package name has unexpected characters, so Decluttr won't pass it to a command.");
        }

        string id = package.PackageId;
        return package.Manager switch
        {
            InstallSource.Winget => Tool(item, package.ToolPath, "winget",
                ["uninstall", "--id", id, "--exact", "--silent", "--disable-interactivity", "--accept-source-agreements"]),
            InstallSource.Chocolatey => Tool(item,
                Path.Combine(_environment.Variable("ChocolateyInstall") ?? Path.Combine(_environment.ProgramData, "chocolatey"), "bin", "choco.exe"),
                "Chocolatey", ["uninstall", id, "-y"]),
            InstallSource.Scoop => Tool(item, _environment.FindOnPath(_fileSystem, "scoop"), "Scoop",
                package.Scope == "global" ? ["uninstall", id, "--global"] : ["uninstall", id]),
            InstallSource.Npm => Tool(item, package.ToolPath, "npm", ["uninstall", "-g", id]),
            InstallSource.Pip => Tool(item, package.ToolPath, "pip", ["-m", "pip", "uninstall", "-y", id]),
            InstallSource.DotnetTool => Tool(item, package.ToolPath, ".NET", ["tool", "uninstall", "-g", id]),
            _ => PlanResult.No("Decluttr doesn't know how to remove this yet."),
        };
    }

    private PlanResult Tool(InstalledItem item, string? tool, string managerName, string[] arguments)
    {
        if (tool is null || !FileExists(tool))
        {
            return PlanResult.No($"Couldn't find {managerName} to remove it with.");
        }

        string extension = Path.GetExtension(tool).ToLowerInvariant();
        string program = tool;
        string args = CommandLine.Join(arguments);

        // .cmd/.bat shims (npm.cmd, scoop.cmd) need cmd.exe. The arguments were checked above,
        // so they can't contain characters cmd would treat specially.
        if (extension is ".cmd" or ".bat")
        {
            program = Path.Combine(_system32, "cmd.exe");
            args = "/d /s /c \"" + CommandLine.Build(tool, args) + "\"";
        }
        else if (extension == ".ps1")
        {
            return PlanResult.No($"{managerName} is a PowerShell script here; Decluttr doesn't run those.");
        }

        return PlanResult.Ok(new UninstallPlan
        {
            Item = item,
            Kind = UninstallKind.Command,
            Description = $"Removes it with {managerName}",
            Program = program,
            Arguments = args,
            IsQuiet = true,
        });
    }

    private static bool IsMsiexec(string? commandLine) =>
        CommandLine.Split(commandLine) is var (program, _)
        && Path.GetFileNameWithoutExtension(program).Equals("msiexec", StringComparison.OrdinalIgnoreCase);

    internal static string? MsiProductCode(string? commandLine)
    {
        if (!IsMsiexec(commandLine))
        {
            return null;
        }

        Match match = ProductCodeInText().Match(commandLine!);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    private bool FileExists(string path)
    {
        try
        {
            if (_fileSystem.File.Exists(path))
            {
                return true;
            }

            // "msiexec.exe" or "rundll32.exe" without a folder: look in System32 like Windows does.
            return !Path.IsPathRooted(path) && _fileSystem.File.Exists(Path.Combine(_system32, path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Letters, digits and <c>@ / . _ + -</c> only (npm scopes may start with <c>@</c>): nothing a shell treats specially, and never starting with <c>-</c>.</summary>
    [GeneratedRegex(@"^@?[A-Za-z0-9][A-Za-z0-9@/._+\-]*$")]
    private static partial Regex SafePackageId();

    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex ProductCodeInText();
}
