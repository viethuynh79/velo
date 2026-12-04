using System.Text.Json;
using Olaz.Core.Runtime;

namespace Olaz.Core.Models;

public enum ChatFolderKind
{
    All,
    Personal,
    Groups,
    Unread,
    ZaloLabel,
    Custom,
    Archived,
    Strangers
}

/// <summary>
/// User-configurable Telegram-style chat folder persisted locally in <c>olaz-folders.json</c>.
/// Matches conversations by type rules (direct / groups / unread / exclude muted), Zalo labels,
/// and explicit include/exclude conversation IDs.
/// </summary>
public sealed class CustomChatFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string IconGlyph { get; set; } = "\uE8B7"; // Folder
    public bool IncludeDirect { get; set; } = true;
    public bool IncludeGroups { get; set; } = true;
    public bool UnreadOnly { get; set; }
    public bool ExcludeMuted { get; set; }
    public List<string> LabelIds { get; set; } = [];
    public List<string> IncludedConvIds { get; set; } = [];
    public List<string> ExcludedConvIds { get; set; } = [];

    public bool Matches(
        ConversationSummary conv,
        string? selfConvId,
        ConversationExtrasState extras,
        ConversationActionsState actions,
        NotificationSettingsState noti)
    {
        if (ExcludedConvIds.Contains(conv.Id)) return false;
        if (IncludedConvIds.Contains(conv.Id)) return true;

        var isSelf = !string.IsNullOrEmpty(selfConvId) && conv.Id == selfConvId;
        var isUnread = conv.Unread > 0 || actions.GetFlags(conv.Id).HasFlag(ConversationActionFlags.UnreadMark);
        var isMuted = noti.IsMuted(conv.Id);

        if (UnreadOnly && !isUnread) return false;
        if (ExcludeMuted && isMuted) return false;

        if (LabelIds.Count > 0)
        {
            var convLabel = extras.LabelByConversation.GetValueOrDefault(conv.Id);
            if (string.IsNullOrEmpty(convLabel) || !LabelIds.Contains(convLabel)) return false;
        }

        if (conv.IsGroup) return IncludeGroups;
        if (!isSelf) return IncludeDirect;
        return IncludeDirect;
    }

    public Dictionary<string, object?> ToDict() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["icon"] = IconGlyph,
        ["includeDirect"] = IncludeDirect,
        ["includeGroups"] = IncludeGroups,
        ["unreadOnly"] = UnreadOnly,
        ["excludeMuted"] = ExcludeMuted,
        ["labelIds"] = LabelIds.Cast<object?>().ToList(),
        ["includedConvIds"] = IncludedConvIds.Cast<object?>().ToList(),
        ["excludedConvIds"] = ExcludedConvIds.Cast<object?>().ToList()
    };

    public static CustomChatFolder? FromDict(Dictionary<string, object?> d)
    {
        var name = (d.GetValueOrDefault("name") as string ?? "").Trim();
        if (string.IsNullOrEmpty(name)) return null;
        return new CustomChatFolder
        {
            Id = ModelJson.NonEmptyString(d.GetValueOrDefault("id")) ?? Guid.NewGuid().ToString("N")[..8],
            Name = name,
            IconGlyph = ModelJson.NonEmptyString(d.GetValueOrDefault("icon")) ?? "\uE8B7",
            IncludeDirect = d.ContainsKey("includeDirect") ? ModelJson.ToBool(d["includeDirect"]) : true,
            IncludeGroups = d.ContainsKey("includeGroups") ? ModelJson.ToBool(d["includeGroups"]) : true,
            UnreadOnly = ModelJson.ToBool(d.GetValueOrDefault("unreadOnly")),
            ExcludeMuted = ModelJson.ToBool(d.GetValueOrDefault("excludeMuted")),
            LabelIds = (d.GetValueOrDefault("labelIds") as List<object?> ?? []).OfType<string>().ToList(),
            IncludedConvIds = (d.GetValueOrDefault("includedConvIds") as List<object?> ?? []).OfType<string>().ToList(),
            ExcludedConvIds = (d.GetValueOrDefault("excludedConvIds") as List<object?> ?? []).OfType<string>().ToList()
        };
    }
}

/// <summary>
/// Descriptor for a single entry shown in the Telegram Folder Rail.
/// </summary>
public sealed record ChatFolderTab(
    string Id,
    string Name,
    string IconGlyph,
    ChatFolderKind Kind,
    string? AccentHex = null,
    string? ZaloLabelId = null,
    CustomChatFolder? Custom = null);

/// <summary>
/// Manages built-in smart folders, Zalo labels as folders, and persisted custom folders,
/// plus deterministic filtering and unread badge counts for each folder.
/// </summary>
public sealed class ChatFolderStore
{
    private const string StoreName = "olaz-folders";
    private readonly ZaloPlatform? _platform;

    public List<CustomChatFolder> CustomFolders { get; } = [];
    public event Action? Changed;

    public ChatFolderStore(ZaloPlatform? platform = null)
    {
        _platform = platform;
        Load();
    }

