using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Olaz.Core.Runtime;

namespace Olaz.App.Host;

/// <summary>
/// Runs the official Zalo PC renderer (<c>pc-dist</c> out of <c>app.asar</c>) headless inside a
/// Microsoft Edge WebView2 control backed by <see cref="AsarLoopbackServer"/> (<c>http://localhost:&lt;port&gt;</c>).
/// Injects all 20 Olaz HostScripts via <c>webview2-shim.js</c> and routes IPC, networking, console,
/// state snapshots, and async evaluations cleanly across the UI thread.
/// </summary>
public sealed class OfficialClientHost : IRendererChannel, IDisposable
{
    private static readonly string[] OrderedHostScripts =
    [
        "__HOST_ID__",
        "webview2-shim",
        "network-shim",
        "__BRIDGE_SPEC__",
        "local-modules",
        "bridge",
        "sqlite-host",
        "state-adapter",
        "chat-adapter",
        "media-store-adapter",
        "card-actions-adapter",
        "sticker-adapter",
        "composer-adapter",
        "message-actions-adapter",
        "transfer-adapter",
        "conversations-adapter",
        "conversation-actions-adapter",
        "contacts-adapter",
        "group-create-adapter",
        "notification-adapter",
        "zcloud-adapter",
        "poll-adapter",
        "call-adapter"
    ];

    private static CoreWebView2Environment? _sharedEnv;
    private static readonly SemaphoreSlim EnvLock = new(1, 1);

    private readonly DispatcherQueue _dispatcher;
    private readonly AsarLoopbackServer _server;
    private readonly string _hostId;
    private readonly string _userAgent;
    private readonly string _hostScriptsDir;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<object?>> _pendingEvals = new();
    private int _evalSeq;
    private volatile bool _isReady;
    private volatile bool _disposed;

    public WebView2 WebView { get; }
    public ZaloBridge Bridge { get; } = new();
    public NetworkProxy Network { get; }
    public string? CurrentPage { get; private set; }
    public bool IsInitialized { get; private set; }

    public event Action<string>? OnConsole;
    public event Action<Dictionary<string, object?>>? OnState;
    public event Action? OnNavigationStarted;
    public event Action<string>? OnNavigationFinished;
    public event Action<string>? OnNavigationFailed;

    public OfficialClientHost(
        DispatcherQueue dispatcher,
        AsarLoopbackServer server,
        string hostId,
        string userAgent,
        PersistentCookieJar cookies,
        Action<ZaloBridge> configureBridge)
    {
        _dispatcher = dispatcher;
        _server = server;
        _hostId = hostId;
        _userAgent = userAgent;
        _hostScriptsDir = Path.Combine(AppContext.BaseDirectory, "HostScripts");
        Network = new NetworkProxy(userAgent, cookies);
        configureBridge(Bridge);
        _server.RegisterBridge(hostId, Bridge);

        WebView = new WebView2
        {
            Width = 1100,
            Height = 720
        };
        Bridge.Renderer = this;
        Network.Renderer = this;
    }

    public async Task InitializeAsync()
    {
        if (IsInitialized) return;

        var env = await GetSharedEnvironmentAsync();
        await WebView.EnsureCoreWebView2Async(env);
        var core = WebView.CoreWebView2;

        core.Settings.UserAgent = _userAgent;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsWebMessageEnabled = true;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsBuiltInErrorPageEnabled = false;

        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationStarting += OnCoreNavigationStarting;
        core.NavigationCompleted += OnCoreNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.ProcessFailed += OnProcessFailed;

        // Inject all host scripts in exact Olaz boot order before page scripts run.
        foreach (var name in OrderedHostScripts)
        {
            var script = name switch
            {
                "__HOST_ID__" => $"window.__olazHostId = {JsonSerializer.Serialize(_hostId)};",
                "__BRIDGE_SPEC__" => Bridge.SpecScript(),
                _ => LoadHostScript(name)
            };
            if (!string.IsNullOrEmpty(script))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
        }

        _isReady = true;
        IsInitialized = true;
    }

