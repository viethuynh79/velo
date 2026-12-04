using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Olaz.Core.Runtime;

/// <summary>
/// Proxies all remote <c>http(s)</c> and <c>ws(s)</c> traffic from the headless Zalo renderer
/// (<c>HostScripts/network-shim.js</c>) with Windows Zalo PC wire headers, persistent DPAPI cookies,
/// and no CORS (matching Electron's <c>file://</c> renderer).
/// </summary>
public sealed class NetworkProxy : IDisposable
{
    private const string WebSocketOrigin = "file://";
    private const string BoundaryAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private sealed class LiveSocket(ClientWebSocket ws, CancellationTokenSource cts)
    {
        public ClientWebSocket Socket { get; } = ws;
        public CancellationTokenSource Cts { get; } = cts;
        public SemaphoreSlim SendGate { get; } = new(1, 1);
        public int FrameCount;
    }

    private readonly string _userAgent;
    private readonly PersistentCookieJar _cookies;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<int, LiveSocket> _sockets = new();
    private bool _disposed;

    public IRendererChannel? Renderer { get; set; }
    public Action<string, Uri, int>? OnRequestCompleted { get; set; }
    public Action<Uri, int, byte[]>? ResponseObserver { get; set; }
    public Action<string>? SocketTrace { get; set; }

    public NetworkProxy(string userAgent, PersistentCookieJar cookies)
    {
        _userAgent = userAgent;
        _cookies = cookies;
        var handler = new SocketsHttpHandler
        {
            UseCookies = false, // managed manually via PersistentCookieJar so domain cookies & redirects stay exact
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    public async Task<object?> HandleMessageAsync(Dictionary<string, object?> body)
    {
        var op = body.GetValueOrDefault("op") as string ?? "";
        switch (op)
        {
            case "http":
                return await PerformHttpAsync(body).ConfigureAwait(false);
            case "ws.open":
                _ = OpenSocketAsync(body);
                return null;
            case "ws.send":
                _ = SendSocketAsync(body);
                return null;
            case "ws.close":
                _ = CloseSocketAsync(body);
                return null;
            default:
                return new Dictionary<string, object?> { ["error"] = $"unknown op {op}" };
        }
    }

    private async Task<Dictionary<string, object?>> PerformHttpAsync(Dictionary<string, object?> body)
    {
        var urlStr = body.GetValueOrDefault("url") as string;
        if (string.IsNullOrWhiteSpace(urlStr) || !Uri.TryCreate(urlStr, UriKind.Absolute, out var uri))
            return new Dictionary<string, object?> { ["error"] = "bad url" };

        var method = (body.GetValueOrDefault("method") as string ?? "GET").ToUpperInvariant();
        var timeoutMs = body.GetValueOrDefault("timeout") switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            _ => 0L
        };

        using var cts = timeoutMs > 0 ? new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs)) : new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var req = new HttpRequestMessage(new HttpMethod(method), uri);

