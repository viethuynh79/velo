using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Olaz.Core.Runtime;

public enum StorageBackend
{
    IndexedDB,
    Sqlite
}

public enum MainProcessEventKind
{
    LoginSucceeded,
    LoggedOut,
    BadgeChanged
}

public interface IPlatformServices
{
    string GetClipboardText();
    void SetClipboardText(string text);
    List<string> GetClipboardFormats();
    void UpdateBadge(int count);
    void ShowNotification(string id, string title, string body, string? icon, string? tag, bool silent, Action onClick, Action onClose);
    void CloseNotification(string id);
    void OpenPath(string path, bool revealInExplorer);
}

public interface IMainProcessHost
{
    void LoadMainPage(string pageName, Dictionary<string, string> query);
    void StartSharedWorker(Dictionary<string, string> query);
    void StopSharedWorker();
    ZaloBridge MainBridge { get; }
    ZaloBridge? WorkerBridge { get; }
}

/// <summary>
/// C# stand-in for Zalo PC's Electron <c>main.js</c> (<c>ZaloMainProcess.swift</c>).
/// Answers all IPC channels, manages session cookies, storage backend (SQLite/IDB),
/// shared-worker routing, and login &lt;-&gt; main page handoff.
/// </summary>
public sealed class ZaloMainProcess : IDisposable
{
    public static readonly Uri AuthDomain = new("https://wpa.zaloapp.com");
    public static readonly string[] SessionCookieDomains = ["zaloapp.com", "zalo.me", "chat.zalo.me"];
    private const string StorageStoreName = "olaz-storage";

    public ZaloPlatform Platform { get; }
    public PersistentCookieJar Cookies { get; }
    public MediaLoader Media { get; }
    public DownloadManager Downloads { get; }
    public SharedWorkerRouter SharedWorker { get; } = new();
    public StorageBackend Storage { get; }
    public SQLiteHost? Sqlite { get; }
    public string BridgeTablePath { get; }
    public IPlatformServices? PlatformServices { get; set; }
    public IMainProcessHost? Host { get; set; }
    public string BaseOrigin { get; set; } = "http://localhost:47629";

    public event Action<MainProcessEventKind, int>? OnEvent;

    private readonly List<WeakReference<ZaloBridge>> _dbClients = [];
    private readonly List<WeakReference<ZaloBridge>> _scripts = [];
    private readonly List<TaskCompletionSource> _pendingCloseDbs = [];
    private object? _announcedSession;
    private object? _viewerKey;
    private object? _session;
    private bool _pushLoginSuccessAfterLoad;

    public ZaloMainProcess(
        ZaloPlatform platform,
        PersistentCookieJar cookies,
        MediaLoader media,
        string bridgeTablePath,
        StorageBackend? forcedStorage = null)
    {
        Platform = platform;
        Cookies = cookies;
        Media = media;
        BridgeTablePath = bridgeTablePath;
        Downloads = new DownloadManager(platform, media);
        Storage = forcedStorage ?? ChooseStorage(platform);
        Sqlite = Storage == StorageBackend.Sqlite
            ? new SQLiteHost(Path.Combine(platform.UserDataDir, "sqlite", "_production"))
            : null;
        EngineLog.Shared.Write($"main-process: storage backend = {Storage}");
    }

    public bool HasSession => Cookies.HasSessionCookie(AuthDomain);

