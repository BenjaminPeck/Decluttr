using System.Globalization;

namespace Decluttr.Core.Formatting;

/// <summary>
/// Formats byte counts for display, using binary units (1 KB = 1024 bytes),
/// matching how Windows Explorer reports sizes.
/// </summary>
public static class ByteSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    /// <summary>
    /// Formats <paramref name="bytes"/> as e.g. "512 B", "1.5 KB", "12.4 GB".
    /// Values under 1 KB are whole bytes; larger values show one decimal place
    /// (dropped when it is zero, so 1024 bytes is "1 KB").
    /// </summary>
    public static string Format(long bytes, IFormatProvider? provider = null)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Size cannot be negative.");
        }

        provider ??= CultureInfo.CurrentCulture;

        if (bytes < 1024)
        {
            return string.Format(provider, "{0} B", bytes);
        }

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // Rounding can push e.g. 1023.96 KB up to "1024 KB"; carry it to the next unit.
        double rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        if (rounded >= 1024 && unit < Units.Length - 1)
        {
            rounded = Math.Round(rounded / 1024, 1, MidpointRounding.AwayFromZero);
            unit++;
        }

        return string.Format(provider, "{0:0.#} {1}", rounded, Units[unit]);
    }
}
