using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Olaz.Core.Runtime;

/// <summary>
/// Lightweight in-process HTTP/1.1 server bound strictly to <see cref="IPAddress.Loopback"/> (<c>127.0.0.1</c>)
/// serving Zalo PC's <c>pc-dist</c> out of <see cref="AsarArchive"/>, Web Workers (<c>importScripts</c>),
/// synchronous bridge calls (<c>POST /__olaz/bridge-sync</c>) off the UI thread, and staged upload files.
/// Using <c>http://localhost:&lt;port&gt;</c> guarantees a W3C Secure Context (WebCrypto, IndexedDB, Workers)
/// with zero Windows Firewall prompts and zero WebView2 custom-scheme worker limitations.
/// </summary>
public sealed class AsarLoopbackServer : IDisposable
{
    public const int PreferredPort = 47629;

    private readonly AsarArchive _asar;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, ZaloBridge> _bridges = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _stagedFiles = new(StringComparer.Ordinal);
    private bool _disposed;

    public int Port { get; }
    public string BaseOrigin => $"http://localhost:{Port}";

    public AsarLoopbackServer(AsarArchive asar, int preferredPort = PreferredPort)
    {
        _asar = asar;
        _listener = StartListener(preferredPort);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        EngineLog.Shared.Write($"asar-server: listening on {BaseOrigin}");
        _ = AcceptLoopAsync(_cts.Token);
    }

    private static TcpListener StartListener(int preferredPort)
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, preferredPort);
            l.Start();
            return l;
        }
        catch (SocketException)
        {
            var fallback = new TcpListener(IPAddress.Loopback, 0);
            fallback.Start();
            return fallback;
        }
    }

    public void RegisterBridge(string hostId, ZaloBridge bridge) => _bridges[hostId] = bridge;
    public void UnregisterBridge(string hostId) => _bridges.TryRemove(hostId, out _);

    public string StageFile(string localPath)
    {
        var token = Guid.NewGuid().ToString("N");
        _stagedFiles[token] = localPath;
        return token;
    }

    public void UnstageFile(string token) => _stagedFiles.TryRemove(token, out _);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();
            try
            {
                var (method, target, headers, body) = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(method)) return;

                // Reject DNS rebinding attempts from non-localhost Host headers
                if (headers.TryGetValue("host", out var hostVal))
                {
                    var hostOnly = hostVal.Split(':')[0].Trim();
                    if (!hostOnly.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                        !hostOnly.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteResponseAsync(stream, 403, "Forbidden", "text/plain", [], ct).ConfigureAwait(false);
                        return;
                    }
                }

                var qIdx = target.IndexOf('?');
                var path = qIdx >= 0 ? target[..qIdx] : target;
                var query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

                if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 204, "No Content", "text/plain", [], ct).ConfigureAwait(false);
                    return;
                }

                // 1. Synchronous bridge endpoint
                if (path.Equals("/__olaz/bridge-sync", StringComparison.OrdinalIgnoreCase))
                {
                    var hostId = ExtractQueryParam(query, "host") ?? "main";
                    var bridge = _bridges.TryGetValue(hostId, out var b) ? b : _bridges.Values.FirstOrDefault();
                    var respBytes = bridge is not null
                        ? bridge.HandleSyncRequest(body)
                        : Encoding.UTF8.GetBytes("{\"error\":\"no bridge\"}");
                    await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", respBytes, ct).ConfigureAwait(false);
                    return;
                }

                // 2. Staged local upload files
                const string pickedPrefix = "/__olaz/picked-file/";
                if (path.StartsWith(pickedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var token = Uri.UnescapeDataString(path[pickedPrefix.Length..]);
                    if (_stagedFiles.TryGetValue(token, out var localPath) && File.Exists(localPath))
                    {
                        var bytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                        await WriteResponseAsync(stream, 200, "OK", WorkerPatches.GetMimeType(localPath), bytes, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteResponseAsync(stream, 404, "Not Found", "text/plain", [], ct).ConfigureAwait(false);
                    }
                    return;
                }

                // 3. Official Zalo PC renderer assets out of app.asar
                var rel = Uri.UnescapeDataString(path).TrimStart('/');
                if (string.IsNullOrEmpty(rel)) rel = "login.html";
                var data = _asar.Read("pc-dist/" + rel) ?? _asar.Read(rel);
                if (data is null)
                {
                    EngineLog.Shared.Write($"[404] {path}");
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain", [], ct).ConfigureAwait(false);
                    return;
                }

                var transformed = WorkerPatches.TransformAsset(path, data);
                await WriteResponseAsync(stream, 200, "OK", WorkerPatches.GetMimeType(path), transformed, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                EngineLog.Shared.Write($"asar-server error: {ex.Message}");
            }
        }
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, byte[] Body)> ReadHttpRequestAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) return ("", "", headers, []);
            ms.Write(buf, 0, n);
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            headerEnd = span.IndexOf("\r\n\r\n"u8);
            if (ms.Length > 65536 && headerEnd < 0) return ("", "", headers, []);
        }

        var headerText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return ("", "", headers, []);
        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 2) return ("", "", headers, []);
        var method = reqParts[0];
        var target = reqParts[1];

        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0) headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        var bodyStart = headerEnd + 4;
        var alreadyRead = (int)ms.Length - bodyStart;
        var contentLength = headers.TryGetValue("content-length", out var clStr) && int.TryParse(clStr, out var cl) ? cl : 0;
        if (contentLength <= 0) return (method, target, headers, []);

        var body = new byte[contentLength];
        var copied = Math.Min(alreadyRead, contentLength);
        if (copied > 0) Buffer.BlockCopy(ms.GetBuffer(), bodyStart, body, 0, copied);
        while (copied < contentLength)
        {
            var n = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
            if (n == 0) break;
            copied += n;
        }
        return (method, target, headers, body);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string contentType,
        byte[] body,
        CancellationToken ct)
    {
        var head =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var k = eq >= 0 ? pair[..eq] : pair;
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
                return eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : "";
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