    public static StorageBackend ChooseStorage(ZaloPlatform platform)
    {
        var env = Environment.GetEnvironmentVariable("OLAZ_STORAGE");
        if (env?.Equals("idb", StringComparison.OrdinalIgnoreCase) == true) return StorageBackend.IndexedDB;
        if (env?.Equals("sqlite", StringComparison.OrdinalIgnoreCase) == true) return StorageBackend.Sqlite;

        var store = platform.ReadStore(StorageStoreName);
        if (store.TryGetValue("backend", out var savedObj) && savedObj is string saved)
        {
            if (saved == "idb") return StorageBackend.IndexedDB;
            if (saved == "sqlite") return StorageBackend.Sqlite;
        }

        var existingIdb = File.Exists(platform.StoreFilePath("database-config"));
        var chosen = existingIdb ? StorageBackend.IndexedDB : StorageBackend.Sqlite;
        platform.WriteStore(StorageStoreName, new Dictionary<string, object?>
        {
            ["backend"] = chosen == StorageBackend.Sqlite ? "sqlite" : "idb",
            ["chosenAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        return chosen;
    }

    public void SwitchStorage(StorageBackend backend)
    {
        Platform.WriteStore(StorageStoreName, new Dictionary<string, object?>
        {
            ["backend"] = backend == StorageBackend.Sqlite ? "sqlite" : "idb",
            ["chosenAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        var store = Platform.ReadStore("database-config");
        foreach (var key in store.Keys.Where(k => k.EndsWith("adp-st", StringComparison.Ordinal) ||
                                                  k.Contains("upgradeRequired", StringComparison.OrdinalIgnoreCase)).ToList())
            store.Remove(key);
        Platform.WriteStore("database-config", store);
    }

    public Dictionary<string, string> PageQuery(bool alreadyLogin = false)
    {
        var q = new Dictionary<string, string>
        {
            ["type"] = Platform.ClientType,
            ["client_version"] = Platform.ClientVersion,
            ["app_version"] = Platform.AppVersion,
            ["about_version"] = "",
            ["new_install"] = "0",
            ["fail_sqlite3"] = "true",
            ["mode_lang"] = ""
        };
        if (alreadyLogin) q["already_login"] = "y";
        return q;
    }

    public void Start()
    {
        if (Host is null) return;
        NormalizeDatabaseAdapterState();
        if (HasSession) Host.StartSharedWorker(PageQuery(alreadyLogin: true));
        Host.LoadMainPage(HasSession ? "index.html" : "login.html", PageQuery());
    }

    public void PageDidStartLoading() => Host?.MainBridge.Send("unload-zlog");

    public void PageDidFinishLoading(string pageName)
    {
        var bridge = Host?.MainBridge;
        if (bridge is null) return;
        bridge.Send("visibility-change", "show");
        bridge.Send("visibility-change", "focus", "1");
        if (pageName == "index.html" && _pushLoginSuccessAfterLoad)
        {
            _pushLoginSuccessAfterLoad = false;
            bridge.Send("login-success");
        }
    }

    public void WorkerDidFinishLoad()
    {
        SharedWorker.WorkerDidFinishLoad();
        if (_viewerKey is not null)
            Host?.WorkerBridge?.Send("receive-viewerkey", _viewerKey);
    }

    public void ResetAccountState()
    {
        _session = null;
        _announcedSession = null;
        _viewerKey = null;
        Downloads.Reset();
        Host?.StopSharedWorker();
        SharedWorker.ResetSession();
        if (Sqlite is not null) _ = Sqlite.CloseAllAsync();
    }

    public void NormalizeDatabaseAdapterState()
    {
        if (Storage != StorageBackend.IndexedDB) return;
        var store = Platform.ReadStore("database-config");
        var changed = false;
        foreach (var (key, value) in store.ToList())
        {
            if (key.EndsWith("adp-st", StringComparison.Ordinal) && value is string jsonStr)
            {
                try
                {
                    using var doc = JsonDocument.Parse(jsonStr);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var map = new Dictionary<string, int>();
                        var dirty = false;
                        foreach (var p in doc.RootElement.EnumerateObject())
                        {
                            var val = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetInt32() : 0;
                            if (val != 0) dirty = true;
                            map[p.Name] = 0;
                        }
                        if (dirty)
                        {
                            store[key] = JsonSerializer.Serialize(map);
                            changed = true;
                        }
                    }
                }
                catch { }
            }
            else if (key.Contains("upgradeRequired", StringComparison.OrdinalIgnoreCase))
            {
                store.Remove(key);
                changed = true;
            }
        }
        if (changed) Platform.WriteStore("database-config", store);
    }

    public void Install(ZaloBridge bridge)
    {
        bridge.LoadIpcTableFromFile(BridgeTablePath);

        // App / Paths
        bridge.Handle("_electron_get-path", a => Task.FromResult<object?>(Platform.GetPath(a.GetString(0) ?? "userData")));
        bridge.HandleSync("_electron_get-path-sync", a => Platform.GetPath(a.GetString(0) ?? "userData"));
        bridge.Handle("_electron_get-app-version", _ => Task.FromResult<object?>(Platform.AppVersion));
        bridge.Handle("_electron_get-app-path", _ => Task.FromResult<object?>(Platform.UserDataDir));
        bridge.HandleSync("_electron_get-app-path-sync", _ => Platform.UserDataDir);
        bridge.HandleSync("electron-store-get-data", _ => new Dictionary<string, object?>
        {
            ["defaultCwd"] = Platform.UserDataDir,
            ["appVersion"] = Platform.AppVersion
        });
        bridge.Handle("get-child-url", _ => Task.FromResult<object?>($"{BaseOrigin}/child.html"));
        bridge.Handle("get-photo-viewer-url", _ => Task.FromResult<object?>($"{BaseOrigin}/popup-viewer.html"));
        bridge.Handle("get-resource-dir", _ => Task.FromResult<object?>($"{BaseOrigin}/"));

        // Storage backend selection
        var useSqlite = Storage == StorageBackend.Sqlite;
        bridge.Handle("sqlite-available", _ => Task.FromResult<object?>(useSqlite));
        bridge.Handle("fail-load-sqlite3", _ => Task.FromResult<object?>(true));
        bridge.Handle("is-migrate-full-done", _ => Task.FromResult<object?>(useSqlite));
        bridge.Handle("get-migrate-local-info", _ => Task.FromResult<object?>(new Dictionary<string, object?> { ["disable_migrate"] = true }));
        bridge.Handle("migratedb:check_need_wait_bu", _ => Task.FromResult<object?>(false));
        bridge.Handle("z-db-corruption-detector", _ => Task.FromResult<object?>(0));
        bridge.Handle("get-name-of-target-script-for-dal-channel-from-host", _ =>
            Task.FromResult<object?>(useSqlite ? "utility-process-sqlite" : "preload-sqlite"));
        bridge.Handle("migratedb:signal_restart", _ =>
        {
            NormalizeDatabaseAdapterState();
            if (HasSession) Host?.StartSharedWorker(PageQuery(alreadyLogin: true));
            else Host?.StopSharedWorker();
            Host?.LoadMainPage(HasSession ? "index.html" : "login.html", PageQuery());
            return Task.FromResult<object?>(null);
        });

        // Cookies
        bridge.Handle("_electron_set-app-cookie", args =>
        {
            var val = args.GetString(0);
            if (!string.IsNullOrEmpty(val))
                Cookies.ReplaceByName("zpw_sek", SessionCookieDomains, val, days: 7, httpOnly: true);
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("_electron_set-cookie", args =>
        {
            var name = args.GetString(0);
            var val = args.GetString(1);
            if (!string.IsNullOrEmpty(name) && val is not null)
            {
                var domain = args.GetString(3) ??
                             (Uri.TryCreate(args.GetString(2), UriKind.Absolute, out var u) ? u.Host : "zalo.me");
                Cookies.SetDomainCookie(name, val, domain, days: 365, httpOnly: false);
            }
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("_electron_clear-cookie", _ =>
        {
            Cookies.ClearZaloCookies();
            return Task.FromResult<object?>(null);
        });

        // Login / Session handoff
        bridge.Handle("login-success", _ =>
        {
            EngineLog.Shared.Write("main-process: login-success -> loading index.html");
            _pushLoginSuccessAfterLoad = true;
            Host?.StartSharedWorker(PageQuery(alreadyLogin: true));
            Host?.LoadMainPage("index.html", PageQuery(alreadyLogin: true));
            OnEvent?.Invoke(MainProcessEventKind.LoginSucceeded, 0);
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("login", _ =>
        {
            ResetAccountState();
            Host?.LoadMainPage("login.html", PageQuery());
            OnEvent?.Invoke(MainProcessEventKind.LoggedOut, 0);
            return Task.FromResult<object?>(null);
        });

        // ScriptCoordinator & MainDatabaseManager
        bridge.Handle("script-connected", _ =>
        {
            PruneWeak(_scripts);
            if (!_scripts.Any(w => w.TryGetTarget(out var t) && ReferenceEquals(t, bridge)))
                _scripts.Add(new WeakReference<ZaloBridge>(bridge));
            if (_announcedSession is not null)
                bridge.Send("new-session", _announcedSession);
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("new-session", args =>
        {
            var payload = args.First;
            _session = payload;
            if (payload is null || (payload is Dictionary<string, object?> d && d.Count == 0))
            {
                _announcedSession = null;
            }
            else
            {
                _announcedSession = payload;
                foreach (var target in LiveTargets(_scripts).Where(t => !ReferenceEquals(t, bridge)))
                    target.Send("new-session", payload);
            }
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("db-authenticated", args =>
        {
            _session = args.First;
            if (_session is null) return Task.FromResult<object?>(null);
            var targets = LiveTargets(_dbClients).ToList();
            if (!targets.Contains(bridge)) targets.Add(bridge);
            foreach (var t in targets) t.Send("db-authenticated", _session);
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("db-client-connected", _ =>
        {
            PruneWeak(_dbClients);
            if (!_dbClients.Any(w => w.TryGetTarget(out var t) && ReferenceEquals(t, bridge)))
                _dbClients.Add(new WeakReference<ZaloBridge>(bridge));
            if (_session is not null)
                bridge.Send("db-authenticated", _session);
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("receive-viewerkey", args =>
        {
            if (args.First is not null)
            {
                _viewerKey = args.First;
                Host?.WorkerBridge?.Send("receive-viewerkey", _viewerKey);
            }
            return Task.FromResult<object?>(null);
        });
        bridge.Handle("db-start-close-dbs", async args =>
        {
            bridge.Send("db-start-close-dbs", args.Items.ToArray());
            if (!bridge.SubscribedChannels.Contains("db-start-close-dbs")) return null;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingCloseDbs.Add(tcs);
            _ = Task.Delay(5000).ContinueWith(_ => FinishCloseDbs());
            await tcs.Task.ConfigureAwait(false);
            return null;
        });
        bridge.Handle("db-finish-close-dbs", _ =>
        {
            FinishCloseDbs();
            return Task.FromResult<object?>(null);
        });

        SharedWorker.Install(bridge);
        Downloads.Install(bridge);

        // Secure storage & trusted-device keychain cipher
        var safeStorage = new SafeStorageVault(Platform);
        var keychain = new KeychainCipher(Platform);
        bridge.Handle("zsafestorage-execute", args =>
            Task.FromResult(safeStorage.Execute(args.GetString(0) ?? "", args.Items.Skip(1).ToList())));
        bridge.Handle("zproto-encrypt-with-keychain", args =>
        {
            var id = args.GetString(0) ?? "";
            var items = (args.GetList(1) ?? []).OfType<byte[]>().ToList();
            return Task.FromResult<object?>(keychain.Encrypt(id, items).Cast<object?>().ToList());
        });
        bridge.Handle("zproto-decrypt-with-keychain", args =>
        {
            var id = args.GetString(0) ?? "";
            var items = (args.GetList(1) ?? []).OfType<byte[]>().ToList();
            return Task.FromResult<object?>(keychain.Decrypt(id, items).Cast<object?>().ToList());
        });

        // Mainless worker unsupported fallback
        object Unsupported() => new Dictionary<string, object?>
        {
            ["error"] = new Dictionary<string, object?> { ["name"] = "NotSupported", ["message"] = "Not supported", ["code"] = "ENOTSUP" }
        };
        bridge.Handle("exec", _ => Task.FromResult<object?>(Unsupported()));
        bridge.Handle("exec_raw", _ => Task.FromResult<object?>(Unsupported()));

        bridge.Handle("get-cpu-infos", _ => Task.FromResult<object?>(new List<object?>
        {
            new Dictionary<string, object?>
            {
                ["pid"] = Environment.ProcessId,
                ["type"] = "Browser",
                ["cpu"] = new Dictionary<string, object?> { ["percentCPUUsage"] = 0, ["idleWakeupsPerSecond"] = 0 },
                ["memory"] = new Dictionary<string, object?> { ["workingSetSize"] = 0, ["peakWorkingSetSize"] = 0 }
            }
        }));

        bridge.Handle("badge-count", args =>
        {
            var count = args.GetInt(0) ?? 0;
            PlatformServices?.UpdateBadge(count);
            OnEvent?.Invoke(MainProcessEventKind.BadgeChanged, count);
            return Task.FromResult<object?>(null);
        });

        // Notifications (_noti_*)
        bridge.Handle("_noti_create", args =>
        {
            var title = args.GetString(0) ?? "Velo";
            var opts = args.GetDict(1) ?? [];
            var body = opts.GetValueOrDefault("body") as string ?? "";
            var icon = opts.GetValueOrDefault("icon") as string;
            var tag = opts.GetValueOrDefault("tag") as string;
            var silent = opts.GetValueOrDefault("silent") is true;
            var id = Guid.NewGuid().ToString("N");
            PlatformServices?.ShowNotification(
                id, title, body, icon, tag, silent,
                onClick: () => bridge.Send("_noti_on-click", new Dictionary<string, object?> { ["id"] = id }),
                onClose: () => bridge.Send("_noti_on-close", new Dictionary<string, object?> { ["id"] = id }));
            bridge.Send("_noti_on-show", new Dictionary<string, object?> { ["id"] = id });
            return Task.FromResult<object?>(id);
        });
        bridge.Handle("_noti_close", args =>
        {
            var id = args.GetString(0);
            if (!string.IsNullOrEmpty(id)) PlatformServices?.CloseNotification(id);
            return Task.FromResult<object?>(null);
        });

        bridge.Handle("__shell__", args =>
        {
            var method = args.GetString(0) ?? "openPath";
            var path = args.GetString(1) ?? "";
            PlatformServices?.OpenPath(path, revealInExplorer: method == "showItemInFolder");
            return Task.FromResult<object?>(true);
        });

        bridge.Handle("__child_process__", _ => throw new BridgeException("EPERM: child_process is not available"));
        bridge.Handle("request-compressed-log-file", _ => Task.FromResult<object?>(new Dictionary<string, object?>
        {
            ["status"] = 2,
            ["data"] = new Dictionary<string, object?> { ["message"] = "Not supported", ["errorData"] = null }
        }));
    }

    private void FinishCloseDbs()
    {
        var waiting = _pendingCloseDbs.ToList();
        _pendingCloseDbs.Clear();
        foreach (var tcs in waiting) tcs.TrySetResult();
    }

    private static void PruneWeak(List<WeakReference<ZaloBridge>> list) =>
        list.RemoveAll(w => !w.TryGetTarget(out _));

    private static IEnumerable<ZaloBridge> LiveTargets(List<WeakReference<ZaloBridge>> list)
    {
        PruneWeak(list);
        foreach (var w in list)
            if (w.TryGetTarget(out var b)) yield return b;
    }

    public void Dispose()
    {
        Downloads.Reset();
        Sqlite?.Dispose();
    }
}

/// <summary>
/// Wires all bridge namespaces, Windows OS facts, clipboard, FS, Crypto, SQLite, and ZaloMainProcess.
/// </summary>
public static class BridgeImplementation
{
    public static readonly string[] Globals =
    [
        "$zcommon", "$znode", "$zwindow", "$zresource", "$zlogger", "$zupdater", "$zapp", "$zdownload",
        "$zdb", "$zsessionManager", "$zmulti", "$zcall", "$zsharedWorker", "$zelectron", "$zelectronNative",
        "$zuri", "$zscreencap", "$zlogin", "$zperf", "$zconfig", "$zMetric", "$zFileManager", "$zpc",
        "$zFeatures", "$zcloud", "$zMsgChannel", "$zscript", "$zInAppPayment", "$capp", "$zbackup",
        "$zpreload", "$zsqlitebw", "$zsafeStorage", "$zMigrateDrive", "$zTFModels", "$znetwork",
        "$zprotocol", "$znoti", "$zsqlite", "__SENTRY_IPC__", "MetriczGlobal"
    ];

    public static void Install(ZaloBridge bridge, ZaloPlatform platform, ZaloMainProcess mainProcess)
    {
        foreach (var g in Globals) bridge.DeclareGlobal(g);
        bridge.Value("$zenv.isPreloaded", true);
        bridge.Value("$zenv.isRenderer", true);

        mainProcess.Install(bridge);

        if (mainProcess.Sqlite is not null)
        {
            mainProcess.Sqlite.Install(bridge);
            bridge.Value("$znode.sqliteHostEnabled", true);
        }

        // electron-store backing
        bridge.Sync("$zelectron.storePath", args => platform.StoreFilePath(args.GetString(0) ?? "config"));
        bridge.Sync("$zelectron.storeRead", args => platform.ReadStore(args.GetString(0) ?? "config"));
        bridge.Sync("$zelectron.storeWrite", args =>
        {
            platform.WriteStore(args.GetString(0) ?? "config", args.GetDict(1) ?? []);
            return null;
        });

        // Windows 11 os.* values for local-modules.js
        var gcMem = GC.GetGCMemoryInfo();
        bridge.Value("$znode.os.__info", new Dictionary<string, object?>
        {
            ["platform"] = "win32",
            ["type"] = "Windows_NT",
            ["eol"] = "\r\n",
            ["release"] = Environment.OSVersion.Version.ToString(),
            ["version"] = Environment.OSVersion.VersionString,
            ["arch"] = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64",
            ["hostname"] = System.Net.Dns.GetHostName(),
            ["homedir"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["tmpdir"] = Path.GetTempPath().TrimEnd('\\'),
            ["totalmem"] = gcMem.TotalAvailableMemoryBytes,
            ["freemem"] = Math.Max(0L, gcMem.TotalAvailableMemoryBytes - gcMem.MemoryLoadBytes),
            ["cpus"] = Environment.ProcessorCount,
            ["uptime"] = Environment.TickCount64 / 1000,
            ["username"] = Environment.UserName,
            ["networkInterfaces"] = BuildNetworkInterfacesJson()
        });

        var fsConsts = new Dictionary<string, object?> { ["F_OK"] = 0, ["R_OK"] = 4, ["W_OK"] = 2, ["X_OK"] = 1 };
        bridge.Value("$znode.fs.constants", fsConsts);
        bridge.Value("$znode.fs.constanst", fsConsts);

        // Clipboard
        bridge.Sync("$zelectronNative.clipboardText", _ => mainProcess.PlatformServices?.GetClipboardText() ?? "");
        bridge.Sync("$zelectronNative.clipboardWriteText", args =>
        {
            mainProcess.PlatformServices?.SetClipboardText(args.GetString(0) ?? "");
            return null;
        });
        bridge.Sync("$zelectronNative.clipboardFormats", _ =>
            (mainProcess.PlatformServices?.GetClipboardFormats() ?? []).Cast<object?>().ToList());

        FileSystemBridge.Install(bridge, platform);
        CryptoBridge.Install(bridge);
    }

    public static string BuildNetworkInterfacesJson()
    {
        try
        {
            var pairs = new List<object?>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var props = nic.GetIPProperties();
                var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                var mac = macBytes.Length == 6
                    ? string.Join(":", macBytes.Select(b => b.ToString("x2")))
                    : "00:00:00:00:00:00";
                var isInternal = nic.NetworkInterfaceType == NetworkInterfaceType.Loopback;

                var addrs = new List<object?>();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                        continue;
                    var family = ua.Address.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6";
                    var mask = ua.IPv4Mask?.ToString() ?? "";
                    addrs.Add(new Dictionary<string, object?>
                    {
                        ["address"] = ua.Address.ToString(),
                        ["netmask"] = mask,
                        ["family"] = family,
                        ["mac"] = mac,
                        ["internal"] = isInternal,
                        ["cidr"] = $"{ua.Address}/{ua.PrefixLength}"
                    });
                }
                if (addrs.Count > 0)
                    pairs.Add(new object?[] { nic.Name, addrs });
            }
            return JsonSerializer.Serialize(pairs);
        }
        catch
        {
            return "[]";
        }
    }
}
