using System.Text;
using System.Text.Json;
using Olaz.Core.Models;
using Olaz.Core.Runtime;
using Xunit;

namespace Olaz.Tests;

public class BridgeAndModelTests
{
    [Fact]
    public async Task Bridge_HandlesAsyncSyncAndBinaryCodec()
    {
        var bridge = new ZaloBridge();
        bridge.Sync("$test.echo", args => args.GetBytes(0));
        bridge.Handle("test-async", args => Task.FromResult<object?>(args.GetString(0)?.ToUpperInvariant()));

        var payload = new byte[] { 1, 2, 3, 255 };
        var syncReq = JsonSerializer.SerializeToUtf8Bytes(new
        {
            path = "$test.echo",
            args = new[] { new { __bytes = Convert.ToBase64String(payload) } }
        });
        var syncResp = bridge.HandleSyncRequest(syncReq);
        using var doc = JsonDocument.Parse(syncResp);
        var b64 = doc.RootElement.GetProperty("value").GetProperty("__bytes").GetString();
        Assert.Equal(payload, Convert.FromBase64String(b64!));

        var (val, err) = await bridge.HandleAsyncMessageAsync(new Dictionary<string, object?>
        {
            ["kind"] = "invoke",
            ["channel"] = "test-async",
            ["args"] = new List<object?> { "olaz" }
        });
        Assert.Null(err);
        Assert.Equal("OLAZ", val);
    }

