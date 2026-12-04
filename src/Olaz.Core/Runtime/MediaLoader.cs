using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Olaz.Core.Runtime;

/// <summary>
/// Cached media downloader with DNS-over-HTTPS fallback (Cloudflare / Google DoH) for Zalo CDN hosts
/// (<c>*.zadn.vn</c>, <c>*.zdn.vn</c>, <c>*.zaloapp.com</c>, <c>*.zalo.me</c>) when ISP DNS fails.
/// </summary>
public sealed class MediaLoader : IDisposable
{
    public sealed class LoadException(string kind, int httpStatus = 0, string? message = null)
        : Exception(message ?? (httpStatus > 0 ? $"HTTP {httpStatus}" : kind))
    {
        public string Kind { get; } = kind; // "http", "hostNotFound", "timedOut", "badURL", "tooLarge"
        public int HttpStatus { get; } = httpStatus;
    }

    public const long MaxFileBytes = 1024L * 1024 * 1024; // 1 GB
    private static readonly string[] DohAllowedSuffixes = ["zadn.vn", "zdn.vn", "zalo.me", "zaloapp.com", "z-cdn.me"];

    private readonly PersistentCookieJar _cookies;
    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (IPAddress Ip, DateTimeOffset Expires)> _dohCache = new(StringComparer.OrdinalIgnoreCase);

    public MediaLoader(PersistentCookieJar cookies, string? cacheDir = null)
    {
        _cookies = cookies;
        _cacheDir = cacheDir ?? Path.Combine(ZaloPlatform.DefaultAppRoot, "cache", "media");
        Directory.CreateDirectory(_cacheDir);

        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            ConnectCallback = ConnectWithDohFallbackAsync
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public string CacheDir => _cacheDir;

    public async Task<byte[]> GetBytesAsync(Uri url, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var cachePath = CachePathFor(url);
        if (File.Exists(cachePath))
        {
            try { return await File.ReadAllBytesAsync(cachePath, ct).ConfigureAwait(false); } catch { }
        }

        var data = await FetchBytesCoreAsync(url, headers: null, maxBytes: 64L << 20, timeout ?? TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
        try
        {
            var tmp = cachePath + ".tmp";
            await File.WriteAllBytesAsync(tmp, data, ct).ConfigureAwait(false);
            File.Move(tmp, cachePath, overwrite: true);
        }
        catch { }
        return data;
    }

    public async Task<string> GetLocalFileAsync(Uri url, CancellationToken ct = default)
    {
        var cachePath = CachePathFor(url);
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
            return cachePath;

        var tmp = cachePath + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await DownloadToFileAsync(url, tmp, headers: null, maxBytes: MaxFileBytes, timeout: TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            File.Move(tmp, cachePath, overwrite: true);
            return cachePath;
        }
        catch
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    public async Task<string> DownloadWithHeadersAsync(
        Uri url,
        Dictionary<string, string> headers,
        long maxBytes,
        TimeSpan? ttfb,
        string tempDir,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(tempDir);
        var tmp = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".raw");
        try
        {
            await DownloadToFileAsync(url, tmp, headers, maxBytes, ttfb ?? TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            return tmp;
        }
        catch
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    private async Task<byte[]> FetchBytesCoreAsync(
        Uri url,
        Dictionary<string, string>? headers,
        long maxBytes,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        using var req = BuildRequest(url, headers, isImage: true);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LoadException("timedOut"); }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException) { throw new LoadException("hostNotFound", 0, ex.Message); }

        using (resp)
        {
            var code = (int)resp.StatusCode;
            if (code < 200 || code >= 300) throw new LoadException("http", code);
            if (resp.Content.Headers.ContentLength > maxBytes) throw new LoadException("tooLarge");
            var bytes = await resp.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            if (bytes.Length > maxBytes) throw new LoadException("tooLarge");
            return bytes;
        }
    }

    private async Task DownloadToFileAsync(
        Uri url,
        string destination,
        Dictionary<string, string>? headers,
        long maxBytes,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        using var req = BuildRequest(url, headers, isImage: false);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LoadException("timedOut"); }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException) { throw new LoadException("hostNotFound", 0, ex.Message); }

        using (resp)
        {
            var code = (int)resp.StatusCode;
            if (code < 200 || code >= 300) throw new LoadException("http", code);
            if (resp.Content.Headers.ContentLength > maxBytes) throw new LoadException("tooLarge");

            await using var input = await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            var buf = new byte[65536];
            long total = 0;
            int n;
            while ((n = await input.ReadAsync(buf, linked.Token).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > maxBytes) throw new LoadException("tooLarge");
                await output.WriteAsync(buf.AsMemory(0, n), linked.Token).ConfigureAwait(false);
            }
        }
    }

    private HttpRequestMessage BuildRequest(Uri url, Dictionary<string, string>? headers, bool isImage)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers is not null)
        {
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        }
        NetworkProxy.ApplyWindowsZaloHeaders(req, url, ClientFingerprint.UserAgent, _cookies, isImage);
        return req;
    }

    private string CachePathFor(Uri url)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));
        return Path.Combine(_cacheDir, hash);
    }

    private async ValueTask<Stream> ConnectWithDohFallbackAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        try
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(host, port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (SocketException) when (IsZaloHost(host))
        {
            var ip = await ResolveOverHttpsAsync(host, ct).ConfigureAwait(false)
                     ?? throw new SocketException((int)SocketError.HostNotFound);
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(ip, port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
    }

    private static bool IsZaloHost(string host)
    {
        var h = host.ToLowerInvariant();
        return DohAllowedSuffixes.Any(s => h == s || h.EndsWith("." + s, StringComparison.Ordinal));
    }

    private async Task<IPAddress?> ResolveOverHttpsAsync(string host, CancellationToken ct)
    {
        if (_dohCache.TryGetValue(host, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Ip;

        using var dohClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        foreach (var endpoint in new[]
                 {
                     $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A",
                     $"https://8.8.8.8/resolve?name={Uri.EscapeDataString(host)}&type=A"
                 })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
                req.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
                using var resp = await dohClient.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (!doc.RootElement.TryGetProperty("Answer", out var answers)) continue;
                foreach (var ans in answers.EnumerateArray())
                {
                    if (ans.TryGetProperty("type", out var t) && t.GetInt32() == 1 &&
                        ans.TryGetProperty("data", out var d) && IPAddress.TryParse(d.GetString(), out var ip))
                    {
                        _dohCache[host] = (ip, DateTimeOffset.UtcNow.AddMinutes(10));
                        EngineLog.Shared.Write($"doh: resolved {host} -> {ip}");
                        return ip;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    public void Dispose() => _http.Dispose();
}