    private static async Task<CoreWebView2Environment> GetSharedEnvironmentAsync()
    {
        if (_sharedEnv is not null) return _sharedEnv;
        await EnvLock.WaitAsync();
        try
        {
            if (_sharedEnv is not null) return _sharedEnv;
            var userDataFolder = Path.Combine(ZaloPlatform.DefaultAppRoot, "WebView2Data");
            Directory.CreateDirectory(userDataFolder);

            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = "--disable-background-timer-throttling --disable-renderer-backgrounding"
            };
            _sharedEnv = await CoreWebView2Environment.CreateWithOptionsAsync("", userDataFolder, options);
            return _sharedEnv;
        }
        finally
        {
            EnvLock.Release();
        }
    }

    private string LoadHostScript(string name)
    {
        var file = Path.Combine(_hostScriptsDir, name + ".js");
        if (!File.Exists(file))
        {
            EngineLog.Shared.Write($"host: missing host script {name}.js");
            return "";
        }
        return File.ReadAllText(file, Encoding.UTF8);
    }

    public void Load(string pageName, Dictionary<string, string> query)
    {
        CurrentPage = pageName;
        var qs = string.Join("&", query.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        var url = $"{_server.BaseOrigin}/{pageName}?{qs}";
        EngineLog.Shared.Write($"host({_hostId}): loading {url}");
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed && WebView.CoreWebView2 is not null)
                WebView.CoreWebView2.Navigate(url);
        });
    }

    public Task<string?> EvaluateScriptAsync(string script)
    {
        if (_disposed || !_isReady) return Task.FromResult<string?>(null);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueued = _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (_disposed || WebView.CoreWebView2 is null) { tcs.TrySetResult(null); return; }
                var res = await WebView.CoreWebView2.ExecuteScriptAsync(script);
                tcs.TrySetResult(res);
            }
            catch (Exception ex)
            {
                EngineLog.Shared.Write($"host eval error: {ex.Message}");
                tcs.TrySetResult(null);
            }
        });
        if (!enqueued) tcs.TrySetResult(null);
        return tcs.Task;
    }

    public async Task<object?> EvaluateAsync(string asyncFunctionBody, int timeoutSeconds = 30)
    {
        if (_disposed || !_isReady) return null;
        var evalId = "ev_" + Interlocked.Increment(ref _evalSeq);
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingEvals[evalId] = tcs;

        var wrapper = $$"""
            (async () => {
              try {
                const __val = await (async () => { {{asyncFunctionBody}} })();
                window.chrome.webview.postMessage({ handler: 'zeval', evalId: {{JsonSerializer.Serialize(evalId)}}, ok: true, value: __val === undefined ? null : __val });
              } catch (e) {
                window.chrome.webview.postMessage({ handler: 'zeval', evalId: {{JsonSerializer.Serialize(evalId)}}, ok: false, error: String(e && e.message || e) });
              }
            })();
            """;

        _ = EvaluateScriptAsync(wrapper);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var reg = cts.Token.Register(() =>
        {
            if (_pendingEvals.TryRemove(evalId, out var p)) p.TrySetResult(null);
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task<object?> EvaluateProvidingFilesAsync(string asyncFunctionBody, IReadOnlyList<string> filePaths, int timeoutSeconds = 60)
    {
        var stagedDescriptors = new List<Dictionary<string, object?>>();
        var tokens = new List<string>();
        foreach (var filePath in filePaths)
        {
            if (!File.Exists(filePath)) continue;
            var token = _server.StageFile(filePath);
            tokens.Add(token);
            var info = new FileInfo(filePath);
            stagedDescriptors.Add(new Dictionary<string, object?>
            {
                ["token"] = token,
                ["name"] = info.Name,
                ["type"] = WorkerPatches.GetMimeType(info.Name),
                ["lastModified"] = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()
            });
        }

        try
        {
            var stagedJson = JsonSerializer.Serialize(stagedDescriptors);
            var combined = $"window.__olazPendingFiles = {stagedJson};\n{asyncFunctionBody}";
            return await EvaluateAsync(combined, timeoutSeconds).ConfigureAwait(false);
        }
        finally
        {
            _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ =>
            {
                foreach (var t in tokens) _server.UnstageFile(t);
            });
        }
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var msg = (Dictionary<string, object?>)JsonConvertHelper.FromElement(doc.RootElement)!;
            var handler = msg.GetValueOrDefault("handler") as string;

            switch (handler)
            {
                case "zlog":
                    OnConsole?.Invoke(msg.GetValueOrDefault("payload")?.ToString() ?? "");
                    break;
                case "zstate":
                    if (msg.GetValueOrDefault("payload") is Dictionary<string, object?> state)
                        OnState?.Invoke(state);
                    break;
                case "zeval":
                {
                    var evalId = msg.GetValueOrDefault("evalId") as string;
                    if (!string.IsNullOrEmpty(evalId) && _pendingEvals.TryRemove(evalId, out var tcs))
                    {
                        var ok = msg.GetValueOrDefault("ok") is true;
                        if (!ok && msg.GetValueOrDefault("error") is string err && !string.IsNullOrEmpty(err))
                            EngineLog.Shared.Write($"host({_hostId}): zeval error: {err}");
                        tcs.TrySetResult(ok ? msg.GetValueOrDefault("value") : null);
                    }
                    break;
                }
                case "zbridge":
                {
                    var reqId = msg.GetValueOrDefault("reqId");
                    var payload = msg.GetValueOrDefault("payload") as Dictionary<string, object?> ?? [];
                    _ = HandleBridgeAsync(reqId, payload);
                    break;
                }
                case "znet":
                {
                    var reqId = msg.GetValueOrDefault("reqId");
                    var payload = msg.GetValueOrDefault("payload") as Dictionary<string, object?> ?? [];
                    _ = HandleNetworkAsync(reqId, payload);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"host: WebMessageReceived error: {ex.Message}");
        }
    }

    private async Task HandleBridgeAsync(object? reqId, Dictionary<string, object?> payload)
    {
        var (value, error) = await Bridge.HandleAsyncMessageAsync(payload);
        PostReply(reqId, value, error);
    }

    private async Task HandleNetworkAsync(object? reqId, Dictionary<string, object?> payload)
    {
        try
        {
            var value = await Network.HandleMessageAsync(payload);
            PostReply(reqId, value, null);
        }
        catch (Exception ex)
        {
            PostReply(reqId, null, ex.Message);
        }
    }

    private void PostReply(object? reqId, object? value, string? error)
    {
        if (reqId is null || _disposed) return;
        var reply = new Dictionary<string, object?>
        {
            ["kind"] = "reply",
            ["reqId"] = reqId,
            ["value"] = value,
            ["error"] = error
        };
        var json = JsonSerializer.Serialize(reply);
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed && WebView.CoreWebView2 is not null)
            {
                try { WebView.CoreWebView2.PostWebMessageAsJson(json); } catch { }
            }
        });
    }

    private void OnCoreNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            var isLocal = args.Uri.StartsWith(_server.BaseOrigin, StringComparison.OrdinalIgnoreCase);
            if (!isLocal && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                args.Cancel = true;
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                return;
            }
        }
        OnNavigationStarted?.Invoke();
    }

    private void OnCoreNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (args.IsSuccess)
        {
            if (CurrentPage is not null) OnNavigationFinished?.Invoke(CurrentPage);
        }
        else
        {
            OnNavigationFailed?.Invoke($"Navigation failed: {args.WebErrorStatus}");
        }
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        EngineLog.Shared.Write($"host({_hostId}): WebView2 process failed ({args.ProcessFailedKind}) — reloading");
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed && WebView.CoreWebView2 is not null)
                WebView.CoreWebView2.Reload();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isReady = false;
        _server.UnregisterBridge(_hostId);
        Network.Dispose();
        foreach (var (_, tcs) in _pendingEvals) tcs.TrySetResult(null);
        _pendingEvals.Clear();
        _dispatcher.TryEnqueue(() =>
        {
            try { WebView.Close(); } catch { }
        });
    }
}