    public void Load()
    {
        CustomFolders.Clear();
        if (_platform is null) return;
        var raw = _platform.ReadStore(StoreName);
        if (raw.GetValueOrDefault("folders") is List<object?> list)
        {
            foreach (var item in list.OfType<Dictionary<string, object?>>())
            {
                if (CustomChatFolder.FromDict(item) is { } folder)
                    CustomFolders.Add(folder);
            }
        }
    }

    public void Save()
    {
        _platform?.WriteStore(StoreName, new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["folders"] = CustomFolders.Select(f => (object?)f.ToDict()).ToList()
        });
        Changed?.Invoke();
    }

    public void UpsertCustomFolder(CustomChatFolder folder)
    {
        var idx = CustomFolders.FindIndex(f => f.Id == folder.Id);
        if (idx >= 0) CustomFolders[idx] = folder;
        else CustomFolders.Add(folder);
        Save();
    }

    public void RemoveCustomFolder(string folderId)
    {
        if (CustomFolders.RemoveAll(f => f.Id == folderId) > 0)
            Save();
    }

    public void ToggleConversationInFolder(string folderId, string convId)
    {
        var folder = CustomFolders.FirstOrDefault(f => f.Id == folderId);
        if (folder is null) return;
        if (folder.IncludedConvIds.Contains(convId))
        {
            folder.IncludedConvIds.Remove(convId);
            if (!folder.ExcludedConvIds.Contains(convId))
                folder.ExcludedConvIds.Add(convId);
        }
        else
        {
            folder.ExcludedConvIds.Remove(convId);
            folder.IncludedConvIds.Add(convId);
        }
        Save();
    }

    public List<ChatFolderTab> BuildRailTabs(ConversationExtrasState extras)
    {
        var tabs = new List<ChatFolderTab>
        {
            new("all", "Tất cả", "\uE8BD", ChatFolderKind.All),
            new("personal", "Cá nhân", "\uE77B", ChatFolderKind.Personal),
            new("groups", "Nhóm", "\uE902", ChatFolderKind.Groups),
            new("unread", "Chưa đọc", "\uE8C3", ChatFolderKind.Unread)
        };

        foreach (var custom in CustomFolders)
        {
            tabs.Add(new ChatFolderTab(
                "custom:" + custom.Id,
                custom.Name,
                custom.IconGlyph,
                ChatFolderKind.Custom,
                Custom: custom));
        }

        foreach (var label in extras.Labels)
        {
            tabs.Add(new ChatFolderTab(
                "label:" + label.Id,
                label.Name,
                "\uE8EC",
                ChatFolderKind.ZaloLabel,
                AccentHex: label.ColorHex,
                ZaloLabelId: label.Id));
        }

        if (extras.ArchivedEnabled)
            tabs.Add(new ChatFolderTab("archived", "Khác", "\uE7B8", ChatFolderKind.Archived));

        return tabs;
    }

    public static bool MatchesTab(
        ChatFolderTab tab,
        ConversationSummary conv,
        string? selfConvId,
        ConversationExtrasState extras,
        ConversationActionsState actions,
        NotificationSettingsState noti)
    {
        if (actions.IsHidden(conv.Id)) return false;

        var flags = actions.GetFlags(conv.Id);
        var isArchived = flags.HasFlag(ConversationActionFlags.Archived);
        var isStranger = extras.StrangerFolderIds.Contains(conv.Id);

        if (tab.Kind == ChatFolderKind.Strangers)
            return isStranger;

        if (tab.Kind == ChatFolderKind.Archived)
            return isArchived;

        if (isStranger) return false;
        if (extras.ArchivedEnabled && isArchived && tab.Kind is ChatFolderKind.All or ChatFolderKind.Personal or ChatFolderKind.Groups)
            return false;

        var isSelf = !string.IsNullOrEmpty(selfConvId) && conv.Id == selfConvId;
        var isUnread = conv.Unread > 0 || flags.HasFlag(ConversationActionFlags.UnreadMark);

        return tab.Kind switch
        {
            ChatFolderKind.All => true,
            ChatFolderKind.Personal => !conv.IsGroup && !isSelf,
            ChatFolderKind.Groups => conv.IsGroup,
            ChatFolderKind.Unread => isUnread,
            ChatFolderKind.ZaloLabel => !string.IsNullOrEmpty(tab.ZaloLabelId) &&
                                        extras.LabelByConversation.GetValueOrDefault(conv.Id) == tab.ZaloLabelId,
            ChatFolderKind.Custom => tab.Custom?.Matches(conv, selfConvId, extras, actions, noti) == true,
            _ => true
        };
    }

    public static (int UnreadChats, int UnreadUnmutedChats) CountUnreadForTab(
        ChatFolderTab tab,
        IEnumerable<ConversationSummary> conversations,
        string? selfConvId,
        ConversationExtrasState extras,
        ConversationActionsState actions,
        NotificationSettingsState noti)
    {
        var total = 0;
        var unmuted = 0;
        foreach (var c in conversations)
        {
            if (!MatchesTab(tab, c, selfConvId, extras, actions, noti)) continue;
            var unread = c.Unread > 0 || actions.GetFlags(c.Id).HasFlag(ConversationActionFlags.UnreadMark);
            if (!unread) continue;
            total++;
            if (!noti.IsMuted(c.Id)) unmuted++;
        }
        return (total, unmuted);
    }
}
