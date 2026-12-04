namespace Olaz.Core.Models;

public enum MessageKindType
{
    Text,
    Photo,
    Sticker,
    Gif,
    Video,
    Voice,
    File,
    Link,
    ContactCard,
    Location,
    Call,
    ECard,
    OAMessage,
    Poll,
    StickerSet,
    ZInstant,
    Notice,
    Placeholder,
    System,
    Recalled,
    Unsupported
}

public enum MessageStatus
{
    Sending,
    Sent,
    Delivered,
    Seen,
    Failed
}

public sealed record MessageQuote(string SenderName, string Text);

public sealed record MessageReaction(
    string Type,
    string Key,
    string Emoji,
    string ImagePath,
    int Count,
    bool IncludesMe,
    IReadOnlyList<string> Names,
    int People)
{
    public string Display => Count > 1 ? $"{Emoji} {Count}" : Emoji;
}

public sealed record MessageMention(string Uid, int Pos, int Len, bool IsAll);

public sealed record MentionCandidate(string Id, string Name, string? AvatarUrl, bool IsAll);

public sealed record CardButton(string Ref, string Label, bool Enabled, string Help);

public sealed record MessageMenuInfo(
    string Forward,   // "ok" | "blocked" | ""
    bool Recall,
    string Delete,    // "forMe" | "plain" | ""
    bool Pin,
    string Star,      // "star" | "unstar" | "blocked" | ""
    bool Starred,
    bool Protected,
    bool Pinned)
{
    public static MessageMenuInfo Empty { get; } = new("", false, "", false, "", false, false, false);

    public static MessageMenuInfo FromDict(Dictionary<string, object?>? d)
    {
        if (d is null) return Empty;
        return new MessageMenuInfo(
            d.GetValueOrDefault("forward") as string ?? "",
            ModelJson.ToBool(d.GetValueOrDefault("recall")),
            d.GetValueOrDefault("delete") as string ?? "",
            ModelJson.ToBool(d.GetValueOrDefault("pin")),
            d.GetValueOrDefault("star") as string ?? "",
            ModelJson.ToBool(d.GetValueOrDefault("starred")),
            ModelJson.ToBool(d.GetValueOrDefault("protected")),
            ModelJson.ToBool(d.GetValueOrDefault("pinned")));
    }
}

