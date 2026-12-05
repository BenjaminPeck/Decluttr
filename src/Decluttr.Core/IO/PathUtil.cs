namespace Decluttr.Core.IO;

/// <summary>Path comparisons that respect whole folder names and ignore case, quotes and trailing slashes.</summary>
public static class PathUtil
{
    /// <summary>Trims whitespace and quotes, uses backslashes, and drops a trailing backslash (except on <c>C:\</c>).</summary>
    public static string Normalize(string path)
    {
        string trimmed = path.Trim().Trim('"').Replace('/', '\\');
        return trimmed.Length > 3 ? trimmed.TrimEnd('\\') : trimmed;
    }

    public static bool AreSame(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True if <paramref name="path"/> is <paramref name="root"/> or inside it (whole folder names only).</summary>
    public static bool IsSameOrUnder(string path, string root) => AreSame(path, root) || IsStrictlyUnder(path, root);

    /// <summary>True if <paramref name="path"/> is inside <paramref name="root"/> but not the same folder.</summary>
    public static bool IsStrictlyUnder(string path, string root)
    {
        string p = Normalize(path);
        string r = Normalize(root);
        string prefix = r.EndsWith('\\') ? r : r + "\\";
        return p.Length > prefix.Length && p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for <c>C:\</c>, <c>C:</c>, <c>\\server\share</c> and similar whole-volume paths.</summary>
    public static bool IsVolumeRoot(string path)
    {
        string p = Normalize(path);
        if (p.Length <= 3)
        {
            return true;
        }

        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\server\share has exactly one separator after the server name.
            return p[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length <= 2;
        }

        return false;
    }
}
