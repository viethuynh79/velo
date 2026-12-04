using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Olaz.Core.Runtime;
using Windows.Storage.Streams;

namespace Olaz.App.Helpers;

/// <summary>
/// Loads remote Zalo CDN images (via <see cref="MediaLoader"/> with Zalo headers, disk cache &amp; DoH fallback),
/// local disk files, and raw PNG/SVG bytes into WinUI 3 <see cref="ImageSource"/> instances.
/// </summary>
public static class ImageCacheHelper
{
    private static readonly ConcurrentDictionary<string, byte[]> MemoryBytes = new(StringComparer.Ordinal);
    private const int MaxMemoryEntries = 250;

    public static async Task<ImageSource?> FromBytesAsync(byte[] bytes, bool isSvg = false)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);
            if (isSvg)
            {
                var svg = new SvgImageSource { RasterizePixelWidth = 512, RasterizePixelHeight = 512 };
                await svg.SetSourceAsync(ras);
                return svg;
            }
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ImageSource?> LoadUrlAsync(string? url, MediaLoader? loader)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        if (Path.IsPathRooted(url) && File.Exists(url))
        {
            try
            {
                var fileBytes = await File.ReadAllBytesAsync(url);
                return await FromBytesAsync(fileBytes, url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase));
            }
            catch { return null; }
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            return null;

        if (MemoryBytes.TryGetValue(url, out var cached))
            return await FromBytesAsync(cached);

        if (loader is not null)
        {
            try
            {
                var bytes = await loader.GetBytesAsync(uri);
                if (bytes.Length > 0)
                {
                    if (MemoryBytes.Count >= MaxMemoryEntries) MemoryBytes.Clear();
                    MemoryBytes[url] = bytes;
                    return await FromBytesAsync(bytes);
                }
            }
            catch { }
        }

        try
        {
            return new BitmapImage(uri);
        }
        catch
        {
            return null;
        }
    }
}
