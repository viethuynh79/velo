using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Olaz.Core.Models;
using Olaz.Core.Runtime;

namespace Olaz.App.Host;

/// <summary>
/// Central observable engine that WinUI 3 binds to (<c>ZaloEngine.swift</c> counterpart).
/// Boots the official Zalo PC runtime inside headless WebView2 (<see cref="OfficialClientHost"/>)
/// and surfaces conversations, messages, contacts, zCloud, stickers, polls, transfers, and settings.
/// </summary>
public sealed partial class ZaloEngine : ObservableObject, IMainProcessHost, IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly ZaloRuntimeLocator _runtimeLocator = new();
    private readonly WindowsPlatformServices _platformServices;

    private OfficialZaloInfo? _install;
    private AsarLoopbackServer? _asarServer;
    private ZaloPlatform? _platform;
    private PersistentCookieJar? _cookies;
    private MediaLoader? _mediaLoader;
    private ZaloMainProcess? _mainProcess;
    private OfficialClientHost? _mainHost;
    private OfficialClientHost? _workerHost;
    private Panel? _hostContainer;
    private CancellationTokenSource? _qrExpiryCts;
    private readonly Dictionary<string, CancellationTokenSource> _typingTimers = new();
    private readonly Dictionary<string, ConversationSummary> _convIndex = new();
    private readonly Dictionary<string, List<ChatMessage>> _messagesByConv = new();
    private readonly Dictionary<string, bool> _hasMoreByConv = new();
    private readonly Dictionary<string, PinnedList> _pinsByConv = new();

    // ---- Observable UI State ----

    private EnginePhase _phase = EnginePhase.Starting;
    public EnginePhase Phase { get => _phase; set => SetProperty(ref _phase, value); }

    private RuntimeSetupProgress _setupProgress = new(RuntimeSetupStep.Looking, "Đang khởi động Velo…");
    public RuntimeSetupProgress SetupProgress { get => _setupProgress; set => SetProperty(ref _setupProgress, value); }

    private string? _setupError;
    public string? SetupError { get => _setupError; set => SetProperty(ref _setupError, value); }

    private LoginState _login = new();
    public LoginState Login { get => _login; set => SetProperty(ref _login, value); }

    private UserProfile? _profile;
    public UserProfile? Profile { get => _profile; set => SetProperty(ref _profile, value); }

    private string? _signOutNotice;
    public string? SignOutNotice { get => _signOutNotice; set => SetProperty(ref _signOutNotice, value); }

    private string? _clientVersion;
    public string? ClientVersion { get => _clientVersion; set => SetProperty(ref _clientVersion, value); }

    private string? _openConversationId;
    public string? OpenConversationId { get => _openConversationId; set => SetProperty(ref _openConversationId, value); }

    private string? _selfConversationId;
    public string? SelfConversationId { get => _selfConversationId; set => SetProperty(ref _selfConversationId, value); }

    private string? _typingIndicator;
    public string? TypingIndicator { get => _typingIndicator; set => SetProperty(ref _typingIndicator, value); }

    private bool _currentChatHasMore;
    public bool CurrentChatHasMore { get => _currentChatHasMore; set => SetProperty(ref _currentChatHasMore, value); }

    private MessageTransferState? _transfer;
    public MessageTransferState? Transfer { get => _transfer; set => SetProperty(ref _transfer, value); }

    private bool _canStartTransfer;
    public bool CanStartTransfer { get => _canStartTransfer; set => SetProperty(ref _canStartTransfer, value); }

    private string? _transferBlockedReason;
    public string? TransferBlockedReason { get => _transferBlockedReason; set => SetProperty(ref _transferBlockedReason, value); }

    private ComposerConfirm? _composerConfirm;
    public ComposerConfirm? ComposerConfirm { get => _composerConfirm; set => SetProperty(ref _composerConfirm, value); }

    private DeleteUndoState? _deleteUndo;
    public DeleteUndoState? DeleteUndo { get => _deleteUndo; set => SetProperty(ref _deleteUndo, value); }

    private string? _toastMessage;
    public string? ToastMessage { get => _toastMessage; set => SetProperty(ref _toastMessage, value); }

    private int _unreadBadgeCount;
    public int UnreadBadgeCount { get => _unreadBadgeCount; set => SetProperty(ref _unreadBadgeCount, value); }

    private StorageBackend _storageBackend = StorageBackend.Sqlite;
    public StorageBackend StorageBackend { get => _storageBackend; set => SetProperty(ref _storageBackend, value); }

    private PinnedList _currentPins = PinnedList.Empty;
    public PinnedList CurrentPins { get => _currentPins; set => SetProperty(ref _currentPins, value); }

    private List<ConversationSummary> _conversations = [];
    private List<ChatMessage> _currentMessages = [];

    public IReadOnlyList<ConversationSummary> Conversations => _conversations;
    public IReadOnlyList<ChatMessage> CurrentMessages => _currentMessages;

    public ConversationExtrasState ConversationExtras { get; } = new();
    public ConversationActionsState ConversationActions { get; } = new();
    public ContactsState Contacts { get; } = new();
    public CloudState Cloud { get; } = new();
    public NotificationSettingsState NotificationSettings { get; } = new();
    public ChatFolderStore Folders { get; private set; } = new();

    public event Action? ConversationsChanged;
    public event Action<string, bool>? CurrentMessagesChanged;
    public event Action? ConversationExtrasChanged;
    public event Action? ContactsChanged;
    public event Action? CloudChanged;
    public event Action? NotificationsChanged;
    public event Action? FoldersChanged;
    public event Action<string>? OpenConversationRequested;

    public OfficialClientHost? MainHost => _mainHost;
    public MediaLoader? MediaLoader => _mediaLoader;
    public ZaloBridge MainBridge => _mainHost!.Bridge;
    public ZaloBridge? WorkerBridge => _workerHost?.Bridge;

    public ZaloEngine(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _platformServices = new WindowsPlatformServices(dispatcher);
        _platformServices.OnBadgeUpdated += count => UnreadBadgeCount = count;
        _platformServices.OnInAppToastFallback += (title, body) => ShowToast($"{title}: {body}");
    }

    /// <summary>
    /// Attaches the invisible panel on <c>MainWindow</c> that hosts the headless WebView2 controls.
    /// </summary>
    public void AttachHostContainer(Panel container) => _hostContainer = container;

    public async Task StartAsync()
    {
        if (_mainHost is not null) return;
        Phase = EnginePhase.Preparing;
        SetupError = null;
        try
        {
            _install = await _runtimeLocator.EnsureRuntimeAsync(p =>
            {
                _dispatcher.TryEnqueue(() => SetupProgress = p);
            });
            await BootAsync(_install);
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"engine: runtime setup failed: {ex.Message}");
            SetupError = ex.Message;
            SetupProgress = new RuntimeSetupProgress(RuntimeSetupStep.Failed, ex.Message);
        }
    }

    public Task RetrySetupAsync() => StartAsync();

    private async Task BootAsync(OfficialZaloInfo install)
    {
        ClientVersion = $"{install.Version} (v{install.ClientVersion})";
        ClientFingerprint.ClientVersion = install.ClientVersion;

        _asarServer = new AsarLoopbackServer(install.Asar);
        _platform = new ZaloPlatform(install.Version, install.ClientVersion);
        Folders = new ChatFolderStore(_platform);
        Folders.Changed += () => _dispatcher.TryEnqueue(() => FoldersChanged?.Invoke());
        _cookies = new PersistentCookieJar(Path.Combine(_platform.UserDataDir, "olaz-cookies.dpapi"));
        _mediaLoader = new MediaLoader(_cookies);

        var bridgeTablePath = Path.Combine(AppContext.BaseDirectory, "Resources", "bridge-table.json");
        _mainProcess = new ZaloMainProcess(_platform, _cookies, _mediaLoader, bridgeTablePath)
        {
            PlatformServices = _platformServices,
            Host = this,
            BaseOrigin = _asarServer.BaseOrigin
        };
        StorageBackend = _mainProcess.Storage;
        _mainProcess.OnEvent += OnMainProcessEvent;

        var ua = ClientFingerprint.BuildUserAgent(_platform.ClientType, _platform.ClientVersion);
        _mainHost = new OfficialClientHost(_dispatcher, _asarServer, "main", ua, _cookies, bridge =>
        {
            BridgeImplementation.Install(bridge, _platform, _mainProcess);
        });

        _mainHost.OnConsole += line =>
        {
            var official = line.StartsWith("[log]") || line.StartsWith("[info]");
            if (!official || line.Contains("[adapter]") || line.Contains("[chat]") || line.Contains("[transfer]") || line.Contains("[sqlite-host]"))
                EngineLog.Shared.Write("console " + (line.Length > 300 ? line[..300] : line));
        };
        _mainHost.Bridge.Trace = (key, args) =>
        {
            if (key.Contains("ZLog") ||
                key.StartsWith("$zelectron.store") ||
                key.StartsWith("$znode.sqliteHost") ||
                key.StartsWith("$zFileManager.readLogRange") ||
                key.StartsWith("$zFileManager.writeLogRange") ||
                key.StartsWith("$zFileManager.initBinaryLogFile") ||
                key == "$znode.fs.existsSync" ||
                key == "ipc:send-metrics") return;
            EngineLog.Shared.Write($"bridge {key}{EngineLog.Shape(args)}");
        };
        _mainHost.Bridge.OnHandlerError = (key, ex) => EngineLog.Shared.Write($"bridge-error {key}: {ex.Message}");
        _mainHost.Network.OnRequestCompleted = (m, u, s) => EngineLog.Shared.Write($"net {s} {m} {u.Host}{u.AbsolutePath}");
        _mainHost.Network.SocketTrace = line => EngineLog.Shared.Write(line);
        _mainHost.Network.ResponseObserver = ObserveNetworkResponse;
        _mainHost.OnState += HandleState;
        _mainHost.OnNavigationStarted += () => _mainProcess.PageDidStartLoading();
        _mainHost.OnNavigationFinished += OnMainPageFinished;
        _mainHost.OnNavigationFailed += err => EngineLog.Shared.Write($"nav-error: {err}");

        _hostContainer?.Children.Add(_mainHost.WebView);
        await _mainHost.InitializeAsync();

        EngineLog.Shared.Write($"engine: started Zalo {install.Version} (UA={ua}), hasSession={_mainProcess.HasSession}");
        Phase = _mainProcess.HasSession ? EnginePhase.SigningIn : EnginePhase.Login;
        if (Phase == EnginePhase.Login) Login = new LoginState(LoginStep.Generating);
        _mainProcess.Start();
    }

    // ---- IMainProcessHost ----

    public void LoadMainPage(string pageName, Dictionary<string, string> query) => _mainHost?.Load(pageName, query);

    public void StartSharedWorker(Dictionary<string, string> query)
    {
        if (_install is null || _asarServer is null || _platform is null || _cookies is null || _mainProcess is null) return;
        StopSharedWorker();
        if (Environment.GetEnvironmentVariable("OLAZ_NO_SHARED_WORKER") is not null) return;

        var ua = ClientFingerprint.BuildUserAgent(_platform.ClientType, _platform.ClientVersion);
        var worker = new OfficialClientHost(_dispatcher, _asarServer, "worker", ua, _cookies, bridge =>
        {
            BridgeImplementation.Install(bridge, _platform, _mainProcess);
        });
        worker.OnConsole += line =>
        {
            if (line.Contains("do open indexeddb")) return;
            var official = line.StartsWith("[log]") || line.StartsWith("[info]");
            if (!official || line.Contains("[adapter]") || line.Contains("[transfer]"))
                EngineLog.Shared.Write("sw-console " + (line.Length > 260 ? line[..260] : line));
        };
        worker.OnNavigationFinished += _ => _mainProcess.WorkerDidFinishLoad();
        _mainProcess.SharedWorker.RegisterWorker(worker.Bridge);
        _workerHost = worker;

        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                _hostContainer?.Children.Add(worker.WebView);
                await worker.InitializeAsync();
                worker.Load("shared-worker.html", query);
            }
            catch (Exception ex)
            {
                EngineLog.Shared.Write($"sw-init failed: {ex.Message}");
            }
        });
    }

    public void StopSharedWorker()
    {
        var w = _workerHost;
        if (w is null) return;
        _workerHost = null;
        _mainProcess?.SharedWorker.ResetWorker(w.Bridge);
        _dispatcher.TryEnqueue(() =>
        {
            _hostContainer?.Children.Remove(w.WebView);
            w.Dispose();
        });
    }

    // ---- Lifecycle & Navigation ----

    private void OnMainProcessEvent(MainProcessEventKind kind, int value)
    {
        _dispatcher.TryEnqueue(() =>
        {
            switch (kind)
            {
                case MainProcessEventKind.LoginSucceeded:
                    CancelQrExpiry();
                    SignOutNotice = null;
                    Phase = EnginePhase.SigningIn;
                    break;
                case MainProcessEventKind.LoggedOut:
                    ResetUiState();
                    Phase = EnginePhase.Login;
                    Login = new LoginState(LoginStep.Generating);
                    break;
            }
        });
    }

    private void OnMainPageFinished(string page)
    {
        _mainProcess?.PageDidFinishLoading(page);
        _dispatcher.TryEnqueue(() =>
        {
            if (page == "index.html")
            {
                if (Phase == EnginePhase.SigningIn) Phase = EnginePhase.Ready;
                _ = CallAdapterAsync("__zaloConvActions", "republish");
            }
        });
    }

    public void RefreshQr()
    {
        if (_mainHost is null || _mainProcess is null) return;
        CancelQrExpiry();
        Login = new LoginState(LoginStep.Generating);
        Phase = EnginePhase.Login;
        _mainHost.Load("login.html", _mainProcess.PageQuery());
    }

    public void LogOut()
    {
        _cookies?.ClearZaloCookies();
        _mainProcess?.ResetAccountState();
        ResetUiState();
        RefreshQr();
    }

    public void SwitchStorageAndRestart(StorageBackend target)
    {
        _mainProcess?.SwitchStorage(target);
        StorageBackend = target;
        LogOut();
        ShowToast($"Đã chuyển bộ lưu trữ sang {(target == StorageBackend.Sqlite ? "SQLite" : "IndexedDB")}. Vui lòng đăng nhập lại.");
    }

    private void ResetUiState()
    {
        Profile = null;
        OpenConversationId = null;
        SelfConversationId = null;
        TypingIndicator = null;
        Transfer = null;
        ComposerConfirm = null;
        DeleteUndo = null;
        CurrentPins = PinnedList.Empty;
        _convIndex.Clear();
        _messagesByConv.Clear();
        _hasMoreByConv.Clear();
        _pinsByConv.Clear();
        _conversations = [];
        _currentMessages = [];
        ConversationsChanged?.Invoke();
        CurrentMessagesChanged?.Invoke("", true);
    }

    // ---- Network observer (QR long-poll + kickout) ----

    private void ObserveNetworkResponse(Uri url, int status, byte[] body)
    {
        if (url.AbsolutePath.EndsWith("/api/session/kickout-info", StringComparison.OrdinalIgnoreCase))
        {
            _dispatcher.TryEnqueue(() =>
            {
                SignOutNotice = "Tài khoản của bạn vừa đăng nhập trên một Zalo PC khác nên phiên này đã bị đăng xuất. Zalo chỉ cho phép một phiên máy tính cho mỗi tài khoản.";
            });
            return;
        }

        if (!url.Host.StartsWith("qr-id.", StringComparison.OrdinalIgnoreCase) || status != 200) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var root = (Dictionary<string, object?>)JsonConvertHelper.FromElement(doc.RootElement)!;
            var data = root.GetValueOrDefault("data") as Dictionary<string, object?> ?? root;
            var code = ModelJson.ToInt(root.GetValueOrDefault("error_code"));
            if (code == -20) return; // multi-layer QR2 triggered by page itself

            _dispatcher.TryEnqueue(() =>
            {
                if (Phase != EnginePhase.Login) return;
                if (data.GetValueOrDefault("display_name") is string name && !string.IsNullOrEmpty(name))
                {
                    Login = Login with
                    {
                        Step = LoginStep.WaitingConfirm,
                        ConfirmDisplayName = name,
                        ConfirmAvatarUrl = ModelJson.NonEmptyString(data.GetValueOrDefault("avatar"))
                    };
                }
                else if (code != 0 && root.GetValueOrDefault("error_message") is string err && !string.IsNullOrEmpty(err))
                {
                    Login = Login with { Step = LoginStep.Failed, ErrorMessage = err };
                }
            });
        }
        catch { }
    }

    // ---- State dispatch from all HostScripts (`zstate`) ----

    private void HandleState(Dictionary<string, object?> state)
    {
        _dispatcher.TryEnqueue(() => HandleStateOnUi(state));
    }

    private void HandleStateOnUi(Dictionary<string, object?> state)
    {
        var page = state.GetValueOrDefault("page") as string;
        if (page == "login")
        {
            if (Phase != EnginePhase.Login) return;
            if (ModelJson.ToBool(state.GetValueOrDefault("invalid")) && Login.Step == LoginStep.WaitingScan)
            {
                CancelQrExpiry();
                Login = Login with { Step = LoginStep.Expired };
                return;
            }
            if (state.GetValueOrDefault("qr") is string qrDataUrl && !string.IsNullOrEmpty(qrDataUrl))
            {
                var (bytes, isSvg) = ModelJson.DecodeDataUrl(qrDataUrl);
                if (bytes is not null)
                {
                    var ev = state.GetValueOrDefault("event") as string;
                    EngineLog.Shared.Write($"login: QR received ({bytes.Length} bytes, svg={isSvg}, ev={ev ?? "dom"})");
                    Login = Login with
                    {
                        QrImageBytes = bytes,
                        IsQrSvg = isSvg,
                        Step = ev is "qr" or "qr2" || Login.Step == LoginStep.Generating ? LoginStep.WaitingScan : Login.Step,
                        IsSecondQr = ev == "qr2" || (ev != "qr" && Login.IsSecondQr)
                    };
                    ScheduleQrExpiry();
                }
            }
            return;
        }

        if (page != "main") return;
        if (Phase == EnginePhase.SigningIn) Phase = EnginePhase.Ready;

        if (state.TryGetValue("user", out var uObj) && uObj is Dictionary<string, object?> u)
        {
            var uid = u.GetValueOrDefault("userId") as string;
            if (!string.IsNullOrEmpty(uid))
            {
                Profile = new UserProfile(
                    uid,
                    ModelJson.NonEmptyString(u.GetValueOrDefault("displayName")) ?? u.GetValueOrDefault("zaloName") as string ?? "",
                    ModelJson.NonEmptyString(u.GetValueOrDefault("avatar")),
                    ModelJson.NonEmptyString(u.GetValueOrDefault("phoneNumber")));
            }
        }
        if (state.ContainsKey("conversations")) MergeConversations(state);
        if (state.TryGetValue("chat", out var chObj) && chObj is Dictionary<string, object?> chat) MergeChat(chat);
        if (state.TryGetValue("typing", out var tyObj) && tyObj is Dictionary<string, object?> ty) HandleTyping(ty);
        if (state.TryGetValue("pins", out var pinObj) && pinObj is Dictionary<string, object?> pins) HandlePins(pins);
        if (state.TryGetValue("compose", out var cmpObj) && cmpObj is Dictionary<string, object?> cmp) HandleComposeEvent(cmp);
        if (state.TryGetValue("conversationExtras", out var exObj) && exObj is Dictionary<string, object?> ex) HandleConversationExtras(ex);
        if (state.TryGetValue("convActions", out var caObj) && caObj is Dictionary<string, object?> ca) HandleConversationActions(ca);
        if (state.TryGetValue("contacts", out var ctObj) && ctObj is Dictionary<string, object?> ct) HandleContacts(ct);
        if (state.TryGetValue("zcloud", out var clObj) && clObj is Dictionary<string, object?> cl) HandleCloud(cl);
        if (state.ContainsKey("transfer")) Transfer = MessageTransferState.FromDict(state.GetValueOrDefault("transfer") as Dictionary<string, object?>);
        if (state.TryGetValue("transferAvailable", out var taObj) && taObj is Dictionary<string, object?> ta)
        {
            CanStartTransfer = ModelJson.ToBool(ta.GetValueOrDefault("canStart"));
            TransferBlockedReason = ModelJson.NonEmptyString(ta.GetValueOrDefault("reason"));
        }
        if (state.TryGetValue("notification", out var nObj) && nObj is Dictionary<string, object?> noti) HandleNotificationState(noti);
    }

    private void MergeConversations(Dictionary<string, object?> state)
    {
        var reset = state.TryGetValue("reset", out var rObj) ? ModelJson.ToBool(rObj) : !state.ContainsKey("removed");
        if (reset) _convIndex.Clear();
        if (state.GetValueOrDefault("removed") is List<object?> removed)
        {
            foreach (var id in removed.OfType<string>()) _convIndex.Remove(id);
        }
        if (state.GetValueOrDefault("conversations") is List<object?> rows)
        {
            foreach (var row in rows.OfType<Dictionary<string, object?>>())
            {
                var summary = ConversationSummary.FromDict(row);
                if (summary is not null) _convIndex[summary.Id] = summary;
            }
        }

        ResortConversations();
    }

    public bool IsConversationPinned(ConversationSummary conv) =>
        conv.Pinned || ConversationActions.IsPinned(conv.Id);

    private void ResortConversations()
    {
        var sorted = _convIndex.Values
            .OrderByDescending(IsConversationPinned)
            .ThenBy(c => IsConversationPinned(c) ? ConversationActions.GetPinRank(c.Id) : int.MaxValue)
            .ThenByDescending(c => IsConversationPinned(c) ? ConversationActions.GetPinPriority(c.Id) : long.MinValue)
            .ThenByDescending(c => c.Preview?.Date ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _conversations = sorted;
        ConversationsChanged?.Invoke();
    }

    private void MergeChat(Dictionary<string, object?> chat)
    {
        var convId = chat.GetValueOrDefault("convId") as string;
        if (string.IsNullOrEmpty(convId)) return;

        var reset = ModelJson.ToBool(chat.GetValueOrDefault("reset"));
        var list = reset ? new List<ChatMessage>() : (_messagesByConv.TryGetValue(convId, out var existing) ? existing : new List<ChatMessage>());

        if (chat.GetValueOrDefault("removed") is List<object?> removed)
        {
            var remSet = removed.OfType<string>().ToHashSet();
            if (remSet.Count > 0) list.RemoveAll(m => remSet.Contains(m.Id));
        }

        var indexMap = new Dictionary<string, int>(list.Count);
        for (var i = 0; i < list.Count; i++) indexMap[list[i].Id] = i;

        var needsSort = reset;
        if (chat.GetValueOrDefault("messages") is List<object?> rows)
        {
            foreach (var row in rows.OfType<Dictionary<string, object?>>())
            {
                var msg = ChatMessage.FromDict(row, convId);
                if (msg is null) continue;
                if (indexMap.TryGetValue(msg.Id, out var at))
                {
                    if (list[at].Date != msg.Date) needsSort = true;
                    list[at] = msg;
                }
                else
                {
                    if (list.Count > 0 && msg.Date < list[^1].Date) needsSort = true;
                    indexMap[msg.Id] = list.Count;
                    list.Add(msg);
                }
            }
        }

        if (needsSort)
            list = list.Select((m, i) => (m, i)).OrderBy(x => x.m.Date).ThenBy(x => x.i).Select(x => x.m).ToList();

        _messagesByConv[convId] = list;
        if (chat.TryGetValue("hasMore", out var hmObj))
            _hasMoreByConv[convId] = ModelJson.ToBool(hmObj);

        if (convId == OpenConversationId)
        {
            SyncCurrentMessages(convId, isSwitch: false);
        }
    }

    private void SyncCurrentMessages(string convId, bool isSwitch)
    {
        CurrentChatHasMore = _hasMoreByConv.GetValueOrDefault(convId, false);
        CurrentPins = _pinsByConv.GetValueOrDefault(convId, PinnedList.Empty);
        var list = _messagesByConv.GetValueOrDefault(convId, []);
        _currentMessages = [.. list];
        CurrentMessagesChanged?.Invoke(convId, isSwitch);
    }

    private void HandleTyping(Dictionary<string, object?> ty)
    {
        var convId = ty.GetValueOrDefault("convId") as string;
        var name = (ty.GetValueOrDefault("name") as string ?? "").Trim();
        if (string.IsNullOrEmpty(convId)) return;

        if (_typingTimers.TryGetValue(convId, out var prev)) { prev.Cancel(); prev.Dispose(); }
        if (string.IsNullOrEmpty(name))
        {
            if (convId == OpenConversationId) TypingIndicator = null;
            return;
        }
        if (convId == OpenConversationId) TypingIndicator = $"{name} đang nhập…";
        var cts = new CancellationTokenSource();
        _typingTimers[convId] = cts;
        _ = Task.Delay(5000, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _dispatcher.TryEnqueue(() => { if (convId == OpenConversationId) TypingIndicator = null; });
        });
    }

    private void HandlePins(Dictionary<string, object?> pins)
    {
        var convId = pins.GetValueOrDefault("convId") as string;
        if (string.IsNullOrEmpty(convId)) return;
        var parsed = PinnedList.FromDict(pins);
        _pinsByConv[convId] = parsed;
        if (convId == OpenConversationId) CurrentPins = parsed;
    }

    private void HandleComposeEvent(Dictionary<string, object?> cmp)
    {
        var kind = cmp.GetValueOrDefault("kind") as string;
        if (kind == "toast" && cmp.GetValueOrDefault("text") is string text && !string.IsNullOrEmpty(text))
            ShowToast(text);
        else if (kind == "confirm" && cmp.GetValueOrDefault("token") is string token)
        {
            ComposerConfirm = new ComposerConfirm(
                token,
                cmp.GetValueOrDefault("convId") as string ?? "",
                cmp.GetValueOrDefault("title") as string ?? "Xác nhận",
                cmp.GetValueOrDefault("message") as string ?? "",
                cmp.GetValueOrDefault("ok") as string ?? "OK",
                cmp.GetValueOrDefault("cancel") as string ?? "Hủy");
        }
    }

    private void HandleConversationExtras(Dictionary<string, object?> json)
    {
        ConversationExtras.Loaded = true;
        if (ModelJson.NonEmptyString(json.GetValueOrDefault("selfConversationId")) is string selfId)
            SelfConversationId = selfId;

        if (json.GetValueOrDefault("labels") is List<object?> labelRows)
        {
            var labels = new List<ConversationLabel>();
            var map = new Dictionary<string, string>();
            foreach (var r in labelRows.OfType<Dictionary<string, object?>>())
            {
                if (r.GetValueOrDefault("id") is not string id) continue;
                var convIds = (r.GetValueOrDefault("convIds") as List<object?> ?? []).OfType<string>().ToList();
                labels.Add(new ConversationLabel(id, r.GetValueOrDefault("name") as string ?? "", r.GetValueOrDefault("color") as string ?? "#0068FF", convIds));
                foreach (var cid in convIds) map[cid] = id;
            }
            ConversationExtras.Labels = labels;
            ConversationExtras.LabelByConversation = map;
        }
        if (json.TryGetValue("archivedEnabled", out var arch)) ConversationExtras.ArchivedEnabled = ModelJson.ToBool(arch);
        if (json.GetValueOrDefault("listIds") is List<object?> listIds) ConversationExtras.ListIds = listIds.OfType<string>().ToList();
        if (json.GetValueOrDefault("strangerIds") is List<object?> sIds) ConversationExtras.StrangerIds = sIds.OfType<string>().ToHashSet();
        if (json.GetValueOrDefault("strangerFolderIds") is List<object?> sfIds) ConversationExtras.StrangerFolderIds = sfIds.OfType<string>().ToList();
        if (json.GetValueOrDefault("strangerBox") is Dictionary<string, object?> sb)
        {
            ConversationExtras.StrangerBox = new StrangerBoxInfo(
                ModelJson.ToInt(sb.GetValueOrDefault("chats")),
                ModelJson.ToInt(sb.GetValueOrDefault("unreadChats")),
                ModelJson.ToInt(sb.GetValueOrDefault("unreadMessages")),
                ModelJson.NonEmptyString(sb.GetValueOrDefault("newestId")));
        }
        ConversationExtrasChanged?.Invoke();
    }

    private void HandleConversationActions(Dictionary<string, object?> json)
    {
        ConversationActions.Apply(json);
        if (_convIndex.Count > 0)
            ResortConversations();
        ConversationExtrasChanged?.Invoke();
    }

    private void HandleContacts(Dictionary<string, object?> json)
    {
        if (json.GetValueOrDefault("friends") is List<object?> fRows)
        {
            Contacts.Friends = fRows.OfType<Dictionary<string, object?>>().Select(ContactsState.ParseFriend).OfType<ContactFriend>().ToList();
            Contacts.FriendsLoaded = true;
        }
        if (json.GetValueOrDefault("groups") is List<object?> gRows)
        {
            Contacts.Groups = gRows.OfType<Dictionary<string, object?>>().Select(ContactsState.ParseGroup).OfType<ContactGroup>().ToList();
            Contacts.GroupsLoaded = true;
        }
        if (json.GetValueOrDefault("received") is List<object?> rRows)
            Contacts.Received = rRows.OfType<Dictionary<string, object?>>().Select(ContactsState.ParseRequest).OfType<FriendRequestItem>().ToList();
        if (json.GetValueOrDefault("sent") is List<object?> sRows)
            Contacts.Sent = sRows.OfType<Dictionary<string, object?>>().Select(ContactsState.ParseRequest).OfType<FriendRequestItem>().ToList();
        if (json.TryGetValue("pendingRequestCount", out var pc)) Contacts.PendingRequestCount = Math.Max(0, ModelJson.ToInt(pc));
        if (json.GetValueOrDefault("search") is Dictionary<string, object?> sr)
        {
            Contacts.SearchStatus = sr.GetValueOrDefault("status") as string ?? "idle";
            Contacts.SearchError = sr.GetValueOrDefault("error") as string;
            if (sr.GetValueOrDefault("user") is Dictionary<string, object?> u && u.GetValueOrDefault("id") is string uid)
            {
                Contacts.FoundUser = new FoundUserInfo(
                    uid,
                    u.GetValueOrDefault("name") as string ?? "",
                    u.GetValueOrDefault("zaloName") as string ?? "",
                    ModelJson.NonEmptyString(u.GetValueOrDefault("avatar")),
                    u.GetValueOrDefault("bio") as string ?? "",
                    ModelJson.ToBool(u.GetValueOrDefault("isFriend")),
                    ModelJson.ToBool(u.GetValueOrDefault("isSelf")),
                    ModelJson.ToBool(u.GetValueOrDefault("requested")),
                    ModelJson.ToBool(u.GetValueOrDefault("requesting")),
                    u.GetValueOrDefault("defaultMessage") as string ?? "",
                    ModelJson.ToInt(u.GetValueOrDefault("maxMessage")));
            }
            else Contacts.FoundUser = null;
        }
        if (json.GetValueOrDefault("notice") is Dictionary<string, object?> n && n.GetValueOrDefault("text") is string nt && !string.IsNullOrEmpty(nt))
            ShowToast(nt);
        ContactsChanged?.Invoke();
    }

    private void HandleCloud(Dictionary<string, object?> json)
    {
        Cloud.Loaded = true;
        if (ModelJson.NonEmptyString(json.GetValueOrDefault("selfId")) is string sid) Cloud.SelfId = sid;
        if (json.GetValueOrDefault("plan") is Dictionary<string, object?> p)
        {
            Cloud.Plan = new CloudPlanInfo(
                p.GetValueOrDefault("kind") as string ?? "free",
                p.GetValueOrDefault("name") as string ?? "Zalo Cloud",
                ModelJson.ToLong(p.GetValueOrDefault("quota")),
                ModelJson.ToLong(p.GetValueOrDefault("usage")),
                ModelJson.ToLong(p.GetValueOrDefault("family")),
                ModelJson.ToLong(p.GetValueOrDefault("cloudMedia")),
                ModelJson.ToLong(p.GetValueOrDefault("messageBackup")),
                ModelJson.ToLong(p.GetValueOrDefault("myCloud")),
                ModelJson.ToBool(p.GetValueOrDefault("hasKey")));
        }
        if (json.GetValueOrDefault("media") is Dictionary<string, object?> m)
            Cloud.Media = new CloudBreakdown(ModelJson.ToLong(m.GetValueOrDefault("photo")), ModelJson.ToLong(m.GetValueOrDefault("video")), ModelJson.ToLong(m.GetValueOrDefault("file")), ModelJson.ToLong(m.GetValueOrDefault("voice")));
        if (json.GetValueOrDefault("settings") is Dictionary<string, object?> s)
        {
            Cloud.OffloadEnabled = ModelJson.ToBool(s.GetValueOrDefault("offloadEnabled"));
            Cloud.OffloadAvailable = ModelJson.ToBool(s.GetValueOrDefault("offloadAvailable"));
        }
        CloudChanged?.Invoke();
    }

    private void HandleNotificationState(Dictionary<string, object?> noti)
    {
        var kind = noti.GetValueOrDefault("kind") as string;
        if (kind == "ready")
        {
            _ = CallAdapterAsync("__zaloNotification", "setPermission", "granted");
            _ = CallAdapterAsync("__zaloNotification", "refresh");
        }
        else if (kind == "requestPermission")
        {
            _ = CallAdapterAsync("__zaloNotification", "permissionResult", "granted");
        }
        else if (kind == "settings")
        {
            NotificationSettings.IsLoaded = true;
            if (noti.TryGetValue("enabled", out var en)) NotificationSettings.Enabled = ModelJson.ToBool(en);
            if (noti.TryGetValue("sound", out var sn)) NotificationSettings.Sound = ModelJson.ToBool(sn);
            var mutes = new Dictionary<string, (double, double)>();
            if (noti.GetValueOrDefault("mutes") is List<object?> list)
            {
                foreach (var entry in list.OfType<Dictionary<string, object?>>())
                {
                    if (entry.GetValueOrDefault("id") is string id && !string.IsNullOrEmpty(id))
                        mutes[id] = (ModelJson.ToDouble(entry.GetValueOrDefault("startTime")), ModelJson.ToDouble(entry.GetValueOrDefault("duration")));
                }
            }
            NotificationSettings.Mutes = mutes;
            NotificationsChanged?.Invoke();
        }
    }

    // ---- Feature Actions (UI -> JS Adapters) ----

    public void OpenConversation(string convId)
    {
        var isSwitch = OpenConversationId != convId;
        OpenConversationId = convId;
        TypingIndicator = null;
        SyncCurrentMessages(convId, isSwitch);
        _ = CallAdapterAsync("__zaloChat", "open", convId);
        _ = CallAdapterAsync("__zaloMsgActions", "watchPins", convId);
        _ = CallAdapterAsync("__zaloChat", "markRead", convId);
        OpenConversationRequested?.Invoke(convId);
    }

    public void LoadOlderMessages(string convId) => _ = CallAdapterAsync("__zaloChat", "loadMore", convId);

    public async Task<bool> SendTextAsync(string convId, string text, string? quoteMsgId = null, List<MessageMention>? mentions = null)
    {
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed)) return true;
        var wireMentions = (mentions ?? []).Select(m => new Dictionary<string, object?>
        {
            ["pos"] = m.Pos, ["len"] = m.Len, ["uid"] = m.Uid, ["type"] = m.IsAll ? 1 : 0
        }).ToList();
        var result = await CallAdapterAsync("__zaloChat", "sendText", convId, trimmed, quoteMsgId, wireMentions);
        var ok = result as string == "sent";
        if (!ok) ShowToast("Không gửi được tin nhắn. Hãy thử lại.");
        return ok;
    }

    public async Task<List<MentionCandidate>> GetMentionCandidatesAsync(string convId, string query, List<string> excluded)
    {
        var res = await CallAdapterAsync("__zaloChat", "mentionCandidates", convId, query, excluded);
        var outList = new List<MentionCandidate>();
        if (res is List<object?> rows)
        {
            foreach (var r in rows.OfType<Dictionary<string, object?>>())
            {
                if (r.GetValueOrDefault("id") is not string uid || string.IsNullOrEmpty(uid)) continue;
                var isAll = ModelJson.ToBool(r.GetValueOrDefault("isAll"));
                var name = isAll ? "All" : (r.GetValueOrDefault("name") as string ?? "").Trim();
                if (!string.IsNullOrEmpty(name))
                    outList.Add(new MentionCandidate(uid, name, ModelJson.NonEmptyString(r.GetValueOrDefault("avatar")), isAll));
            }
        }
        return outList;
    }

    public void ReactToMessage(string convId, string msgId, string emoji) =>
        _ = CallAdapterAsync("__zaloChat", "react", convId, msgId, emoji);

    public async Task RecallMessageAsync(string convId, string msgId)
    {
        var res = await CallAdapterAsync("__zaloMsgActions", "recall", convId, msgId) as Dictionary<string, object?>;
        var status = res?.GetValueOrDefault("status") as string;
        if (status == "done")
        {
            ShowToast("Đã thu hồi tin nhắn");
        }
        else
        {
            EngineLog.Shared.Write($"engine: recall failed conv={convId} msg={msgId} status={status ?? "null"}");
            ShowToast(res?.GetValueOrDefault("text") as string ?? "Thu hồi tin nhắn không thành công");
        }
    }

    public async Task<bool> DeleteMessageForMeAsync(string convId, string msgId, bool confirmed = true)
    {
        var res = await CallAdapterAsync("__zaloMsgActions", "deleteForMe", convId, msgId, confirmed) as Dictionary<string, object?>;
        var status = res?.GetValueOrDefault("status") as string;
        if (status == "confirm")
        {
            res = await CallAdapterAsync("__zaloMsgActions", "deleteForMe", convId, msgId, true) as Dictionary<string, object?>;
            status = res?.GetValueOrDefault("status") as string;
        }

        if (status == "done")
        {
            // Immediate optimistic local removal so deletion feels instantaneous; Undo restores via Redux sync.
            if (_messagesByConv.TryGetValue(convId, out var list))
            {
                var removedCount = list.RemoveAll(m => m.Id == msgId);
                if (removedCount > 0 && convId == OpenConversationId)
                    SyncCurrentMessages(convId, isSwitch: false);
            }

            if (res?.GetValueOrDefault("undo") is Dictionary<string, object?> undo)
            {
                var id = undo.GetValueOrDefault("id") as string ?? "";
                var ms = Math.Max(4000, ModelJson.ToInt(undo.GetValueOrDefault("ms")));
                DeleteUndo = new DeleteUndoState(id, convId, Math.Max(1, ModelJson.ToInt(undo.GetValueOrDefault("count"))), DateTimeOffset.UtcNow.AddMilliseconds(ms));
                _ = Task.Delay(ms).ContinueWith(_ => _dispatcher.TryEnqueue(() =>
                {
                    if (DeleteUndo?.Id == id)
                    {
                        DeleteUndo = null;
                        _ = CallAdapterAsync("__zaloMsgActions", "dropDelete", id);
                    }
                }));
            }
            else
            {
                ShowToast("Đã xóa tin nhắn");
            }
            return true;
        }

        EngineLog.Shared.Write($"engine: deleteForMe failed conv={convId} msg={msgId} status={status ?? "null"}");
        ShowToast(res?.GetValueOrDefault("text") as string ?? "Không thể xóa tin nhắn");
        return false;
    }

    public async Task UndoDeleteAsync()
    {
        var current = DeleteUndo;
        if (current is null) return;
        DeleteUndo = null;
        var res = await CallAdapterAsync("__zaloMsgActions", "undoDelete", current.Id) as Dictionary<string, object?>;
        if (res?.GetValueOrDefault("status") as string == "done")
            ShowToast("Đã khôi phục tin nhắn");
    }

    public void CommitDeleteUndo()
    {
        var current = DeleteUndo;
        if (current is null) return;
        DeleteUndo = null;
        _ = CallAdapterAsync("__zaloMsgActions", "commitDelete", current.Id);
    }

    public async Task ForwardMessageAsync(string convId, string msgId, List<string> targets)
    {
        var res = await CallAdapterAsync("__zaloMsgActions", "forward", convId, msgId, targets) as Dictionary<string, object?>;
        ShowToast(res?.GetValueOrDefault("status") as string == "done"
            ? "Đã chuyển tiếp tin nhắn"
            : res?.GetValueOrDefault("text") as string ?? "Chuyển tiếp không thành công");
    }

    public async Task PinMessageAsync(string convId, string msgId)
    {
        var res = await CallAdapterAsync("__zaloMsgActions", "pin", convId, msgId, null) as Dictionary<string, object?>;
        if (res?.GetValueOrDefault("status") as string == "done") ShowToast("Đã ghim tin nhắn");
        else ShowToast(res?.GetValueOrDefault("text") as string ?? "Không thể ghim tin nhắn");
    }

    public async Task UnpinItemAsync(string convId, string pinRef)
    {
        await CallAdapterAsync("__zaloMsgActions", "unpin", convId, pinRef);
    }

    public async Task ToggleStarMessageAsync(string convId, string msgId, bool on)
    {
        var res = await CallAdapterAsync("__zaloMsgActions", "star", convId, msgId, on) as Dictionary<string, object?>;
        if (res?.GetValueOrDefault("status") as string == "done")
            ShowToast(on ? "Đã đánh dấu tin nhắn" : "Đã bỏ đánh dấu tin nhắn");
    }

    // Composer "+"
    public async Task SendMediaFilesAsync(string convId, IReadOnlyList<string> filePaths, bool asDocuments = false)
    {
        if (_mainHost is null || filePaths.Count == 0) return;
        var method = asDocuments ? "sendFiles" : "sendMedia";
        var script = $"const c = window.__zaloCompose; if (!c || !c.{method}) return {{status:'not-ready'}}; return await c.{method}({JsonSerializer.Serialize(convId)});";
        var res = await _mainHost.EvaluateProvidingFilesAsync(script, filePaths) as Dictionary<string, object?>;
        var status = res?.GetValueOrDefault("status") as string;
        if (status is not ("done" or "cancelled"))
            ShowToast(res?.GetValueOrDefault("text") as string ?? "Không gửi được tệp.");
    }

    public async Task SendMyContactCardAsync(string convId, bool withPhone = true)
    {
        var res = await CallAdapterAsync("__zaloCompose", "sendMyCard", convId, withPhone) as Dictionary<string, object?>;
        ShowToast(res?.GetValueOrDefault("status") as string == "done"
            ? "Đã gửi danh thiếp của bạn"
            : res?.GetValueOrDefault("text") as string ?? "Không gửi được danh thiếp");
    }

    public async Task CreateReminderAsync(string convId, string title, DateTimeOffset startTime, int repeat = 0, bool pin = false)
    {
        var opts = new Dictionary<string, object?>
        {
            ["title"] = title,
            ["startTime"] = startTime.ToUnixTimeMilliseconds(),
            ["repeat"] = repeat,
            ["needPin"] = pin
        };
        var res = await CallAdapterAsync("__zaloCompose", "createReminder", convId, opts) as Dictionary<string, object?>;
        ShowToast(res?.GetValueOrDefault("status") as string == "done"
            ? "Đã tạo nhắc hẹn"
            : res?.GetValueOrDefault("text") as string ?? "Không tạo được nhắc hẹn");
    }

    public void AnswerComposerConfirm(bool ok)
    {
        var c = ComposerConfirm;
        if (c is null) return;
        ComposerConfirm = null;
        _ = CallAdapterAsync("__zaloCompose", "answer", c.Id, ok);
    }

    // Media resolution (local copy / E2EE / zCloud fallback)
    public async Task<string?> ResolveMediaLocalPathAsync(string convId, string msgId, string kind = "photo")
    {
        var res = await CallAdapterAsync("__zaloChat", "resolveMedia", convId, msgId, kind) as Dictionary<string, object?>;
        if (res?.GetValueOrDefault("state") as string == "ok" &&
            res.GetValueOrDefault("path") is string p && Path.IsPathRooted(p) && File.Exists(p))
            return p;
        return null;
    }

    // Shared media ("Kho lưu trữ")
    public async Task<(List<ChatMessage> Items, string? Cursor, bool More)> LoadSharedMediaAsync(string convId, string kind, string? cursor = null, int limit = 40)
    {
        var res = await CallAdapterAsync("__zaloMediaStore", "page", convId, kind, cursor, limit) as Dictionary<string, object?>;
        if (res is null) return ([], null, false);
        var items = (res.GetValueOrDefault("items") as List<object?> ?? [])
            .OfType<Dictionary<string, object?>>()
            .Select(r => ChatMessage.FromDict(r, convId))
            .OfType<ChatMessage>()
            .ToList();
        return (items, ModelJson.NonEmptyString(res.GetValueOrDefault("cursor")), ModelJson.ToBool(res.GetValueOrDefault("more")));
    }

    // Stickers
    public async Task<List<StickerTab>> GetStickerTabsAsync()
    {
        var res = await CallAdapterAsync("__zaloSticker", "categories") as List<object?>;
        return (res ?? []).OfType<Dictionary<string, object?>>()
            .Select(r => new StickerTab(ModelJson.ToInt(r.GetValueOrDefault("id")), r.GetValueOrDefault("name") as string ?? "", ModelJson.NonEmptyString(r.GetValueOrDefault("icon")), ModelJson.ToInt(r.GetValueOrDefault("count"))))
            .ToList();
    }

    public async Task<List<StickerEntry>> GetStickersInTabAsync(int tabId)
    {
        var res = await CallAdapterAsync("__zaloSticker", "category", tabId) as Dictionary<string, object?>;
        var rows = res?.GetValueOrDefault("stickers") as List<object?> ?? [];
        return rows.OfType<Dictionary<string, object?>>()
            .Where(r => !string.IsNullOrEmpty(r.GetValueOrDefault("url") as string))
            .Select(r => new StickerEntry(ModelJson.ToInt(r.GetValueOrDefault("cateId")), ModelJson.ToInt(r.GetValueOrDefault("id")), r.GetValueOrDefault("url") as string ?? ""))
            .ToList();
    }

    public async Task SendStickerAsync(string convId, StickerEntry sticker, string source = "category")
    {
        var target = new Dictionary<string, object?> { ["cateId"] = sticker.CateId, ["id"] = sticker.StickerId };
        await CallAdapterAsync("__zaloSticker", "send", convId, target, source, new Dictionary<string, object?>());
    }

    // Conversation actions & filters
    public void SetConversationFilter(ConversationTypeFilter filter, List<string>? labelIds = null) =>
        _ = CallAdapterAsync("__zaloConversations", "setFilter", (int)filter, labelIds ?? []);

    public void SetConversationLabel(string convId, string? labelId) =>
        _ = CallAdapterAsync("__zaloConversations", "setConvLabel", convId, labelId);

    public async Task TogglePinConversationAsync(string convId, bool pin)
    {
        var res = await CallAdapterAsync("__zaloConvActions", pin ? "pin" : "unpin", convId) as Dictionary<string, object?>;
        var ok = ModelJson.ToBool(res?.GetValueOrDefault("ok"));
        var full = ModelJson.ToBool(res?.GetValueOrDefault("full"));
        if (ok)
        {
            ConversationActions.SetOptimisticPin(convId, pin);
            ResortConversations();
            ConversationExtrasChanged?.Invoke();
        }
        if (full)
        {
            var limit = Math.Max(1, ModelJson.ToInt(res?.GetValueOrDefault("limit")));
            ShowToast($"Đã đạt giới hạn {limit} hội thoại ghim. Hãy bỏ ghim bớt 1 hội thoại trước.");
            return;
        }
        if (res?.GetValueOrDefault("text") is string t && !string.IsNullOrEmpty(t)) ShowToast(t);
    }

    public async Task ToggleArchiveConversationAsync(string convId, bool toOther)
    {
        var res = await CallAdapterAsync("__zaloConvActions", toOther ? "archive" : "unarchive", convId) as Dictionary<string, object?>;
        if (res?.GetValueOrDefault("text") is string t && !string.IsNullOrEmpty(t)) ShowToast(t);
    }

    public async Task MarkConversationReadAsync(string convId, bool read) =>
        await CallAdapterAsync("__zaloConvActions", read ? "markRead" : "markUnread", convId);

    public async Task DeleteConversationAsync(string convId)
    {
        var res = await CallAdapterAsync("__zaloConvActions", "deleteConversation", convId) as Dictionary<string, object?>;
        var ok = ModelJson.ToBool(res?.GetValueOrDefault("ok"));
        if (ok)
        {
            _convIndex.Remove(convId);
            _messagesByConv.Remove(convId);
            if (OpenConversationId == convId)
            {
                OpenConversationId = null;
                _currentMessages = [];
                CurrentMessagesChanged?.Invoke("", true);
            }
            ResortConversations();
            ShowToast("Đã xóa hội thoại");
        }
        else
        {
            EngineLog.Shared.Write($"engine: deleteConversation failed conv={convId}");
            var t = res?.GetValueOrDefault("text") as string;
            ShowToast(!string.IsNullOrEmpty(t) ? t : "Không thể xóa hội thoại");
        }
    }

    // Notifications & Mute
    public void SetNotificationsEnabled(bool enabled)
    {
        NotificationSettings.Enabled = enabled;
        NotificationSettings.Sound = enabled;
        _ = CallAdapterAsync("__zaloNotification", "setEnabled", enabled);
    }

    public void SetNotificationSound(bool enabled)
    {
        NotificationSettings.Sound = enabled;
        _ = CallAdapterAsync("__zaloNotification", "setSound", enabled);
    }

    public void MuteConversation(string convId, int mode) => _ = CallAdapterAsync("__zaloNotification", "mute", convId, mode);
    public void UnmuteConversation(string convId) => _ = CallAdapterAsync("__zaloNotification", "unmute", convId);

    // Contacts
    public void RefreshContacts() => _ = CallAdapterAsync("__zaloContacts", "refresh");
    public void AcceptFriendRequest(string id) => _ = CallAdapterAsync("__zaloContacts", "accept", id);
    public void DeclineFriendRequest(string id) => _ = CallAdapterAsync("__zaloContacts", "decline", id);
    public void CancelFriendRequest(string id) => _ = CallAdapterAsync("__zaloContacts", "cancel", id);
    public void FindFriendByPhone(string phone)
    {
        Contacts.SearchStatus = "searching";
        ContactsChanged?.Invoke();
        _ = CallAdapterAsync("__zaloContacts", "search", phone.Trim());
    }
    public void SendFriendRequest(string uid, string message) => _ = CallAdapterAsync("__zaloContacts", "sendRequest", uid, message);

    // Cloud
    public void RefreshCloud() => _ = CallAdapterAsync("__zaloCloud", "refresh");
    public async Task<List<CloudItem>> ListCloudItemsAsync(string? kind = null, int offset = 0, int limit = 60)
    {
        var opts = new Dictionary<string, object?> { ["convId"] = "", ["kind"] = kind ?? "", ["sort"] = "date", ["dir"] = "desc", ["offset"] = offset, ["limit"] = limit };
        var res = await CallAdapterAsync("__zaloCloud", "list", opts) as Dictionary<string, object?>;
        var rows = res?.GetValueOrDefault("items") as List<object?> ?? [];
        return rows.OfType<Dictionary<string, object?>>()
            .Select(r =>
            {
                var ms = ModelJson.ToLong(r.GetValueOrDefault("date"));
                return new CloudItem(
                    r.GetValueOrDefault("id") as string ?? "",
                    r.GetValueOrDefault("kind") as string ?? "other",
                    r.GetValueOrDefault("convId") as string ?? "",
                    r.GetValueOrDefault("convName") as string ?? "",
                    ModelJson.ToLong(r.GetValueOrDefault("size")),
                    ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
                    r.GetValueOrDefault("title") as string ?? "",
                    r.GetValueOrDefault("ext") as string ?? "");
            })
            .ToList();
    }

    public async Task DownloadAndOpenCloudItemAsync(string key)
    {
        var res = await CallAdapterAsync("__zaloCloud", "fetch", key) as Dictionary<string, object?>;
        if (res?.GetValueOrDefault("state") as string == "ok" && res.GetValueOrDefault("path") is string p && File.Exists(p))
            _platformServices.OpenPath(p, revealInExplorer: true);
        else
            ShowToast("Không tải được mục zCloud này.");
    }

    // Phone -> PC transfer sync
    public void StartPhoneSync() => _ = CallAdapterAsync("__zaloTransfer", "start");
    public void RespondToTransfer(bool accept) => _ = CallAdapterAsync("__zaloTransfer", "respond", accept, Transfer?.AdapterPhaseName);
    public void DismissTransfer()
    {
        var phaseName = Transfer?.AdapterPhaseName;
        Transfer = null;
        _ = CallAdapterAsync("__zaloTransfer", "dismiss", phaseName);
    }

    // Copy helper
    public void CopyText(string text)
    {
        _platformServices.SetClipboardText(text);
        ShowToast("Đã sao chép");
    }

    public void OpenLocalOrWebUrl(string url) => _platformServices.OpenPath(url, revealInExplorer: false);

    public void ShowToast(string message)
    {
        _dispatcher.TryEnqueue(() =>
        {
            ToastMessage = message;
            var snapshot = message;
            _ = Task.Delay(3500).ContinueWith(_ => _dispatcher.TryEnqueue(() =>
            {
                if (ToastMessage == snapshot) ToastMessage = null;
            }));
        });
    }

    // ---- Internal adapter RPC ----

    private async Task<object?> CallAdapterAsync(string globalObject, string method, params object?[] args)
    {
        if (_mainHost is null) return null;
        var argsJson = JsonSerializer.Serialize(args);
        var body = $"const o = window.{globalObject}; if (!o || typeof o.{method} !== 'function') return null; return await o.{method}(...{argsJson});";
        return await _mainHost.EvaluateAsync(body);
    }

    private void ScheduleQrExpiry()
    {
        CancelQrExpiry();
        var cts = new CancellationTokenSource();
        _qrExpiryCts = cts;
        _ = Task.Delay(TimeSpan.FromSeconds(100), cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                _dispatcher.TryEnqueue(() =>
                {
                    if (Phase == EnginePhase.Login && Login.Step == LoginStep.WaitingScan)
                        Login = Login with { Step = LoginStep.Expired };
                });
            }
        });
    }

    private void CancelQrExpiry()
    {
        _qrExpiryCts?.Cancel();
        _qrExpiryCts?.Dispose();
        _qrExpiryCts = null;
    }

    public void Dispose()
    {
        CancelQrExpiry();
        StopSharedWorker();
        _mainHost?.Dispose();
        _mainProcess?.Dispose();
        _mediaLoader?.Dispose();
        _asarServer?.Dispose();
        _install?.Dispose();
    }
}