public sealed record ChatMessage(
    string Id,
    string ConversationId,
    string SenderId,
    string SenderName,
    string? SenderAvatarUrl,
    bool IsMine,
    MessageKindType KindType,
    string Text,
    DateTimeOffset Date,
    MessageStatus Status,
    MessageQuote? Quote,
    IReadOnlyList<MessageReaction> Reactions,
    bool IsE2EE,
    IReadOnlyList<MessageMention> Mentions,
    IReadOnlyList<CardButton> CardButtons,
    MessageMenuInfo Menu,
    // Kind-specific payload fields
    string? MediaUrl = null,
    string? ThumbnailUrl = null,
    int Width = 0,
    int Height = 0,
    int DurationSec = 0,
    string? FileName = null,
    long FileSize = 0,
    string? LinkTitle = null,
    string? LinkDescription = null,
    string? LinkSource = null,
    string? ContactName = null,
    string? ContactPhone = null,
    string? PollQuestion = null,
    string? PollId = null,
    string? CallTitle = null,
    string? CallDetail = null)
{
    public bool IsStandalone => KindType is MessageKindType.System or MessageKindType.Notice or MessageKindType.ECard;
    public string TimeText => Date.ToLocalTime().ToString("HH:mm");
    public bool HasReactions => Reactions.Count > 0;
    public bool HasQuote => Quote is not null;
    public bool HasMediaPreview => KindType is MessageKindType.Photo or MessageKindType.Sticker or MessageKindType.Gif or MessageKindType.Video;

    public string FormattedFileSize
    {
        get
        {
            if (FileSize <= 0) return "";
            if (FileSize < 1024) return $"{FileSize} B";
            if (FileSize < 1024 * 1024) return $"{FileSize / 1024.0:F1} KB";
            return $"{FileSize / (1024.0 * 1024.0):F1} MB";
        }
    }

    public string StatusIcon => Status switch
    {
        MessageStatus.Sending => "Đang gửi",
        MessageStatus.Sent => "Đã gửi",
        MessageStatus.Delivered => "Đã nhận",
        MessageStatus.Seen => "Đã xem",
        MessageStatus.Failed => "Gửi lỗi",
        _ => ""
    };

    public static ChatMessage? FromDict(Dictionary<string, object?> json, string fallbackConvId)
    {
        if (json.GetValueOrDefault("id") is not string id || string.IsNullOrEmpty(id)) return null;
        var kindDict = json.GetValueOrDefault("kind") as Dictionary<string, object?> ?? [];
        var rawType = kindDict.GetValueOrDefault("type") as string ?? "text";

        var kindType = rawType switch
        {
            "text" => MessageKindType.Text,
            "photo" => MessageKindType.Photo,
            "sticker" => MessageKindType.Sticker,
            "gif" => MessageKindType.Gif,
            "video" => MessageKindType.Video,
            "voice" => MessageKindType.Voice,
            "file" => MessageKindType.File,
            "link" => MessageKindType.Link,
            "contactCard" => MessageKindType.ContactCard,
            "location" => MessageKindType.Location,
            "call" => MessageKindType.Call,
            "ecard" => MessageKindType.ECard,
            "oaMessage" => MessageKindType.OAMessage,
            "poll" => MessageKindType.Poll,
            "stickerSet" => MessageKindType.StickerSet,
            "zinstant" => MessageKindType.ZInstant,
            "notice" => MessageKindType.Notice,
            "placeholder" => MessageKindType.Placeholder,
            "system" => MessageKindType.System,
            "recalled" => MessageKindType.Recalled,
            _ => MessageKindType.Unsupported
        };

        var status = (json.GetValueOrDefault("status") as string) switch
        {
            "sending" => MessageStatus.Sending,
            "delivered" => MessageStatus.Delivered,
            "seen" => MessageStatus.Seen,
            "failed" => MessageStatus.Failed,
            _ => MessageStatus.Sent
        };

        MessageQuote? quote = null;
        if (json.GetValueOrDefault("quote") is Dictionary<string, object?> q)
            quote = new MessageQuote(q.GetValueOrDefault("senderName") as string ?? "", q.GetValueOrDefault("text") as string ?? "");

        var reactions = new List<MessageReaction>();
        if (json.GetValueOrDefault("reactions") is List<object?> rxList)
        {
            foreach (var r in rxList.OfType<Dictionary<string, object?>>())
            {
                var emoji = r.GetValueOrDefault("emoji") as string ?? "";
                var key = r.GetValueOrDefault("key") as string ?? "";
                if (string.IsNullOrEmpty(emoji) && string.IsNullOrEmpty(key)) continue;
                var type = ModelJson.NonEmptyString(r.GetValueOrDefault("type")) ?? (string.IsNullOrEmpty(key) ? emoji : key);
                var names = (r.GetValueOrDefault("names") as List<object?> ?? []).OfType<string>().ToList();
                reactions.Add(new MessageReaction(
                    type, key, string.IsNullOrEmpty(emoji) ? key : emoji,
                    r.GetValueOrDefault("image") as string ?? "",
                    ModelJson.ToInt(r.GetValueOrDefault("count")),
                    ModelJson.ToBool(r.GetValueOrDefault("includesMe")),
                    names,
                    ModelJson.ToInt(r.GetValueOrDefault("people"))));
            }
        }

        var mentions = new List<MessageMention>();
        if (json.GetValueOrDefault("mentions") is List<object?> mList)
        {
            foreach (var m in mList.OfType<Dictionary<string, object?>>())
            {
                if (m.GetValueOrDefault("uid") is string uid && !string.IsNullOrEmpty(uid))
                    mentions.Add(new MessageMention(uid, ModelJson.ToInt(m.GetValueOrDefault("pos")), ModelJson.ToInt(m.GetValueOrDefault("len")), ModelJson.ToBool(m.GetValueOrDefault("isAll"))));
            }
        }

        var buttons = new List<CardButton>();
        if (json.GetValueOrDefault("buttons") is List<object?> bList)
        {
            foreach (var b in bList.OfType<Dictionary<string, object?>>())
            {
                var bRef = b.GetValueOrDefault("ref") as string ?? "";
                var bLabel = (b.GetValueOrDefault("label") as string ?? "").Trim();
                if (!string.IsNullOrEmpty(bRef) && !string.IsNullOrEmpty(bLabel))
                    buttons.Add(new CardButton(bRef, bLabel, ModelJson.ToBool(b.GetValueOrDefault("enabled")), b.GetValueOrDefault("help") as string ?? ""));
            }
        }

        var text = json.GetValueOrDefault("text") as string ?? "";
        if (string.IsNullOrEmpty(text))
        {
            text = kindType switch
            {
                MessageKindType.Recalled => "Tin nhắn đã được thu hồi",
                MessageKindType.Notice or MessageKindType.Placeholder => kindDict.GetValueOrDefault("text") as string ?? "",
                MessageKindType.ECard => kindDict.GetValueOrDefault("title") as string ?? kindDict.GetValueOrDefault("description") as string ?? "[Thiệp]",
                MessageKindType.Poll => "[Bình chọn] " + (kindDict.GetValueOrDefault("question") as string ?? ""),
                MessageKindType.Location => "[Vị trí] " + (kindDict.GetValueOrDefault("title") as string ?? kindDict.GetValueOrDefault("address") as string ?? ""),
                MessageKindType.ContactCard => "[Danh thiếp] " + (kindDict.GetValueOrDefault("name") as string ?? ""),
                MessageKindType.Call => kindDict.GetValueOrDefault("title") as string ?? "Cuộc gọi",
                _ => ""
            };
        }

        var ms = ModelJson.ToLong(json.GetValueOrDefault("date"));
        var date = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.UtcNow;

        return new ChatMessage(
            id,
            json.GetValueOrDefault("conversationId") as string ?? fallbackConvId,
            json.GetValueOrDefault("senderId") as string ?? "",
            json.GetValueOrDefault("senderName") as string ?? "",
            ModelJson.NonEmptyString(json.GetValueOrDefault("senderAvatar")),
            ModelJson.ToBool(json.GetValueOrDefault("isMine")),
            kindType,
            text,
            date,
            status,
            quote,
            reactions,
            ModelJson.ToBool(json.GetValueOrDefault("isE2EE")),
            mentions,
            buttons,
            MessageMenuInfo.FromDict(json.GetValueOrDefault("menu") as Dictionary<string, object?>),
            MediaUrl: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("url")),
            ThumbnailUrl: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("thumbnail")) ?? ModelJson.NonEmptyString(kindDict.GetValueOrDefault("thumb")) ?? ModelJson.NonEmptyString(kindDict.GetValueOrDefault("image")),
            Width: ModelJson.ToInt(kindDict.GetValueOrDefault("width")),
            Height: ModelJson.ToInt(kindDict.GetValueOrDefault("height")),
            DurationSec: ModelJson.ToInt(kindDict.GetValueOrDefault("duration")),
            FileName: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("name")),
            FileSize: ModelJson.ToLong(kindDict.GetValueOrDefault("size")),
            LinkTitle: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("title")),
            LinkDescription: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("description")),
            LinkSource: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("source")),
            ContactName: kindType == MessageKindType.ContactCard ? ModelJson.NonEmptyString(kindDict.GetValueOrDefault("name")) : null,
            ContactPhone: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("phone")),
            PollQuestion: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("question")),
            PollId: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("pollId")),
            CallTitle: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("title")),
            CallDetail: ModelJson.NonEmptyString(kindDict.GetValueOrDefault("detail")));
    }
}

