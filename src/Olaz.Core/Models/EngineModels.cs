namespace Olaz.Core.Models;

public enum EnginePhase
{
    Starting,
    Preparing,
    Login,
    SigningIn,
    Ready
}

public enum LoginStep
{
    Generating,
    WaitingScan,
    WaitingConfirm,
    Expired,
    Failed
}

public sealed record LoginState(
    LoginStep Step = LoginStep.Generating,
    byte[]? QrImageBytes = null,
    bool IsQrSvg = false,
    bool IsSecondQr = false,
    string? ConfirmDisplayName = null,
    string? ConfirmAvatarUrl = null,
    string? ErrorMessage = null);

public sealed record UserProfile(
    string UserId,
    string DisplayName,
    string? AvatarUrl,
    string? PhoneNumber);

public sealed record ConversationPreview(
    string Text,
    DateTimeOffset? Date,
    bool FromMe);

public sealed record ConversationSummary(
    string Id,
    bool IsGroup,
    string Name,
    string? AvatarUrl,
    bool Pinned,
    int Members,
    int Unread,
    ConversationPreview? Preview)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? (IsGroup ? "Nhóm" : "Người dùng Zalo")
        : Name;

    public string TimeLabel
    {
        get
        {
            if (Preview?.Date is null) return "";
            var local = Preview.Date.Value.ToLocalTime();
            var now = DateTimeOffset.Now;
            if (local.Date == now.Date) return local.ToString("HH:mm");
            if ((now.Date - local.Date).TotalDays < 7)
                return local.DayOfWeek switch
                {
                    DayOfWeek.Monday => "T2",
                    DayOfWeek.Tuesday => "T3",
                    DayOfWeek.Wednesday => "T4",
                    DayOfWeek.Thursday => "T5",
                    DayOfWeek.Friday => "T6",
                    DayOfWeek.Saturday => "T7",
                    _ => "CN"
                };
            return local.ToString("dd/MM");
        }
    }

    public string PreviewLine => Preview is null
        ? ""
        : (Preview.FromMe ? "Bạn: " + Preview.Text : Preview.Text);

    public string UnreadBadge => Unread <= 0 ? "" : (Unread > 5 ? "5+" : Unread.ToString());

    public static ConversationSummary? FromDict(Dictionary<string, object?> row)
    {
        if (row.GetValueOrDefault("id") is not string id || string.IsNullOrEmpty(id)) return null;
        ConversationPreview? preview = null;
        if (row.GetValueOrDefault("preview") is Dictionary<string, object?> p)
        {
            var ts = ModelJson.ToDouble(p.GetValueOrDefault("ts"));
            DateTimeOffset? date = ts > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(ts > 1e12 ? (long)ts : (long)(ts * 1000))
                : null;
            preview = new ConversationPreview(
                p.GetValueOrDefault("text") as string ?? "",
                date,
                ModelJson.ToBool(p.GetValueOrDefault("fromMe")));
        }
        return new ConversationSummary(
            id,
            ModelJson.ToBool(row.GetValueOrDefault("isGroup")),
            row.GetValueOrDefault("name") as string ?? "",
            ModelJson.NonEmptyString(row.GetValueOrDefault("avatar")),
            ModelJson.ToBool(row.GetValueOrDefault("pinned")),
            ModelJson.ToInt(row.GetValueOrDefault("members")),
            ModelJson.ToInt(row.GetValueOrDefault("unread")),
            preview);
    }
}

public enum TransferPhase
{
    Offer,
    WaitingForPhone,
    Transferring,
    Finished,
    Failed
}

