using System.Runtime.InteropServices;

namespace Decluttr.App.Services;

/// <summary>Raw icon pixels: premultiplied BGRA, top-down, ready for a WriteableBitmap.</summary>
public sealed record IconPixels(int Width, int Height, byte[] Bgra);

/// <summary>
/// Extracts an icon from an exe, dll or ico file with the Windows shell, without touching the UI thread.
/// </summary>
public static class IconExtractor
{
    /// <summary>Returns the icon at <paramref name="index"/> in <paramref name="path"/>, or null if there isn't one.</summary>
    public static IconPixels? Extract(string path, int index, int size)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        // nIconSize: low word = large icon size, high word = small icon size.
        uint sizes = (uint)(size & 0xFFFF) | ((uint)16 << 16);
        if (SHDefExtractIconW(path, index, 0, out nint large, out nint small, sizes) != 0 || large == 0)
        {
            if (small != 0)
            {
                DestroyIcon(small);
            }

            return null;
        }

        try
        {
            return ToPixels(large);
        }
        finally
        {
            DestroyIcon(large);
            if (small != 0)
            {
                DestroyIcon(small);
            }
        }
    }

    private static IconPixels? ToPixels(nint icon)
    {
        if (!GetIconInfo(icon, out ICONINFO info))
        {
            return null;
        }

        try
        {
            if (info.hbmColor == 0 || GetObjectW(info.hbmColor, Marshal.SizeOf<BITMAP>(), out BITMAP bitmap) == 0)
            {
                return null; // Monochrome icon; rare enough to skip.
            }

            int width = bitmap.bmWidth;
            int height = Math.Abs(bitmap.bmHeight);
            byte[] pixels = ReadBits(info.hbmColor, width, height);
            if (pixels.Length == 0)
            {
                return null;
            }

            bool hasAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            if (!hasAlpha)
            {
                // Old-style icon: transparency comes from the AND mask (white = transparent).
                byte[] mask = info.hbmMask != 0 ? ReadBits(info.hbmMask, width, height) : [];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    bool transparent = mask.Length == pixels.Length && mask[i] != 0;
                    pixels[i + 3] = transparent ? (byte)0 : (byte)255;
                }
            }

            // Icon bitmaps hold straight alpha; WriteableBitmap wants premultiplied.
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte a = pixels[i + 3];
                if (a == 255)
                {
                    continue;
                }

                pixels[i] = (byte)(pixels[i] * a / 255);
                pixels[i + 1] = (byte)(pixels[i + 1] * a / 255);
                pixels[i + 2] = (byte)(pixels[i + 2] * a / 255);
            }

            return new IconPixels(width, height, pixels);
        }
        finally
        {
            if (info.hbmColor != 0)
            {
                DeleteObject(info.hbmColor);
            }

            if (info.hbmMask != 0)
            {
                DeleteObject(info.hbmMask);
            }
        }
    }

    private static byte[] ReadBits(nint hBitmap, int width, int height)
    {
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // negative = top-down rows
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        byte[] buffer = new byte[width * height * 4];
        nint dc = GetDC(0);
        try
        {
            int lines = GetDIBits(dc, hBitmap, 0, (uint)height, buffer, ref header, 0);
            return lines == height ? buffer : [];
        }
        finally
        {
            ReleaseDC(0, dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIconW(string pszIconFile, int iIndex, uint uFlags, out nint phiconLarge, out nint phiconSmall, uint nIconSize);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(nint hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("gdi32.dll")]
    private static extern int GetObjectW(nint h, int c, out BITMAP pv);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);
}