public sealed record PinnedItem(
    string Ref,
    string Kind,
    string Title,
    string Sender,
    string? ThumbnailUrl,
    string MsgId,
    string CliMsgId)
{
    public string KindLabel => Kind switch
    {
        "message" => "Tin nhắn",
        "poll" => "Bình chọn",
        "reminder" => "Nhắc hẹn",
        _ => "Ghi chú"
    };
}

public sealed record PinnedList(bool Ready, bool CanPin, IReadOnlyList<PinnedItem> Items)
{
    public static PinnedList Empty { get; } = new(false, false, []);

    public static PinnedList FromDict(Dictionary<string, object?> json)
    {
        var items = new List<PinnedItem>();
        if (json.GetValueOrDefault("items") is List<object?> list)
        {
            foreach (var r in list.OfType<Dictionary<string, object?>>())
            {
                var rf = r.GetValueOrDefault("ref") as string ?? "";
                if (string.IsNullOrEmpty(rf)) continue;
                items.Add(new PinnedItem(
                    rf,
                    r.GetValueOrDefault("kind") as string ?? "note",
                    r.GetValueOrDefault("title") as string ?? "",
                    r.GetValueOrDefault("sender") as string ?? "",
                    ModelJson.NonEmptyString(r.GetValueOrDefault("thumb")),
                    r.GetValueOrDefault("msgId") as string ?? "",
                    r.GetValueOrDefault("cliMsgId") as string ?? ""));
            }
        }
        return new PinnedList(ModelJson.ToBool(json.GetValueOrDefault("ready")), ModelJson.ToBool(json.GetValueOrDefault("canPin")), items);
    }
}

public sealed record ComposerConfirm(string Id, string ConversationId, string Title, string Message, string OkText, string CancelText);

public sealed record DeleteUndoState(string Id, string ConversationId, int Count, DateTimeOffset Deadline);