public sealed record MessageTransferState(
    TransferPhase Phase,
    double? Progress,
    int SyncedConversations,
    int? TotalConversations,
    string? Message,
    string? Stage,
    int? StageIndex,
    int? StageCount,
    int? ReceivedMessages,
    bool CanRetry,
    string? ErrorText)
{
    public string AdapterPhaseName => Phase switch
    {
        TransferPhase.Offer => "offer",
        TransferPhase.WaitingForPhone => "waitingForPhone",
        TransferPhase.Transferring => "transferring",
        TransferPhase.Finished => "finished",
        TransferPhase.Failed => "failed",
        _ => "offer"
    };

    public static MessageTransferState? FromDict(Dictionary<string, object?>? json)
    {
        if (json is null || json.GetValueOrDefault("phase") is not string phaseStr) return null;
        var errorName = json.GetValueOrDefault("errorName") as string;
        var errorCode = ModelJson.ToNullableInt(json.GetValueOrDefault("errorCode"));
        var phase = phaseStr switch
        {
            "offer" => TransferPhase.Offer,
            "waitingForPhone" => TransferPhase.WaitingForPhone,
            "transferring" => TransferPhase.Transferring,
            "finished" => TransferPhase.Finished,
            "failed" => TransferPhase.Failed,
            _ => (TransferPhase?)null
        };
        if (phase is null) return null;

        var progress = ModelJson.ToNullableDouble(json.GetValueOrDefault("progress"));
        if (progress.HasValue) progress = Math.Clamp(progress.Value, 0, 1);

        return new MessageTransferState(
            phase.Value,
            progress,
            ModelJson.ToInt(json.GetValueOrDefault("syncedConversations")),
            ModelJson.ToNullableInt(json.GetValueOrDefault("totalConversations")),
            ModelJson.NonEmptyString(json.GetValueOrDefault("message")) ?? ModelJson.NonEmptyString(json.GetValueOrDefault("officialTitle")),
            ModelJson.NonEmptyString(json.GetValueOrDefault("stage")),
            ModelJson.ToNullableInt(json.GetValueOrDefault("stageIndex")),
            ModelJson.ToNullableInt(json.GetValueOrDefault("stageCount")),
            ModelJson.ToNullableInt(json.GetValueOrDefault("receivedMessages")),
            ModelJson.ToBool(json.GetValueOrDefault("canRetry")),
            phase == TransferPhase.Failed ? FormatTransferError(errorCode, errorName) : null);
    }

    public static string FormatTransferError(int? code, string? name) => (name ?? "") switch
    {
        "NO_NETWORK" or "ERR_CONNECTION_TIMED_OUT" or "REQUEST_SOCKET_CLOSED" => "Không có kết nối mạng. Hãy kiểm tra mạng rồi thử lại.",
        "MOBILE_LOW_STORAGE" => "Bộ nhớ điện thoại không đủ để đồng bộ.",
        "PC_LOW_STORAGE" => "Bộ nhớ trên máy tính không đủ để đồng bộ.",
        "MOBILE_BUSY" or "MOBILE_BUSY_SYNCING" or "MOBILE_BUSY_MANUAL_BACKUP" => "Điện thoại đang bận. Hãy thử lại sau ít phút.",
        "MOBILE_LOGGED_OUT" => "Zalo trên điện thoại đã đăng xuất.",
        "USER_REJECT_BACKUP" or "MOBILE_USER_CANCELS_SYNC" => "Yêu cầu đồng bộ đã bị từ chối trên điện thoại.",
        "USER_DONT_CONFIRM" or "SYNC_REQUEST_TIMEOUT_NO_NEED_CONFIRM" or "MOBILE_DONT_AUTO_CONFIRM" or "REQUEST_TIMEOUT" => "Điện thoại chưa xác nhận yêu cầu đồng bộ.",
        "MOBILE_IDLE_TIMEOUT" or "WAKE_UP_TIMEOUT" => "Zalo trên điện thoại đã ngừng phản hồi. Hãy mở Zalo trên điện thoại rồi thử lại.",
        "BATCH_TIMEOUT" or "DOWNLOAD_TIMEOUT" => "Quá trình đồng bộ bị gián đoạn do quá thời gian chờ.",
        "CLIENT_NOT_SUPPORT" => "Phiên bản Zalo trên điện thoại chưa hỗ trợ đồng bộ này.",
        _ => code.HasValue ? $"Đồng bộ không thành công (mã lỗi {code})." : "Đồng bộ không thành công."
    };
}

public static class ModelJson
{
    public static string? NonEmptyString(object? v) => v is string s && !string.IsNullOrEmpty(s) ? s : null;
    public static bool ToBool(object? v) => v switch { bool b => b, long l => l != 0, int i => i != 0, double d => d != 0, _ => false };
    public static int ToInt(object? v) => v switch { int i => i, long l => (int)l, double d => (int)d, _ => 0 };
    public static long ToLong(object? v) => v switch { long l => l, int i => i, double d => (long)d, _ => 0 };
    public static double ToDouble(object? v) => v switch { double d => d, long l => l, int i => i, _ => 0 };
    public static int? ToNullableInt(object? v) => v switch { int i => i, long l => (int)l, double d => (int)d, _ => null };
    public static double? ToNullableDouble(object? v) => v switch { double d => d, long l => l, int i => i, _ => null };

    public static (byte[]? Bytes, bool IsSvg) DecodeDataUrl(string url)
    {
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return (null, false);
        var comma = url.IndexOf(',');
        if (comma < 0) return (null, false);
        var header = url[..comma];
        var payload = url[(comma + 1)..];
        var isSvg = header.Contains("svg", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                return (Convert.FromBase64String(payload), isSvg);
            return (System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload)), isSvg);
        }
        catch
        {
            return (null, isSvg);
        }
    }
}
