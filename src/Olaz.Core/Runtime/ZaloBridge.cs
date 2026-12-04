using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Olaz.Core.Runtime;

public sealed class BridgeException(string message) : Exception(message);

/// <summary>
/// Wrapper distinguishing Node ArrayBuffer returns from Uint8Array returns across the JSON bridge.
/// </summary>
public sealed record ArrayBufferValue(byte[] Data);

/// <summary>
/// Host abstraction that lets <see cref="ZaloBridge"/> push IPC events / evaluate JS
/// without taking a hard dependency on WinUI 3 inside <c>Olaz.Core</c>.
/// </summary>
public interface IRendererChannel
{
    Task<string?> EvaluateScriptAsync(string script);
}

/// <summary>
/// C# implementation of the Electron preload bridge (<c>$zelectron</c>, <c>$znode</c>, <c>$zlogin</c>, …)
/// matching <c>HostScripts/bridge.js</c> and <c>Resources/bridge-table.json</c>.
/// </summary>
public sealed class ZaloBridge
{
    public delegate Task<object?> AsyncHandler(BridgeArgs args);
    public delegate object? SyncHandler(BridgeArgs args);

    private readonly HashSet<string> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _modes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AsyncHandler> _asyncHandlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncHandler> _syncHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _subscriptions = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Dictionary<string, string>> _ipcTable = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AsyncHandler> _channelHandlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncHandler> _channelSyncHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _subscribedChannels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _providedChannels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _unhandledChannels = new(StringComparer.Ordinal);

    public IRendererChannel? Renderer { get; set; }
    public Action<string, IReadOnlyList<object?>>? Trace { get; set; }
    public Action<string, Exception>? OnHandlerError { get; set; }
    public Action<string>? OnChannelActivity { get; set; }

    public IReadOnlyCollection<string> SubscribedChannels => _subscribedChannels.Keys.ToArray();
    public IReadOnlyDictionary<string, int> UnhandledChannels => _unhandledChannels;

    // ---- Registration: path-keyed preload-local members ----

    public void DeclareGlobal(string name) => _globals.Add(name);

    public void Value(string path, object? value)
    {
        Register(path, "value");
        _values[path] = value;
    }

    public void Async(string path, AsyncHandler handler)
    {
        Register(path, "async");
        _asyncHandlers[path] = handler;
    }

    public void Sync(string path, SyncHandler handler)
    {
        Register(path, "sync");
        _syncHandlers[path] = handler;
    }

    public void Event(string path) => Register(path, "event");
    public void Off(string path) => Register(path, "off");
    public void Noop(params string[] paths) { foreach (var p in paths) Register(p, "noop"); }
    public void NoopAsync(params string[] paths) { foreach (var p in paths) Register(p, "noop-async"); }

    private void Register(string path, string mode)
    {
        _modes[path] = mode;
        var dot = path.IndexOf('.');
        _globals.Add(dot > 0 ? path[..dot] : path);
    }

    // ---- Registration: table-driven Electron IPC channels ----

    public void LoadIpcTable(Dictionary<string, Dictionary<string, string>> table)
    {
        foreach (var (path, entry) in table)
        {
            _ipcTable[path] = entry;
            var dot = path.IndexOf('.');
            _globals.Add(dot > 0 ? path[..dot] : path);
        }
    }