    [Fact]
    public void CookieJar_MatchesSubdomainsAndPersistsViaDpapi()
    {
        var file = Path.Combine(Path.GetTempPath(), "olaz-cookies-" + Guid.NewGuid().ToString("N") + ".dpapi");
        try
        {
            var jar = new PersistentCookieJar(file);
            jar.ReplaceByName("zpw_sek", ZaloMainProcess.SessionCookieDomains, "tok_abc", days: 7, httpOnly: true);
            Assert.True(jar.HasSessionCookie(ZaloMainProcess.AuthDomain));

            var wsHeader = jar.BuildCookieHeader(new Uri("wss://ws5-msg.chat.zalo.me/ws"));
            Assert.Contains("zpw_sek=tok_abc", wsHeader);

            // Reload from disk (DPAPI)
            var jar2 = new PersistentCookieJar(file);
            Assert.True(jar2.HasSessionCookie(ZaloMainProcess.AuthDomain));

            jar2.ClearZaloCookies();
            Assert.False(jar2.HasSessionCookie(ZaloMainProcess.AuthDomain));
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public void WorkerPatches_PatchWebpackRequireAndSyncGlobalId()
    {
        var subWorker = Encoding.UTF8.GetBytes("function x(){};r.e=function(e){var t=[],n=a[e];return t;}");
        var patchedSub = Encoding.UTF8.GetString(WorkerPatches.ExposeWebpackRequire(subWorker));
        Assert.Contains("self.__swReq=r;r.e=function(e){var t=[],n=a[e]", patchedSub);

        var mainStartup = Encoding.UTF8.GetBytes("await svc.resolveWithRetry(ids,(u=>mgr.default.getGlobalIdsFromUserIds(u)))");
        var patchedMain = Encoding.UTF8.GetString(WorkerPatches.PatchSyncGlobalIdResolver(mainStartup));
        Assert.Contains("window.__swzGlobalIdFallback", patchedMain);
    }

    [Fact]
    public void Platform_IsWritable_RejectsPathTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "olaz-plat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var platform = new ZaloPlatform("26.11.12", "697", Path.Combine(root, "ZaloData"));
            Assert.True(platform.IsWritable(Path.Combine(platform.UserDataDir, "cal", "test.log")));
            Assert.False(platform.IsWritable(Path.Combine(platform.UserDataDir, "..", "..", "Windows", "System32", "evil.dll")));
            Assert.False(platform.IsWritable(@"C:\Windows\System32\cmd.exe"));

            // Hardcoded Windows ZaloPC path redirects transparently into Olaz's isolated ZaloPcDir
            var officialAction = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ZaloPC", "action") + "\\";
            var translated = platform.TranslatePath(officialAction);
            Assert.StartsWith(platform.ZaloPcDir, translated!, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("action\\", translated!, StringComparison.OrdinalIgnoreCase);
            Assert.True(platform.IsWritable(officialAction));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Bridge_ZfileDiskInfo_And_ZlibGzip_WorkOnWindows()
    {
        var root = Path.Combine(Path.GetTempPath(), "olaz-zfile-" + Guid.NewGuid().ToString("N"));
        try
        {
            var platform = new ZaloPlatform("26.11.12", "697", Path.Combine(root, "ZaloData"));
            var bridge = new ZaloBridge();
            FileSystemBridge.Install(bridge, platform);
            CryptoBridge.Install(bridge);

            var (diskVal, diskErr) = await bridge.HandleAsyncMessageAsync(new Dictionary<string, object?>
            {
                ["kind"] = "call",
                ["path"] = "$znode.nativelibs.zfileAddon.diskInfo",
                ["args"] = new List<object?>()
            });
            Assert.Null(diskErr);
            var drives = Assert.IsType<Dictionary<string, object?>>(diskVal);
            Assert.NotEmpty(drives);
            var firstDrive = Assert.IsType<Dictionary<string, object?>>(drives.Values.First());
            Assert.True(Convert.ToInt64(firstDrive["totalSpace"]) > 0);
            Assert.NotNull(firstDrive["label"]);

            var gz = CryptoBridge.GzipBytes(Encoding.UTF8.GetBytes("Olaz sync payload"));
            var plain = Encoding.UTF8.GetString(CryptoBridge.GunzipBytes(gz));
            Assert.Equal("Olaz sync payload", plain);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Models_VietnameseFold_And_ChatMessageParsing()
    {
        Assert.Equal("dong bo tin nhan dien thoai", ContactsState.FoldVietnamese("Đồng bộ tin nhắn điện thoại"));
        Assert.Equal("dat nguyen", ContactsState.FoldVietnamese("Đạt Nguyễn"));

        var msg = ChatMessage.FromDict(new Dictionary<string, object?>
        {
            ["id"] = "12345",
            ["conversationId"] = "u99",
            ["senderName"] = "An",
            ["isMine"] = false,
            ["text"] = "Chào bạn!",
            ["date"] = 1730000000000L,
            ["status"] = "seen",
            ["isE2EE"] = true,
            ["kind"] = new Dictionary<string, object?> { ["type"] = "text" },
            ["quote"] = new Dictionary<string, object?> { ["senderName"] = "Bình", ["text"] = "Hôm nay họp mấy giờ?" },
            ["reactions"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = "5", ["key"] = "/-heart", ["emoji"] = "❤️", ["count"] = 2, ["includesMe"] = true, ["people"] = 2 }
            }
        }, "u99");

        Assert.NotNull(msg);
        Assert.Equal("Chào bạn!", msg!.Text);
        Assert.True(msg.IsE2EE);
        Assert.Equal("Bình", msg.Quote?.SenderName);
        Assert.Single(msg.Reactions);
        Assert.Equal("❤️ 2", msg.Reactions[0].Display);
    }

    [Fact]
    public void ChatFolderStore_PersistsCustomFolders_FiltersSmartTabs_AndCountsUnread()
    {
        var root = Path.Combine(Path.GetTempPath(), "olaz-folders-" + Guid.NewGuid().ToString("N"));
        try
        {
            var platform = new ZaloPlatform("26.11.12", "697", Path.Combine(root, "ZaloData"));
            var store = new ChatFolderStore(platform);

            var custom = new CustomChatFolder
            {
                Id = "work1",
                Name = "Công việc",
                IconGlyph = "\uE821",
                IncludeDirect = false,
                IncludeGroups = true,
                ExcludeMuted = true,
                IncludedConvIds = ["u1"]
            };
            store.UpsertCustomFolder(custom);

            // Reload from disk to verify persistence
            var reloaded = new ChatFolderStore(platform);
            Assert.Single(reloaded.CustomFolders);
            Assert.Equal("Công việc", reloaded.CustomFolders[0].Name);

            var extras = new ConversationExtrasState
            {
                Labels = [new ConversationLabel("lbl1", "Khách hàng", "#E53935", ["u2"])],
                LabelByConversation = new Dictionary<string, string> { ["u2"] = "lbl1" }
            };
            var actions = new ConversationActionsState();
            var noti = new NotificationSettingsState();
            noti.Mutes["gMuted"] = (DateTimeOffset.UtcNow.ToUnixTimeSeconds(), -1);

            var convs = new List<ConversationSummary>
            {
                new("u1", false, "An", null, false, 0, 2, null),
                new("u2", false, "Bình", null, false, 0, 0, null),
                new("g1", true, "Nhóm Dev", null, true, 12, 3, null),
                new("gMuted", true, "Nhóm Spam", null, false, 50, 9, null)
            };

            var tabs = reloaded.BuildRailTabs(extras);
            var groupsTab = tabs.Single(t => t.Kind == ChatFolderKind.Groups);
            var customTab = tabs.Single(t => t.Kind == ChatFolderKind.Custom);
            var labelTab = tabs.Single(t => t.Kind == ChatFolderKind.ZaloLabel);

            Assert.Equal(2, convs.Count(c => ChatFolderStore.MatchesTab(groupsTab, c, null, extras, actions, noti)));
            Assert.Equal(["u1", "g1"], convs.Where(c => ChatFolderStore.MatchesTab(customTab, c, null, extras, actions, noti)).Select(c => c.Id).ToArray());
            Assert.Equal(["u2"], convs.Where(c => ChatFolderStore.MatchesTab(labelTab, c, null, extras, actions, noti)).Select(c => c.Id).ToArray());

            var (unreadAll, unreadUnmuted) = ChatFolderStore.CountUnreadForTab(groupsTab, convs, null, extras, actions, noti);
            Assert.Equal(2, unreadAll);
            Assert.Equal(1, unreadUnmuted);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ConversationActionsState_PreservesPinOrderAndOptimisticPinning()
    {
        var actions = new ConversationActionsState();
        actions.Apply(new Dictionary<string, object?>
        {
            ["flags"] = new Dictionary<string, object?>
            {
                ["cloud"] = (int)ConversationActionFlags.Pinned,
                ["vip"] = (int)ConversationActionFlags.Pinned,
                ["other"] = (int)ConversationActionFlags.UnreadMark
            },
            ["pinnedIds"] = new List<object?> { "vip", "cloud" },
            ["pinPriorities"] = new Dictionary<string, object?>
            {
                ["vip"] = 200L,
                ["cloud"] = 100L
            }
        });

        Assert.True(actions.IsPinned("cloud"));
        Assert.True(actions.IsPinned("vip"));
        Assert.False(actions.IsPinned("other"));
        Assert.Equal(0, actions.GetPinRank("vip"));
        Assert.Equal(1, actions.GetPinRank("cloud"));
        Assert.Equal(int.MaxValue, actions.GetPinRank("other"));

        var now = DateTimeOffset.UtcNow;
        var convs = new List<ConversationSummary>
        {
            new("newest", false, "Newest", null, false, 0, 0, new ConversationPreview("Hi", now, false)),
            new("cloud", false, "Cloud", null, false, 0, 0, new ConversationPreview("Note", now.AddHours(-2), true)),
            new("vip", false, "VIP", null, false, 0, 0, new ConversationPreview("Old", now.AddHours(-5), false))
        };

        var ordered = convs
            .OrderByDescending(c => c.Pinned || actions.IsPinned(c.Id))
            .ThenBy(c => (c.Pinned || actions.IsPinned(c.Id)) ? actions.GetPinRank(c.Id) : int.MaxValue)
            .ThenByDescending(c => (c.Pinned || actions.IsPinned(c.Id)) ? actions.GetPinPriority(c.Id) : long.MinValue)
            .ThenByDescending(c => c.Preview?.Date ?? DateTimeOffset.MinValue)
            .Select(c => c.Id)
            .ToArray();

        Assert.Equal(["vip", "cloud", "newest"], ordered);

        // Optimistic pin pushes newly pinned conversation to very top (rank 0)
        actions.SetOptimisticPin("newest", true);
        Assert.Equal(0, actions.GetPinRank("newest"));
        Assert.True(actions.GetPinPriority("newest") > actions.GetPinPriority("vip"));

        // Optimistic unpin removes it cleanly
        actions.SetOptimisticPin("vip", false);
        Assert.False(actions.IsPinned("vip"));
        Assert.Equal(int.MaxValue, actions.GetPinRank("vip"));
    }
}
