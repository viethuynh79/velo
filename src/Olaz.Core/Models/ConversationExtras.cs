using System.Globalization;
using System.Text;

namespace Olaz.Core.Models;

public enum ConversationTypeFilter
{
    All = 0,
    Unread = 1,
    Focused = 3,
    Other = 4
}

[Flags]
public enum ConversationActionFlags
{
    None = 0,
    Pinned = 1,
    Archived = 2,
    Hidden = 4,
    CannotPin = 8,
    CannotArchive = 16,
    CannotMute = 32,
    CannotDelete = 64,
    NoPinMenu = 128,
    CannotHide = 256,
    UnreadMark = 512
}

public sealed record ConversationLabel(string Id, string Name, string ColorHex, IReadOnlyList<string> ConvIds);

public sealed record StrangerBoxInfo(int Chats, int UnreadChats, int UnreadMessages, string? NewestId);

public sealed class ConversationExtrasState
{
    public const string StrangerBoxId = "stranger_box";
    public bool Loaded { get; set; }
    public List<ConversationLabel> Labels { get; set; } = [];
    public Dictionary<string, string> LabelByConversation { get; set; } = [];
    public bool ArchivedEnabled { get; set; }
    public int TypeFilter { get; set; }
    public List<string> LabelFilterIds { get; set; } = [];
    public List<string> ListIds { get; set; } = [];
    public HashSet<string> StrangerIds { get; set; } = [];
    public List<string> StrangerFolderIds { get; set; } = [];
    public StrangerBoxInfo StrangerBox { get; set; } = new(0, 0, 0, null);
    public bool UnboxStranger { get; set; }

    public ConversationLabel? LabelOf(string convId) =>
        LabelByConversation.TryGetValue(convId, out var lid) ? Labels.FirstOrDefault(l => l.Id == lid) : null;
}

public sealed class ConversationActionsState
{
    public bool Loaded { get; set; }
    public bool HiddenKnown { get; set; }
    public Dictionary<string, ConversationActionFlags> Flags { get; set; } = [];
    public Dictionary<string, long> PinPriorities { get; set; } = [];
    public List<string> PinnedOrder { get; set; } = [];
    public Dictionary<string, string> LeftGroups { get; set; } = [];
    public bool HiddenEnabled { get; set; }
    public bool HasHiddenPin { get; set; }
    public HashSet<string> HiddenIds { get; set; } = [];
    public bool MarkUnreadEnabled { get; set; }

    public ConversationActionFlags GetFlags(string id) => Flags.GetValueOrDefault(id, ConversationActionFlags.None);
    public bool IsHidden(string id) => HiddenIds.Contains(id) || GetFlags(id).HasFlag(ConversationActionFlags.Hidden);
    public bool IsPinned(string id) => GetFlags(id).HasFlag(ConversationActionFlags.Pinned) || PinPriorities.ContainsKey(id);

    /// <summary>Zero-based pin order from Zalo PinDataManager (newest/highest priority first), or <see cref="int.MaxValue"/> if unpinned.</summary>
    public int GetPinRank(string id)
    {
        var idx = PinnedOrder.IndexOf(id);
        return idx >= 0 ? idx : int.MaxValue;
    }

    public long GetPinPriority(string id) =>
        PinPriorities.TryGetValue(id, out var p) ? p : long.MinValue;