        var callerHeaders = body.GetValueOrDefault("headers") as Dictionary<string, object?> ?? [];
        string? explicitContentType = null;
        foreach (var (k, v) in callerHeaders)
        {
            if (v is not string val) continue;
            if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase))
            {
                explicitContentType = val;
                continue;
            }
            if (k.Equals("host", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                continue;
            req.Headers.TryAddWithoutValidation(k, val);
        }

        if (body.GetValueOrDefault("body") is Dictionary<string, object?> encoded)
        {
            ApplyEncodedBody(req, encoded, ref explicitContentType);
        }
        else if (explicitContentType is not null && method is "POST" or "PUT" or "PATCH")
        {
            req.Content = new ByteArrayContent([]);
            req.Content.Headers.TryAddWithoutValidation("Content-Type", explicitContentType);
        }

        ApplyWindowsZaloHeaders(req, uri, _userAgent, _cookies, isImage: false);

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            var finalUri = resp.RequestMessage?.RequestUri ?? uri;

            if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
                _cookies.StoreFromSetCookieHeaders(finalUri, setCookies);

            var respBytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            var status = (int)resp.StatusCode;

            var respHeaders = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in resp.Headers)
                respHeaders[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
            foreach (var h in resp.Content.Headers)
                respHeaders[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);

            OnRequestCompleted?.Invoke(method, finalUri, status);
            ResponseObserver?.Invoke(finalUri, status, respBytes);

            return new Dictionary<string, object?>
            {
                ["status"] = status,
                ["statusText"] = resp.ReasonPhrase ?? "",
                ["headers"] = respHeaders,
                ["url"] = finalUri.AbsoluteUri,
                ["body"] = Convert.ToBase64String(respBytes)
            };
        }
        catch (OperationCanceledException)
        {
            OnRequestCompleted?.Invoke(method, uri, -1);
            return new Dictionary<string, object?> { ["error"] = "Request timed out", ["timedOut"] = true };
        }
        catch (Exception ex)
        {
            OnRequestCompleted?.Invoke(method, uri, -1);
            return new Dictionary<string, object?> { ["error"] = ex.Message, ["timedOut"] = false };
        }
    }

    internal static void ApplyWindowsZaloHeaders(
        HttpRequestMessage req,
        Uri uri,
        string userAgent,
        PersistentCookieJar cookies,
        bool isImage)
    {
        req.Headers.Remove("Origin");
        req.Headers.Remove("Referer");
        TrySetHeader(req, "User-Agent", userAgent);
        TrySetHeader(req, "sec-ch-ua", ClientFingerprint.SecChUa);
        TrySetHeader(req, "sec-ch-ua-mobile", ClientFingerprint.SecChUaMobile);
        TrySetHeader(req, "sec-ch-ua-platform", ClientFingerprint.SecChUaPlatform);
        TrySetHeader(req, "sec-fetch-dest", isImage ? "image" : "empty");
        TrySetHeader(req, "sec-fetch-mode", isImage ? "no-cors" : "cors");
        TrySetHeader(req, "sec-fetch-site", "cross-site");
        TrySetHeader(req, "Accept-Language", ClientFingerprint.AcceptLanguage());
        TrySetHeader(req, "Accept-Encoding", ClientFingerprint.AcceptEncoding);
        if (isImage) TrySetHeader(req, "Accept", ClientFingerprint.ImageAccept);

        var cookieHeader = cookies.BuildCookieHeader(uri);
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            req.Headers.Remove("Cookie");
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }
    }

    private static void TrySetHeader(HttpRequestMessage req, string name, string value)
    {
        if (!req.Headers.Contains(name))
            req.Headers.TryAddWithoutValidation(name, value);
    }

    private static void ApplyEncodedBody(
        HttpRequestMessage req,
        Dictionary<string, object?> encoded,
        ref string? contentType)
    {
        var kind = encoded.GetValueOrDefault("kind") as string;
        switch (kind)
        {
            case "text":
            {
                var text = encoded.GetValueOrDefault("text") as string ?? "";
                var ct = contentType ?? encoded.GetValueOrDefault("contentType") as string ?? "text/plain; charset=utf-8";
                req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
                req.Content.Headers.TryAddWithoutValidation("Content-Type", ct);
                break;
            }
            case "base64":
            {
                var b64 = encoded.GetValueOrDefault("data") as string ?? "";
                var bytes = Convert.FromBase64String(b64);
                req.Content = new ByteArrayContent(bytes);
                var ct = contentType ?? encoded.GetValueOrDefault("contentType") as string;
                if (!string.IsNullOrEmpty(ct))
                    req.Content.Headers.TryAddWithoutValidation("Content-Type", ct);
                break;
            }
            case "formdata":
            {
                var boundary = BuildChromiumBoundary();
                using var ms = new MemoryStream();
                var parts = encoded.GetValueOrDefault("parts") as List<object?> ?? [];
                foreach (var pObj in parts)
                {
                    if (pObj is not Dictionary<string, object?> part) continue;
                    var name = (part.GetValueOrDefault("name") as string ?? "").Replace("\"", "%22");
                    WriteAscii(ms, $"--{boundary}\r\n");
                    if (part.TryGetValue("filename", out var fnObj) && fnObj is string fn)
                    {
                        var safeFn = fn.Replace("\"", "%22");
                        var mime = part.GetValueOrDefault("type") as string ?? "application/octet-stream";
                        WriteAscii(ms, $"Content-Disposition: form-data; name=\"{name}\"; filename=\"{safeFn}\"\r\n");
                        WriteAscii(ms, $"Content-Type: {mime}\r\n\r\n");
                        var data = Convert.FromBase64String(part.GetValueOrDefault("data") as string ?? "");
                        ms.Write(data, 0, data.Length);
                        WriteAscii(ms, "\r\n");
                    }
                    else
                    {
                        var val = part.GetValueOrDefault("value") as string ?? "";
                        WriteAscii(ms, $"Content-Disposition: form-data; name=\"{name}\"\r\n\r\n");
                        var valBytes = Encoding.UTF8.GetBytes(val);
                        ms.Write(valBytes, 0, valBytes.Length);
                        WriteAscii(ms, "\r\n");
                    }
                }
                WriteAscii(ms, $"--{boundary}--\r\n");
                req.Content = new ByteArrayContent(ms.ToArray());
                req.Content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
                break;
            }
        }
    }

    public static string BuildChromiumBoundary()
    {
        Span<byte> rand = stackalloc byte[16];
        RandomNumberGenerator.Fill(rand);
        var chars = new char[16];
        for (var i = 0; i < 16; i++) chars[i] = BoundaryAlphabet[rand[i] % BoundaryAlphabet.Length];
        return "----WebKitFormBoundary" + new string(chars);
    }

    private static void WriteAscii(Stream s, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    // ---- WebSocket ----

    private async Task OpenSocketAsync(Dictionary<string, object?> body)
    {
        var id = Convert.ToInt32(body.GetValueOrDefault("id") ?? 0);
        var urlStr = body.GetValueOrDefault("url") as string;
        if (id == 0 || string.IsNullOrWhiteSpace(urlStr) || !Uri.TryCreate(urlStr, UriKind.Absolute, out var uri))
        {
            EmitSocketEvent(id, "error", new Dictionary<string, object?>());
            EmitSocketEvent(id, "close", new Dictionary<string, object?> { ["code"] = 1006, ["reason"] = "bad url", ["wasClean"] = false });
            return;
        }

        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("User-Agent", _userAgent);
        ws.Options.SetRequestHeader("Origin", WebSocketOrigin);
        ws.Options.SetRequestHeader("Accept-Language", ClientFingerprint.AcceptLanguage());
        var cookieHeader = _cookies.BuildCookieHeader(uri);
        if (!string.IsNullOrEmpty(cookieHeader))
            ws.Options.SetRequestHeader("Cookie", cookieHeader);

        if (body.GetValueOrDefault("protocols") is List<object?> protos)
        {
            foreach (var p in protos.OfType<string>())
                if (!string.IsNullOrEmpty(p)) ws.Options.AddSubProtocol(p);
        }

        var cts = new CancellationTokenSource();
        var live = new LiveSocket(ws, cts);
        _sockets[id] = live;

        try
        {
            await ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false);
            SocketTrace?.Invoke($"ws#{id} handshake ok ({uri.Host})");
            EmitSocketEvent(id, "open", new Dictionary<string, object?> { ["protocol"] = ws.SubProtocol ?? "" });
            await ReceiveLoopAsync(id, live).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            EmitSocketEvent(id, "close", new Dictionary<string, object?> { ["code"] = 1000, ["reason"] = "", ["wasClean"] = true });
        }
        catch (Exception ex)
        {
            SocketTrace?.Invoke($"ws#{id} error: {ex.Message}");
            EmitSocketEvent(id, "error", new Dictionary<string, object?>());
            EmitSocketEvent(id, "close", new Dictionary<string, object?> { ["code"] = 1006, ["reason"] = ex.Message, ["wasClean"] = false });
        }
        finally
        {
            _sockets.TryRemove(id, out _);
            ws.Dispose();
            cts.Dispose();
        }
    }

    private async Task ReceiveLoopAsync(int id, LiveSocket live)
    {
        var buffer = new byte[65536];
        using var ms = new MemoryStream();
        while (!live.Cts.IsCancellationRequested && live.Socket.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await live.Socket.ReceiveAsync(buffer, live.Cts.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var code = (int)(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure);
                    var reason = result.CloseStatusDescription ?? "";
                    SocketTrace?.Invoke($"ws#{id} closed by server code={code}");
                    try { await live.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch { }
                    EmitSocketEvent(id, "close", new Dictionary<string, object?> { ["code"] = code, ["reason"] = reason, ["wasClean"] = true });
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var data = ms.ToArray();
            if (result.MessageType == WebSocketMessageType.Text)
            {
                EmitSocketEvent(id, "text", new Dictionary<string, object?> { ["text"] = Encoding.UTF8.GetString(data) });
            }
            else
            {
                TraceFrame(id, live, "in", data);
                EmitSocketEvent(id, "binary", new Dictionary<string, object?> { ["data"] = Convert.ToBase64String(data) });
            }
        }
    }

    private async Task SendSocketAsync(Dictionary<string, object?> body)
    {
        var id = Convert.ToInt32(body.GetValueOrDefault("id") ?? 0);
        if (!_sockets.TryGetValue(id, out var live) || live.Socket.State != WebSocketState.Open) return;

        await live.SendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (body.GetValueOrDefault("text") is string text)
            {
                await live.Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, live.Cts.Token).ConfigureAwait(false);
            }
            else if (body.GetValueOrDefault("data") is string b64)
            {
                var bytes = Convert.FromBase64String(b64);
                TraceFrame(id, live, "out", bytes);
                await live.Socket.SendAsync(bytes, WebSocketMessageType.Binary, true, live.Cts.Token).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            live.SendGate.Release();
        }
    }

    private async Task CloseSocketAsync(Dictionary<string, object?> body)
    {
        var id = Convert.ToInt32(body.GetValueOrDefault("id") ?? 0);
        if (!_sockets.TryRemove(id, out var live)) return;
        try
        {
            if (live.Socket.State == WebSocketState.Open)
                await live.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, body.GetValueOrDefault("reason") as string ?? "", CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            live.Cts.Cancel();
        }
    }

    private void TraceFrame(int id, LiveSocket live, string direction, byte[] data)
    {
        var n = Interlocked.Increment(ref live.FrameCount);
        if (n > 80) return;
        if (data.Length >= 4)
        {
            var cmd = data[1] | (data[2] << 8);
            SocketTrace?.Invoke($"ws#{id} {direction} v={data[0]} cmd={cmd} sub={data[3]} len={data.Length}");
        }
        else
        {
            SocketTrace?.Invoke($"ws#{id} {direction} len={data.Length}");
        }
    }

    private void EmitSocketEvent(int id, string type, Dictionary<string, object?> payload)
    {
        var renderer = Renderer;
        if (renderer is null) return;
        try
        {
            var jsonType = JsonSerializer.Serialize(type);
            var jsonPayload = JsonSerializer.Serialize(payload);
            _ = renderer.EvaluateScriptAsync($"window.__zaloNet && window.__zaloNet.socketEvent({id}, {jsonType}, {jsonPayload});");
        }
        catch (Exception ex)
        {
            SocketTrace?.Invoke($"ws#{id} emit error: {ex.Message}");
        }
    }

    public void CloseAllSockets()
    {
        foreach (var (_, live) in _sockets.ToArray())
        {
            try { live.Cts.Cancel(); } catch { }
            try { live.Socket.Dispose(); } catch { }
        }
        _sockets.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseAllSockets();
        _http.Dispose();
    }
}
