using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Olaz.Core.Runtime;

/// <summary>
/// Port of Electron main's <c>new-download-channel</c> (<c>DownloadManager.swift</c>),
/// handling photo/video/file/zCloud downloads plus E2EE/pcloud stream decryption.
/// </summary>
public sealed class DownloadManager
{
    public const string Channel = "new-download-channel";
    private const string ReqDownload = "new-download-file";
    private const string ReqAbort = "new-download-file-abort";
    private const string RespChannel = "new-download-file-resp";
    private const long PhotoByteCap = 64L << 20;

    private readonly ZaloPlatform _platform;
    private readonly MediaLoader _loader;
    private readonly string _tempDir;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _notFound = new();

    public DownloadManager(ZaloPlatform platform, MediaLoader loader)
    {
        _platform = platform;
        _loader = loader;
        _tempDir = Path.Combine(ZaloPlatform.DefaultAppRoot, "cache", "download-tmp");
        Directory.CreateDirectory(_tempDir);
    }

    public void Install(ZaloBridge bridge)
    {
        bridge.Handle(Channel, args =>
        {
            var req = args.GetDict(0);
            if (req is null) return Task.FromResult<object?>(null);
            var sub = req.GetValueOrDefault("channel") as string ?? "";
            var data = req.GetValueOrDefault("data") as Dictionary<string, object?> ?? [];
            Handle(sub, data, bridge);
            return Task.FromResult<object?>(null);
        });
    }

    public void Reset()
    {
        foreach (var (_, cts) in _active.ToArray())
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _active.Clear();
        _notFound.Clear();
    }

