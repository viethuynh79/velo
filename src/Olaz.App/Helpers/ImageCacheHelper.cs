using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Olaz.Core.Runtime;
using Windows.Storage.Streams;

namespace Olaz.App.Helpers;

/// <summary>
/// High-performance image loader &amp; decoded <see cref="ImageSource"/> LRU cache for Velo:
/// - Synchronous O(1) hit via <see cref="TryGetCached"/> eliminates avatar flicker on virtualized recycling.
/// - Downscales decoded bitmaps via <see cref="BitmapImage.DecodePixelWidth"/> to keep VRAM &amp; UI decode latency minimal.
/// - Deduplicates concurrent network/disk reads for identical URLs across messages &amp; rows.
/// </summary>
public static class ImageCacheHelper
{
    private const int MaxDecodedEntries = 450;
    private const int MaxRawByteEntries = 200;

    private static readonly Dictionary<string, ImageSource> DecodedCache = new(StringComparer.Ordinal);
    private static readonly Queue<string> DecodedOrder = new();
    private static readonly ConcurrentDictionary<string, byte[]> RawBytes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<byte[]?>> InFlight = new(StringComparer.Ordinal);
    private static long _hits;
    private static long _misses;

    public static (long Hits, long Misses, int DecodedEntries) GetStats() =>
        (Interlocked.Read(ref _hits), Interlocked.Read(ref _misses), DecodedCache.Count);

    private static string CacheKey(string url, int decodePixelWidth) =>
        decodePixelWidth > 0 ? $"{decodePixelWidth}|{url}" : url;

    /// <summary>
    /// Fast UI-thread synchronous cache check so recycled rows display avatars on frame 0 with zero flicker.
    /// </summary>
    public static ImageSource? TryGetCached(string? url, int decodePixelWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (DecodedCache.TryGetValue(CacheKey(url, decodePixelWidth), out var src))
        {
            Interlocked.Increment(ref _hits);
            return src;
        }
        return null;
    }

    public static async Task<ImageSource?> FromBytesAsync(byte[] bytes, bool isSvg = false, int decodePixelWidth = 0)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);
            if (isSvg)
            {
                var svg = new SvgImageSource { RasterizePixelWidth = decodePixelWidth > 0 ? decodePixelWidth : 512, RasterizePixelHeight = decodePixelWidth > 0 ? decodePixelWidth : 512 };
                await svg.SetSourceAsync(ras);
                return svg;
            }
            var bmp = new BitmapImage();
            if (decodePixelWidth > 0)
            {
                bmp.DecodePixelType = DecodePixelType.Logical;
                bmp.DecodePixelWidth = decodePixelWidth;
            }
            await bmp.SetSourceAsync(ras);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ImageSource?> LoadUrlAsync(string? url, MediaLoader? loader, int decodePixelWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var key = CacheKey(url, decodePixelWidth);
        if (DecodedCache.TryGetValue(key, out var hit))
        {
            Interlocked.Increment(ref _hits);
            return hit;
        }
        Interlocked.Increment(ref _misses);

        byte[]? bytes = null;
        var isSvg = url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);

        if (Path.IsPathRooted(url))
        {
            if (File.Exists(url))
            {
                try { bytes = await File.ReadAllBytesAsync(url).ConfigureAwait(true); } catch { return null; }
            }
            else
            {
                return null;
            }
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            if (!RawBytes.TryGetValue(url, out bytes))
            {
                bytes = await FetchDeduplicatedAsync(url, uri, loader).ConfigureAwait(true);
            }
        }
        else
        {
            return null;
        }

        if (bytes is not { Length: > 0 }) return null;

        // Re-check decoded cache in case another caller decoded it while we awaited bytes
        if (DecodedCache.TryGetValue(key, out hit))
            return hit;

        var img = await FromBytesAsync(bytes, isSvg, decodePixelWidth);
        if (img is not null)
        {
            StoreDecoded(key, img);
        }
        return img;
    }

    private static Task<byte[]?> FetchDeduplicatedAsync(string url, Uri uri, MediaLoader? loader)
    {
        return InFlight.GetOrAdd(url, _ => FetchBytesInternalAsync(url, uri, loader));
    }

    private static async Task<byte[]?> FetchBytesInternalAsync(string url, Uri uri, MediaLoader? loader)
    {
        try
        {
            if (loader is null) return null;
            var data = await loader.GetBytesAsync(uri).ConfigureAwait(false);
            if (data.Length > 0)
            {
                if (RawBytes.Count >= MaxRawByteEntries) RawBytes.Clear();
                RawBytes[url] = data;
                return data;
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            InFlight.TryRemove(url, out _);
        }
    }

    private static void StoreDecoded(string key, ImageSource source)
    {
        if (DecodedCache.ContainsKey(key)) return;
        while (DecodedOrder.Count >= MaxDecodedEntries && DecodedOrder.TryDequeue(out var oldest))
            DecodedCache.Remove(oldest);
        DecodedCache[key] = source;
        DecodedOrder.Enqueue(key);
    }
}