    public void SetOptimisticPin(string id, bool pinned)
    {
        var current = GetFlags(id);
        if (pinned)
        {
            Flags[id] = current | ConversationActionFlags.Pinned;
            PinnedOrder.Remove(id);
            PinnedOrder.Insert(0, id);
            var maxPrio = PinPriorities.Count > 0 ? PinPriorities.Values.Max() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PinPriorities[id] = Math.Max(maxPrio + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        else
        {
            var next = current & ~ConversationActionFlags.Pinned;
            if (next == ConversationActionFlags.None) Flags.Remove(id);
            else Flags[id] = next;
            PinnedOrder.Remove(id);
            PinPriorities.Remove(id);
        }
    }

    public void Apply(Dictionary<string, object?> json)
    {
        if (json.GetValueOrDefault("hidden") is Dictionary<string, object?> hidden)
        {
            HiddenKnown = true;
            HiddenEnabled = ModelJson.ToBool(hidden.GetValueOrDefault("enabled"));
            HasHiddenPin = ModelJson.ToBool(hidden.GetValueOrDefault("hasPin"));
            HiddenIds = (hidden.GetValueOrDefault("ids") as List<object?> ?? []).OfType<string>().ToHashSet();
        }
        if (json.GetValueOrDefault("flags") is not Dictionary<string, object?> rawFlags) return;
        Loaded = true;
        var next = new Dictionary<string, ConversationActionFlags>();
        foreach (var (id, val) in rawFlags)
        {
            var bits = ModelJson.ToInt(val);
            if (bits != 0) next[id] = (ConversationActionFlags)bits;
        }
        Flags = next;

        var order = (json.GetValueOrDefault("pinnedIds") as List<object?> ?? []).OfType<string>().ToList();
        var prios = new Dictionary<string, long>();
        if (json.GetValueOrDefault("pinPriorities") is Dictionary<string, object?> rawPrios)
        {
            foreach (var (id, val) in rawPrios)
                prios[id] = ModelJson.ToLong(val);
        }
        // Keep any flag-pinned ids in order list as fallback if pinnedIds wasn't populated
        foreach (var (id, fl) in next)
        {
            if (fl.HasFlag(ConversationActionFlags.Pinned) && !order.Contains(id))
                order.Add(id);
        }
        PinnedOrder = order;
        PinPriorities = prios;

        LeftGroups = (json.GetValueOrDefault("left") as Dictionary<string, object?> ?? [])
            .ToDictionary(kv => kv.Key, kv => kv.Value as string ?? "kick");
        MarkUnreadEnabled = ModelJson.ToBool(json.GetValueOrDefault("markUnread"));
    }
}

public sealed record ContactFriend(
    string Id,
    string Name,
    string ZaloName,
    string? AvatarUrl,
    DateTimeOffset? LastActive,
    bool Online,
    string Section,
    string SortKey);

public sealed record ContactGroup(string Id, string Name, string? AvatarUrl, int Members, string SortKey);

public sealed record FriendRequestItem(string Id, string Name, string? AvatarUrl, string Message, DateTimeOffset? Date);

public sealed record FoundUserInfo(
    string Id,
    string Name,
    string ZaloName,
    string? AvatarUrl,
    string Bio,
    bool IsFriend,
    bool IsSelf,
    bool Requested,
    bool Requesting,
    string DefaultMessage,
    int MaxMessage);

public sealed class ContactsState
{
    public List<ContactFriend> Friends { get; set; } = [];
    public List<ContactGroup> Groups { get; set; } = [];
    public List<FriendRequestItem> Received { get; set; } = [];
    public List<FriendRequestItem> Sent { get; set; } = [];
    public int PendingRequestCount { get; set; }
    public bool FriendsLoaded { get; set; }
    public bool GroupsLoaded { get; set; }
    public string SearchStatus { get; set; } = "idle"; // idle | searching | found | error
    public string? SearchError { get; set; }
    public FoundUserInfo? FoundUser { get; set; }

    /// <summary>Vietnamese diacritic-folded lowercase key (including đ/Đ -> d).</summary>
    public static string FoldVietnamese(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var replaced = text.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(replaced.Length);
        foreach (var ch in replaced)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static ContactFriend? ParseFriend(Dictionary<string, object?> json)
    {
        if (json.GetValueOrDefault("id") is not string id || string.IsNullOrEmpty(id)) return null;
        var name = ModelJson.NonEmptyString(json.GetValueOrDefault("name")) ?? json.GetValueOrDefault("zaloName") as string ?? "";
        var key = FoldVietnamese(name).Trim();
        var section = key.Length > 0 && key[0] is >= 'a' and <= 'z' ? char.ToUpperInvariant(key[0]).ToString() : "#";
        var lastMs = ModelJson.ToLong(json.GetValueOrDefault("lastActive"));
        return new ContactFriend(
            id, name, json.GetValueOrDefault("zaloName") as string ?? "",
            ModelJson.NonEmptyString(json.GetValueOrDefault("avatar")),
            lastMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(lastMs) : null,
            ModelJson.ToBool(json.GetValueOrDefault("online")),
            section, key);
    }

    public static ContactGroup? ParseGroup(Dictionary<string, object?> json)
    {
        if (json.GetValueOrDefault("id") is not string id || string.IsNullOrEmpty(id)) return null;
        var name = json.GetValueOrDefault("name") as string ?? "";
        return new ContactGroup(id, name, ModelJson.NonEmptyString(json.GetValueOrDefault("avatar")), ModelJson.ToInt(json.GetValueOrDefault("members")), FoldVietnamese(name));
    }

    public static FriendRequestItem? ParseRequest(Dictionary<string, object?> json)
    {
        if (json.GetValueOrDefault("id") is not string id || string.IsNullOrEmpty(id)) return null;
        var ms = ModelJson.ToLong(json.GetValueOrDefault("time"));
        return new FriendRequestItem(
            id,
            json.GetValueOrDefault("name") as string ?? "",
            ModelJson.NonEmptyString(json.GetValueOrDefault("avatar")),
            json.GetValueOrDefault("message") as string ?? "",
            ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null);
    }
}

public sealed record StickerTab(int Id, string Name, string? IconUrl, int Count)
{
    public const int RecentId = -2;
}

public sealed record StickerEntry(int CateId, int StickerId, string Url)
{
    public string Key => $"{CateId}_{StickerId}";
}

public sealed record CloudBreakdown(long Photo, long Video, long File, long Voice)
{
    public long Total => Photo + Video + File + Voice;
}

public sealed record CloudPlanInfo(string Kind, string Name, long Quota, long Usage, long Family, long CloudMedia, long MessageBackup, long MyCloud, bool HasKey)
{
    public long Remaining => Math.Max(0, Quota - Usage - Family);
    public double UsageFraction => Quota > 0 ? Math.Clamp((double)(Usage + Family) / Quota, 0, 1) : 0;
}

public sealed record CloudItem(string Id, string Kind, string ConversationId, string ConversationName, long Size, DateTimeOffset? Date, string Title, string Ext);

public sealed class CloudState
{
    public bool Loaded { get; set; }
    public CloudPlanInfo? Plan { get; set; }
    public CloudBreakdown Media { get; set; } = new(0, 0, 0, 0);
    public CloudBreakdown MyCloudTypes { get; set; } = new(0, 0, 0, 0);
    public string? SelfId { get; set; }
    public bool OffloadEnabled { get; set; }
    public bool OffloadAvailable { get; set; }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

public sealed class NotificationSettingsState
{
    public bool IsLoaded { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Sound { get; set; } = true;
    public bool ShowsPreview { get; set; } = true;
    public Dictionary<string, (double StartSec, double DurationSec)> Mutes { get; set; } = [];

    public bool IsMuted(string convId)
    {
        if (!Mutes.TryGetValue(convId, out var m)) return false;
        if (m.DurationSec < 0) return true;
        var until = DateTimeOffset.FromUnixTimeSeconds((long)(m.StartSec + m.DurationSec));
        return until > DateTimeOffset.UtcNow;
    }
}
