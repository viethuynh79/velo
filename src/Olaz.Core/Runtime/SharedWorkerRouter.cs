namespace Olaz.Core.Runtime;

/// <summary>
/// Port of Electron main's <c>sharedWorkerManager</c> (<c>SharedWorkerRouter.swift</c>).
/// Routes heavy background tasks (CLOUD_SCAN_V2, offline sync, preview updates) between the main
/// page bridge and the hidden <c>shared-worker.html</c> window bridge.
/// </summary>
public sealed class SharedWorkerRouter
{
    private sealed record PendingTask(WeakReference<ZaloBridge> Requester, object? RequestId, string Type, int HandlerId);

    private readonly object _gate = new();
    private readonly Dictionary<ZaloBridge, int> _senderIds = new();
    private readonly Dictionary<string, WeakReference<ZaloBridge>> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingTask> _pending = new(StringComparer.Ordinal);
    private int _nextSenderId;
    private object? _lastRemoteConfig;

    public ZaloBridge? WorkerBridge { get; private set; }
    public Action<string>? Trace { get; set; }

    public int GetSenderId(ZaloBridge bridge)
    {
        lock (_gate)
        {
            if (_senderIds.TryGetValue(bridge, out var id)) return id;
            id = ++_nextSenderId;
            _senderIds[bridge] = id;
            return id;
        }
    }

    public void RegisterWorker(ZaloBridge bridge)
    {
        lock (_gate)
        {
            WorkerBridge = bridge;
            foreach (var kv in _handlers.ToList())
            {
                if (!kv.Value.TryGetTarget(out var target) || ReferenceEquals(target, bridge))
                    _handlers.Remove(kv.Key);
            }
        }
    }

    public void ResetWorker(ZaloBridge bridge)
    {
        List<PendingTask> interrupted = [];
        lock (_gate)
        {
            if (ReferenceEquals(WorkerBridge, bridge)) WorkerBridge = null;
            var bid = GetSenderId(bridge);
            foreach (var kv in _handlers.ToList())
            {
                if (!kv.Value.TryGetTarget(out var target) || ReferenceEquals(target, bridge))
                    _handlers.Remove(kv.Key);
            }
            foreach (var kv in _pending.ToList())
            {
                if (!kv.Value.Requester.TryGetTarget(out _))
                {
                    _pending.Remove(kv.Key);
                }
                else if (kv.Value.HandlerId == bid)
                {
                    _pending.Remove(kv.Key);
                    interrupted.Add(kv.Value);
                }
            }
        }
        foreach (var entry in interrupted)
            Respond(entry, null, new Dictionary<string, object?> { ["name"] = "WorkerInterrupted", ["message"] = "Worker is interrupted" });
    }

    public void ResetSession()
    {
        lock (_gate)
        {
            _lastRemoteConfig = null;
            _pending.Clear();
        }
    }

    public void WorkerDidFinishLoad()
    {
        object? cfg;
        ZaloBridge? wb;
        lock (_gate) { cfg = _lastRemoteConfig; wb = WorkerBridge; }
        if (cfg is not null && wb is not null)
            wb.Send("shared-worker-remote-config-change", cfg);
    }

