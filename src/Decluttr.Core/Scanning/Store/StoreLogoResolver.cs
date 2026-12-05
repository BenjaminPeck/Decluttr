using System.IO.Abstractions;
using System.Text.RegularExpressions;

namespace Decluttr.Core.Scanning.Store;

/// <summary>
/// A package manifest names a logo like <c>Assets\StoreLogo.png</c>, but the package often ships only
/// scaled variants such as <c>StoreLogo.scale-100.png</c> or <c>StoreLogo.targetsize-48.png</c>.
/// This finds the file that actually exists, preferring ones close to 32-48 px.
/// </summary>
public static partial class StoreLogoResolver
{
    public static string? Resolve(IFileSystem fileSystem, string? logoPath)
    {
        if (string.IsNullOrWhiteSpace(logoPath))
        {
            return null;
        }

        try
        {
            if (fileSystem.File.Exists(logoPath))
            {
                return logoPath;
            }

            string? directory = fileSystem.Path.GetDirectoryName(logoPath);
            if (directory is null || !fileSystem.Directory.Exists(directory))
            {
                return null;
            }

            string stem = fileSystem.Path.GetFileNameWithoutExtension(logoPath);
            string extension = fileSystem.Path.GetExtension(logoPath);

            return fileSystem.Directory
                .EnumerateFiles(directory, $"{stem}.*{extension}")
                .Select(path => (Path: path, Score: Score(fileSystem.Path.GetFileName(path), stem)))
                .Where(c => c.Score is not null)
                .OrderBy(c => c.Score)
                .Select(c => c.Path)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Lower is better; null means "not a variant of this logo".</summary>
    private static int? Score(string fileName, string stem)
    {
        Match match = Qualifiers().Match(fileName);
        if (!match.Success || !match.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string qualifiers = match.Groups["q"].Value.ToLowerInvariant();
        int penalty = qualifiers.Contains("contrast") ? 1000 : 0; // High-contrast variants look wrong normally.
        penalty += qualifiers.Contains("altform-unplated") ? 0 : 1; // Unplated icons sit nicer on our rows.

        if (TargetSize().Match(qualifiers) is { Success: true } target)
        {
            return penalty + Math.Abs(int.Parse(target.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - 48);
        }

        if (Scale().Match(qualifiers) is { Success: true } scale)
        {
            // Store logos are 50 px at scale-100.
            int px = int.Parse(scale.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) / 2;
            return penalty + 100 + Math.Abs(px - 48);
        }

        return penalty + 500;
    }

    [GeneratedRegex(@"^(?<stem>[^.]+)\.(?<q>.+)\.[^.]+$")]
    private static partial Regex Qualifiers();

    [GeneratedRegex(@"targetsize-(\d+)")]
    private static partial Regex TargetSize();

    [GeneratedRegex(@"scale-(\d+)")]
    private static partial Regex Scale();
}