    private void Handle(string sub, Dictionary<string, object?> data, ZaloBridge bridge)
    {
        if (sub == ReqAbort)
        {
            var key = data.GetValueOrDefault("key")?.ToString() ?? "";
            var from = data.GetValueOrDefault("downloadFrom") as string ?? "";
            if (_active.TryRemove($"{from}|{key}", out var abortCts))
            {
                try { abortCts.Cancel(); } catch { }
                abortCts.Dispose();
            }
            return;
        }
        if (sub != ReqDownload) return;

        var rawKey = data.GetValueOrDefault("key");
        if (rawKey is null) return;
        var fromStr = data.GetValueOrDefault("downloadFrom") as string ?? "";
        var type = data.GetValueOrDefault("type") as string ?? "";
        var taskId = $"{fromStr}|{rawKey}|{Guid.NewGuid():N}";
        var cts = new CancellationTokenSource();
        _active[taskId] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                var (savePath, err, cached) = await PerformAsync(data, cts.Token).ConfigureAwait(false);
                bridge.Send(Channel, new Dictionary<string, object?>
                {
                    ["channel"] = RespChannel,
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["downloadError"] = err,
                        ["savePath"] = savePath,
                        ["downloadFrom"] = fromStr,
                        ["key"] = rawKey,
                        ["type"] = type,
                        ["isCached"] = cached
                    }
                });
            }
            finally
            {
                if (_active.TryRemove(taskId, out var c)) c.Dispose();
            }
        });
    }

    private async Task<(string? SavePath, Dictionary<string, object?>? Error, bool Cached)> PerformAsync(
        Dictionary<string, object?> req,
        CancellationToken ct)
    {
        var data = req.GetValueOrDefault("data") as Dictionary<string, object?> ?? [];
        var options = req.GetValueOrDefault("options") as Dictionary<string, object?> ?? [];
        var type = req.GetValueOrDefault("type") as string ?? "";
        var urlStr = data.GetValueOrDefault("url") as string;

        if (string.IsNullOrWhiteSpace(urlStr) || !Uri.TryCreate(urlStr, UriKind.Absolute, out var url) ||
            (url.Scheme != "https" && url.Scheme != "http"))
            return (null, Err("GENERAL_UI_OBJ_DOWNLOAD_INVALID_URL", 9), false);

        var saveDir = options.GetValueOrDefault("saveDir") as string;
        var fileName = Path.GetFileName((data.GetValueOrDefault("fileName") as string ?? "no_name").Replace('\0', '_'));
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..") fileName = "no_name";
        if (string.IsNullOrWhiteSpace(saveDir) || !_platform.IsWritable(saveDir))
            return (null, Err("GENERAL_MAIN_CONTROLLER_OBJ_DOWNLOAD_SAVE_DIR_INVALID", 1012), false);

        var destination = Path.Combine(saveDir, fileName);
        if (File.Exists(destination) && new FileInfo(destination).Length > 0)
            return (destination, null, true);

        var manual = options.GetValueOrDefault("srcAction") as string == "Manual";
        if (!manual && _notFound.TryGetValue(urlStr, out var until) && until > DateTimeOffset.UtcNow)
            return (null, Err("DOWNLOAD_SERVICE_NET_404", 75404), false);

        var (secureKind, secureStream) = ParseSecure(req.GetValueOrDefault("secure"));
        if (secureKind == "invalid")
            return (null, Err("INS_OF_ERROR_ERR", 14998, "File secure decrypt failed"), false);

        var headers = ExtractHeaders(req);
        var isPhoto = type.StartsWith("Photo", StringComparison.OrdinalIgnoreCase);
        var ttfbMs = options.GetValueOrDefault("maxTTFB") switch { long l => l, int i => i, double d => (long)d, _ => 0L };
        TimeSpan? ttfb = ttfbMs > 0 ? TimeSpan.FromMilliseconds(ttfbMs) : null;

        string? ownedTemp = null;
        var staged = Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            Directory.CreateDirectory(saveDir);
            Directory.CreateDirectory(_tempDir);

            if (headers.Count == 0 && isPhoto)
            {
                var bytes = await _loader.GetBytesAsync(url, ttfb, ct).ConfigureAwait(false);
                if (bytes.Length == 0) return (null, Err("DOWNLOAD_SERVICE_SINGLE_INVALID_CONTENT_LENGTH", 80002), false);
                var finalBytes = secureStream is not null ? secureStream.Decrypt(bytes) : bytes;
                await File.WriteAllBytesAsync(staged, finalBytes, ct).ConfigureAwait(false);
            }
            else
            {
                string rawFile;
                if (headers.Count == 0)
                {
                    rawFile = await _loader.GetLocalFileAsync(url, ct).ConfigureAwait(false);
                }
                else
                {
                    rawFile = await _loader.DownloadWithHeadersAsync(url, headers, isPhoto ? PhotoByteCap : MediaLoader.MaxFileBytes, ttfb, _tempDir, ct).ConfigureAwait(false);
                    ownedTemp = rawFile;
                }

                if (secureStream is not null)
                {
                    var rawBytes = await File.ReadAllBytesAsync(rawFile, ct).ConfigureAwait(false);
                    var plain = secureStream.Decrypt(rawBytes);
                    await File.WriteAllBytesAsync(staged, plain, ct).ConfigureAwait(false);
                }
                else
                {
                    File.Copy(rawFile, staged, overwrite: true);
                }
            }

            if (new FileInfo(staged).Length == 0)
                return (null, Err("DOWNLOAD_SERVICE_SINGLE_INVALID_CONTENT_LENGTH", 80002), false);

            File.Move(staged, destination, overwrite: true);
            return (destination, null, false);
        }
        catch (OperationCanceledException)
        {
            return (null, Err("GENERAL_MAIN_CONTROLLER_OBJ_DOWNLOAD_ABORT", 1009), false);
        }
        catch (MediaLoader.LoadException ex) when (ex.Kind == "http")
        {
            if (ex.HttpStatus == 404) _notFound[urlStr] = DateTimeOffset.UtcNow.AddMinutes(10);
            return (null, Err($"DOWNLOAD_SERVICE_NET_{ex.HttpStatus}", 75000 + ex.HttpStatus), false);
        }
        catch (MediaLoader.LoadException ex) when (ex.Kind == "timedOut")
        {
            return (null, Err("DOWNLOAD_SERVICE_SINGLE_MAX_TTFB_TIMEOUT", 80027), false);
        }
        catch (MediaLoader.LoadException ex) when (ex.Kind == "hostNotFound")
        {
            return (null, Err("ERR_NAME_NOT_RESOLVED", 30034), false);
        }
        catch (CryptographicException)
        {
            return (null, Err("INS_OF_ERROR_ERR", 14998, "File secure decrypt failed"), false);
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"download error ({type}): {ex.Message}");
            return (null, Err("DOWNLOAD_SERVICE_SINGLE_DOWNLOAD_ON_EMPTY_ERR", 80025), false);
        }
        finally
        {
            if (File.Exists(staged)) try { File.Delete(staged); } catch { }
            if (ownedTemp is not null && File.Exists(ownedTemp)) try { File.Delete(ownedTemp); } catch { }
        }
    }

    private static Dictionary<string, object?> Err(string name, int code, string? msg = null)
    {
        var d = new Dictionary<string, object?> { ["name"] = name, ["code"] = code, ["normalize"] = true };
        if (!string.IsNullOrEmpty(msg)) d["message"] = msg;
        return d;
    }

    private static Dictionary<string, string> ExtractHeaders(Dictionary<string, object?> req)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (req.GetValueOrDefault("options") is Dictionary<string, object?> opts &&
            opts.GetValueOrDefault("headers") is List<object?> list)
        {
            foreach (var item in list.OfType<Dictionary<string, object?>>())
            {
                if (item.GetValueOrDefault("name") is string n && item.GetValueOrDefault("value") is string v && !string.IsNullOrEmpty(n))
                    result[n] = v;
            }
        }
        if (req.GetValueOrDefault("extraHeader") is Dictionary<string, object?> extra)
        {
            foreach (var (k, v) in extra)
                if (v is string s && !string.IsNullOrEmpty(k)) result[k] = s;
        }
        return result;
    }

    private static (string Kind, SecureStream? Stream) ParseSecure(object? raw)
    {
        if (raw is not Dictionary<string, object?> d) return ("none", null);
        var type = d.GetValueOrDefault("type") as string;
        if (type is not ("e2ee" or "pcloud")) return ("none", null);
        if (d.GetValueOrDefault("cryptography") is not Dictionary<string, object?> crypto) return ("invalid", null);

        var alg = crypto.GetValueOrDefault("alg") as string;
        if (alg is not ("aes-256-ctr" or "aes-256-gcm")) return ("invalid", null);
        var key = ToBytes(crypto.GetValueOrDefault("key"));
        var iv = ToBytes(crypto.GetValueOrDefault("iv"));
        if (key is null || key.Length != 32 || iv is null || iv.Length == 0) return ("invalid", null);

        var tag = ToBytes(crypto.GetValueOrDefault("tag"));
        if (alg == "aes-256-gcm" && (tag is null || tag.Length != 16)) return ("invalid", null);
        if (alg == "aes-256-ctr" && iv.Length != 16) return ("invalid", null);

        var isBlock = crypto.GetValueOrDefault("type") as string == "block";
        if (alg == "aes-256-gcm" && isBlock) return ("invalid", null);
        var blockSize = crypto.GetValueOrDefault("blockSize") switch { long l => (int)l, int i => i, double db => (int)db, _ => 4096 };
        return ("stream", new SecureStream(alg, key, iv, tag, isBlock, Math.Max(16, blockSize)));
    }

    private static byte[]? ToBytes(object? v) => v switch
    {
        byte[] b => b,
        string s => TryFromBase64(s),
        List<object?> arr => arr.Select(x => (byte)Convert.ToInt32(x ?? 0)).ToArray(),
        _ => null
    };

    private static byte[]? TryFromBase64(string s)
    {
        try { return Convert.FromBase64String(s); } catch { return null; }
    }

    public sealed class SecureStream(string algorithm, byte[] key, byte[] iv, byte[]? tag, bool isBlock, int blockSize)
    {
        public byte[] Decrypt(byte[] data)
        {
            if (algorithm == "aes-256-ctr")
            {
                if (!isBlock)
                {
                    using var ctr = new AesCtrStream(key, iv);
                    return ctr.Transform(data);
                }
                var output = new byte[data.Length];
                var offset = 0;
                while (data.Length - offset >= blockSize)
                {
                    using var ctr = new AesCtrStream(key, iv);
                    var dec = ctr.Transform(data.AsSpan(offset, blockSize));
                    Buffer.BlockCopy(dec, 0, output, offset, blockSize);
                    offset += blockSize;
                }
                if (offset < data.Length)
                    Buffer.BlockCopy(data, offset, output, offset, data.Length - offset);
                return output;
            }

            // aes-256-gcm
            if (iv.Length == 12)
            {
                using var gcm = new AesGcm(key, 16);
                var pt = new byte[data.Length];
                gcm.Decrypt(iv, data, tag!, pt);
                return pt;
            }
            return AesGcmArbitraryIv.Process(key, iv, data, [], tag, encrypting: false, out _);
        }
    }
}
