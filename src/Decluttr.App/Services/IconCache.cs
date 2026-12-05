using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Decluttr.App.Services;

/// <summary>
/// Loads app icons on background threads (a few at a time) and hands back bitmaps on the UI thread.
/// Results are cached per file and index, including "no icon".
/// </summary>
public sealed class IconCache
{
    private const int IconSize = 32;

    private readonly ConcurrentDictionary<string, Task<IconPixels?>> _pixels = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _throttle = new(4);
    private readonly DispatcherQueue _dispatcher;

    public IconCache(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
    }

    /// <summary>Loads the icon and calls <paramref name="apply"/> on the UI thread if one was found.</summary>
    public async Task LoadAsync(string? path, int index, Action<ImageSource> apply, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (IsImageFile(path))
        {
            // Store logos are PNGs; XAML decodes those itself, off the UI thread.
            if (!cancellationToken.IsCancellationRequested && File.Exists(path))
            {
                _dispatcher.TryEnqueue(() => apply(new BitmapImage(new Uri(path)) { DecodePixelWidth = IconSize, DecodePixelType = DecodePixelType.Logical }));
            }

            return;
        }

        IconPixels? pixels = await _pixels.GetOrAdd($"{path}|{index}", _ => ExtractAsync(path, index)).ConfigureAwait(false);
        if (pixels is null || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _dispatcher.TryEnqueue(() => apply(ToBitmap(pixels)));
    }

    private async Task<IconPixels?> ExtractAsync(string path, int index)
    {
        await _throttle.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => IconExtractor.Extract(path, index, IconSize)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private static bool IsImageFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

    private static WriteableBitmap ToBitmap(IconPixels pixels)
    {
        var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);
        using (Stream stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(pixels.Bgra, 0, pixels.Bgra.Length);
        }

        bitmap.Invalidate();
        return bitmap;
    }
}