    public void Install(ZaloBridge bridge)
    {
        bridge.Handle("show-shared-worker", _ => Task.FromResult<object?>(null));
        bridge.Handle("hide-shared-worker", _ => Task.FromResult<object?>(null));
        bridge.Handle("shared-worker-ping", _ => Task.FromResult<object?>(null));
        bridge.Handle("shared-worker-dispose", _ => Task.FromResult<object?>(null));

        bridge.Handle("shared-worker-handle", args =>
        {
            var type = args.GetString(0);
            if (!string.IsNullOrEmpty(type))
            {
                lock (_gate) _handlers[type] = new WeakReference<ZaloBridge>(bridge);
                Trace?.Invoke($"register {type} from #{GetSenderId(bridge)}");
            }
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-start", _ =>
        {
            var sender = GetSenderId(bridge);
            Trace?.Invoke($"start from #{sender}");
            HashSet<string> before;
            lock (_gate) before = _pending.Keys.ToHashSet(StringComparer.Ordinal);
            var bg = Task.Run(async () =>
            {
                await Task.Delay(100).ConfigureAwait(false);
                List<PendingTask> interrupted = [];
                lock (_gate)
                {
                    foreach (var kv in _pending.ToList())
                    {
                        if (before.Contains(kv.Key) && kv.Value.HandlerId != sender)
                        {
                            _pending.Remove(kv.Key);
                            interrupted.Add(kv.Value);
                        }
                    }
                }
                foreach (var e in interrupted)
                    Respond(e, null, new Dictionary<string, object?> { ["name"] = "WorkerInterrupted", ["message"] = "Worker is interrupted" });
            });
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-run", args =>
        {
            var task = args.GetDict(0);
            if (task is null) return Task.FromResult<object?>(null);
            var requestId = task.GetValueOrDefault("id");
            var type = task.GetValueOrDefault("type") as string ?? "";

            ZaloBridge? handler = null;
            string key;
            lock (_gate)
            {
                if (WorkerBridge is null)
                {
                    ReplyError(bridge, requestId, "Worker is not ready");
                    return Task.FromResult<object?>(null);
                }
                if (!_handlers.TryGetValue(type, out var weak) || !weak.TryGetTarget(out handler))
                {
                    Trace?.Invoke($"run {type} -> unsupported");
                    ReplyError(bridge, requestId, "Task type is not supported");
                    return Task.FromResult<object?>(null);
                }
                key = $"{GetSenderId(bridge)}_{requestId}";
                _pending[key] = new PendingTask(new WeakReference<ZaloBridge>(bridge), requestId, type, GetSenderId(handler));
            }

            Trace?.Invoke($"run {type} id={key} #{GetSenderId(bridge)} -> #{GetSenderId(handler)}");
            var routed = new Dictionary<string, object?>(task) { ["id"] = key };
            handler.Send("shared-worker-run", routed);
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-resp", args =>
        {
            var msg = args.GetDict(0);
            var key = msg?.GetValueOrDefault("id")?.ToString();
            if (msg is null || string.IsNullOrEmpty(key)) return Task.FromResult<object?>(null);

            PendingTask? entry;
            lock (_gate) _pending.Remove(key, out entry);
            if (entry is not null)
            {
                var hasErr = msg.TryGetValue("error", out var err) && err is not null;
                Trace?.Invoke($"resp {entry.Type} id={key} {(hasErr ? "error" : "ok")}");
                Respond(entry, msg.GetValueOrDefault("result"), err);
            }
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-progress", args =>
        {
            var msg = args.GetDict(0);
            var key = msg?.GetValueOrDefault("id")?.ToString();
            if (msg is null || string.IsNullOrEmpty(key)) return Task.FromResult<object?>(null);

            PendingTask? entry;
            lock (_gate) _pending.TryGetValue(key, out entry);
            if (entry is not null && entry.Requester.TryGetTarget(out var requester))
            {
                var fwd = new Dictionary<string, object?> { ["id"] = entry.RequestId, ["type"] = entry.Type };
                if (msg.TryGetValue("progress", out var p)) fwd["progress"] = p;
                if (msg.TryGetValue("checkpoint", out var c)) fwd["checkpoint"] = c;
                requester.Send("shared-worker-progress", fwd);
            }
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-abort", args =>
        {
            var msg = args.GetDict(0);
            if (msg is null) return Task.FromResult<object?>(null);
            var key = $"{GetSenderId(bridge)}_{msg.GetValueOrDefault("id")}";
            PendingTask? entry;
            ZaloBridge? handler = null;
            lock (_gate)
            {
                _pending.Remove(key, out entry);
                if (msg.GetValueOrDefault("type") is string type && _handlers.TryGetValue(type, out var w))
                    w.TryGetTarget(out handler);
            }
            if (entry is not null) Respond(entry, null, "Aborted");
            handler?.Send("shared-worker-abort", new Dictionary<string, object?> { ["id"] = key });
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-update-params", args =>
        {
            var msg = args.GetDict(0);
            if (msg is null || msg.GetValueOrDefault("type") is not string type) return Task.FromResult<object?>(null);
            ZaloBridge? handler = null;
            lock (_gate) { if (_handlers.TryGetValue(type, out var w)) w.TryGetTarget(out handler); }
            if (handler is not null)
            {
                var key = $"{GetSenderId(bridge)}_{msg.GetValueOrDefault("id")}";
                handler.Send("shared-worker-update-params", new Dictionary<string, object?>
                {
                    ["id"] = key,
                    ["type"] = type,
                    ["params"] = msg.GetValueOrDefault("params")
                });
            }
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("shared-worker-remote-config-change", args =>
        {
            var cfg = args.GetDict(0)?.GetValueOrDefault("config") ?? args.First;
            if (cfg is not null)
            {
                ZaloBridge? wb;
                lock (_gate) { _lastRemoteConfig = cfg; wb = WorkerBridge; }
                wb?.Send("shared-worker-remote-config-change", cfg);
            }
            return Task.FromResult<object?>(null);
        });
    }

    private static void Respond(PendingTask entry, object? result, object? error)
    {
        if (!entry.Requester.TryGetTarget(out var requester)) return;
        var msg = new Dictionary<string, object?> { ["id"] = entry.RequestId };
        if (result is not null) msg["result"] = result;
        if (error is not null) msg["error"] = error;
        requester.Send("shared-worker-resp", msg);
    }

    private static void ReplyError(ZaloBridge bridge, object? requestId, string error)
    {
        bridge.Send("shared-worker-resp", new Dictionary<string, object?> { ["id"] = requestId, ["error"] = error });
    }
}