    public void LoadIpcTableFromFile(string bridgeTableJsonPath)
    {
        if (!File.Exists(bridgeTableJsonPath))
        {
            EngineLog.Shared.Write($"bridge: missing bridge-table.json at {bridgeTableJsonPath}");
            return;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(bridgeTableJsonPath, Encoding.UTF8));
        if (!doc.RootElement.TryGetProperty("table", out var raw) || raw.ValueKind != JsonValueKind.Object)
            return;

        var table = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var prop in raw.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            if (!prop.Value.TryGetProperty("channel", out var chEl) || chEl.ValueKind != JsonValueKind.String) continue;
            if (!prop.Value.TryGetProperty("type", out var tyEl) || tyEl.ValueKind != JsonValueKind.String) continue;
            var ch = chEl.GetString();
            var ty = tyEl.GetString();
            if (!string.IsNullOrEmpty(ch) && !string.IsNullOrEmpty(ty))
            {
                table[prop.Name] = new Dictionary<string, string> { ["channel"] = ch, ["type"] = ty };
            }
        }
        LoadIpcTable(table);
    }

    public void Handle(string channel, AsyncHandler handler) => _channelHandlers[channel] = handler;
    public void HandleSync(string channel, SyncHandler handler) => _channelSyncHandlers[channel] = handler;

    public void Acknowledge(IEnumerable<string> channels)
    {
        foreach (var ch in channels)
        {
            if (!_channelHandlers.ContainsKey(ch) && !_channelSyncHandlers.ContainsKey(ch))
                _channelSyncHandlers[ch] = _ => null;
        }
    }

    public string SpecScript()
    {
        var spec = new Dictionary<string, object?>
        {
            ["globals"] = _globals.OrderBy(g => g, StringComparer.Ordinal).ToList(),
            ["members"] = _modes,
            ["values"] = _values.ToDictionary(kv => kv.Key, kv => ToJs(kv.Value)),
            ["ipc"] = _ipcTable
        };
        var json = JsonSerializer.Serialize(spec);
        return $"window.__zaloBridgeSpec = {json};";
    }

    // ---- Host -> JS ----

    public bool Send(string channel, params object?[] args)
    {
        var renderer = Renderer;
        if (renderer is null) return false;
        var encodedArgs = JsonSerializer.Serialize(args.Select(ToJs).ToList());
        var encodedChannel = JsonSerializer.Serialize(channel);
        _ = renderer.EvaluateScriptAsync(
            $"window.__zaloBridge && window.__zaloBridge.ipcEmit({encodedChannel}, {encodedArgs});");
        return _subscribedChannels.ContainsKey(channel);
    }

    public async Task<object?> InvokeRendererAsync(string channel, params object?[] args)
    {
        var renderer = Renderer ?? throw new BridgeException("no renderer");
        var encodedArgs = JsonSerializer.Serialize(args.Select(ToJs).ToList());
        var encodedChannel = JsonSerializer.Serialize(channel);
        var raw = await renderer.EvaluateScriptAsync(
            $"(async () => JSON.stringify(await window.__zaloBridge.ipcInvokeRenderer({encodedChannel}, {encodedArgs})))()");
        if (string.IsNullOrEmpty(raw) || raw == "null") return null;
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind == JsonValueKind.String)
        {
            var inner = doc.RootElement.GetString();
            if (string.IsNullOrEmpty(inner)) return null;
            using var innerDoc = JsonDocument.Parse(inner);
            return FromJs(JsonConvertHelper.FromElement(innerDoc.RootElement));
        }
        return FromJs(JsonConvertHelper.FromElement(doc.RootElement));
    }

    public bool Emit(string path, object?[] args, bool withEvent = true)
    {
        if (!_subscriptions.ContainsKey(path) || Renderer is null) return false;
        var encodedPath = JsonSerializer.Serialize(path);
        var encodedArgs = JsonSerializer.Serialize(args.Select(ToJs).ToList());
        var fn = withEvent ? "emit" : "emitRaw";
        _ = Renderer.EvaluateScriptAsync($"window.__zaloBridge && window.__zaloBridge.{fn}({encodedPath}, {encodedArgs});");
        return true;
    }

    // ---- JS -> Host (Async message handler) ----

    public async Task<(object? Value, string? Error)> HandleAsyncMessageAsync(Dictionary<string, object?> body)
    {
        if (!body.TryGetValue("kind", out var kindObj) || kindObj is not string kind)
            return (null, "bad bridge message");

        var rawArgs = body.TryGetValue("args", out var argsObj) && argsObj is List<object?> list
            ? list.Select(FromJs).ToList()
            : new List<object?>();
        var args = new BridgeArgs(rawArgs);

        if (body.TryGetValue("channel", out var chObj) && chObj is string channel)
        {
            switch (kind)
            {
                case "subscribe":
                    _subscribedChannels[channel] = 1;
                    OnChannelActivity?.Invoke(channel);
                    return (null, null);
                case "provide":
                    _providedChannels[channel] = 1;
                    OnChannelActivity?.Invoke(channel);
                    return (null, null);
                default:
                    Trace?.Invoke($"ipc:{channel}", rawArgs);
                    if (_channelHandlers.TryGetValue(channel, out var asyncHandler))
                    {
                        try { return (ToJs(await asyncHandler(args)), null); }
                        catch (Exception ex)
                        {
                            OnHandlerError?.Invoke($"ipc:{channel}", ex);
                            return (null, ex.Message);
                        }
                    }
                    if (_channelSyncHandlers.TryGetValue(channel, out var syncHandler))
                    {
                        try { return (ToJs(syncHandler(args)), null); }
                        catch (Exception ex)
                        {
                            OnHandlerError?.Invoke($"ipc:{channel}", ex);
                            return (null, ex.Message);
                        }
                    }
                    _unhandledChannels.AddOrUpdate(channel, 1, (_, n) => n + 1);
                    return (ToJs(null), null);
            }
        }

        if (!body.TryGetValue("path", out var pathObj) || pathObj is not string path)
            return (null, "bad bridge message");

        if (kind == "subscribe")
        {
            _subscriptions[path] = 1;
            return (null, null);
        }

        Trace?.Invoke(path, rawArgs);
        if (_asyncHandlers.TryGetValue(path, out var pathAsync))
        {
            try { return (ToJs(await pathAsync(args)), null); }
            catch (Exception ex)
            {
                OnHandlerError?.Invoke(path, ex);
                return (null, ex.Message);
            }
        }
        if (_syncHandlers.TryGetValue(path, out var pathSync))
        {
            try { return (ToJs(pathSync(args)), null); }
            catch (Exception ex)
            {
                OnHandlerError?.Invoke(path, ex);
                return (null, ex.Message);
            }
        }

        return (ToJs(null), null);
    }

    // ---- JS -> Host (Sync XHR handler) ----

    public byte[] HandleSyncRequest(byte[] body)
    {
        var response = new Dictionary<string, object?>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var json = (Dictionary<string, object?>)JsonConvertHelper.FromElement(doc.RootElement)!;
            var rawArgs = json.TryGetValue("args", out var a) && a is List<object?> list
                ? list.Select(FromJs).ToList()
                : new List<object?>();
            var args = new BridgeArgs(rawArgs);

            SyncHandler? handler;
            string key;
            if (json.TryGetValue("channel", out var chObj) && chObj is string channel)
            {
                key = $"ipc:{channel}";
                if (!_channelSyncHandlers.TryGetValue(channel, out handler))
                    _unhandledChannels.AddOrUpdate(channel, 1, (_, n) => n + 1);
            }
            else
            {
                key = json.TryGetValue("path", out var pObj) && pObj is string p ? p : "?";
                _syncHandlers.TryGetValue(key, out handler);
            }

            Trace?.Invoke(key, rawArgs);
            if (handler is not null)
            {
                try { response["value"] = ToJs(handler(args)); }
                catch (Exception ex)
                {
                    OnHandlerError?.Invoke(key, ex);
                    response["error"] = ex.Message;
                }
            }
            else
            {
                response["value"] = ToJs(null);
            }
        }
        catch (Exception ex)
        {
            response["error"] = ex.Message;
        }
        return JsonSerializer.SerializeToUtf8Bytes(response);
    }

    // ---- Binary wire codec ({__bytes, __arraybuffer, __undefined}) ----

    public static object? FromJs(object? value)
    {
        if (value is Dictionary<string, object?> dict)
        {
            if (dict.TryGetValue("__bytes", out var b64Obj) && b64Obj is string b64)
                return Convert.FromBase64String(b64);
            var outDict = new Dictionary<string, object?>(dict.Count);
            foreach (var (k, v) in dict) outDict[k] = FromJs(v);
            return outDict;
        }
        if (value is List<object?> list)
            return list.Select(FromJs).ToList();
        return value;
    }

    public static object ToJs(object? value) => value switch
    {
        null => new Dictionary<string, object?> { ["__undefined"] = true },
        byte[] bytes => new Dictionary<string, object?> { ["__bytes"] = Convert.ToBase64String(bytes) },
        ArrayBufferValue ab => new Dictionary<string, object?>
        {
            ["__bytes"] = Convert.ToBase64String(ab.Data),
            ["__arraybuffer"] = true
        },
        DateTimeOffset dto => dto.ToUnixTimeMilliseconds(),
        DateTime dt => new DateTimeOffset(dt.ToUniversalTime()).ToUnixTimeMilliseconds(),
        IDictionary<string, object?> dict => dict.ToDictionary(kv => kv.Key, kv => ToJs(kv.Value)),
        IEnumerable<object?> seq when value is not string => seq.Select(ToJs).ToList(),
        _ => value
    };
}

public sealed class BridgeArgs(IReadOnlyList<object?> items)
{
    public IReadOnlyList<object?> Items => items;
    public int Count => items.Count;
    public object? this[int index] => index >= 0 && index < items.Count ? items[index] : null;
    public object? First => Count > 0 ? items[0] : null;

    public string? GetString(int index) => this[index] as string;

    public Dictionary<string, object?>? GetDict(int index) => this[index] as Dictionary<string, object?>;

    public List<object?>? GetList(int index) => this[index] as List<object?>;

    public int? GetInt(int index) => this[index] switch
    {
        int i => i,
        long l => (int)l,
        double d => (int)d,
        _ => null
    };

    public bool? GetBool(int index) => this[index] as bool?;

    public byte[]? GetBytes(int index) => this[index] switch
    {
        byte[] b => b,
        string s => Encoding.UTF8.GetBytes(s),
        _ => null
    };
}
