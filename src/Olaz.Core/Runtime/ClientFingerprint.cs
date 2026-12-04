using System.Globalization;

namespace Olaz.Core.Runtime;

/// <summary>
/// Wire identity and headers matching the official Zalo PC for Windows client
/// (main-dist/main.js: WIN_CLIENT_TYPE = 24, UA = "ZaloPC-win32-24v&lt;clientVersion&gt;").
/// </summary>
public static class ClientFingerprint
{
    public const string DefaultClientVersion = "697";
    public const string ClientType = "24"; // WIN_CLIENT_TYPE from official main-dist/main.js

    public const string SecChUa = "\"Not?A_Brand\";v=\"8\", \"Chromium\";v=\"108\"";
    public const string SecChUaMobile = "?0";
    public const string SecChUaPlatform = "\"Windows\"";

    public const string AcceptEncoding = "gzip, deflate, br";
    public const string ImageAccept = "image/webp,image/apng,image/*,*/*;q=0.8";

    private static readonly object VersionLock = new();
    private static string _clientVersion = DefaultClientVersion;

    public static string ClientVersion
    {
        get { lock (VersionLock) return _clientVersion; }
        set { lock (VersionLock) _clientVersion = string.IsNullOrWhiteSpace(value) ? DefaultClientVersion : value; }
    }

    public static string UserAgent => $"ZaloPC-win32-{ClientType}v{ClientVersion}";

    public static string BuildUserAgent(string clientType, string clientVersion)
        => $"ZaloPC-win32-{clientType}v{clientVersion}";

    public static string AcceptLanguage()
    {
        var name = CultureInfo.CurrentUICulture.Name;
        return string.IsNullOrWhiteSpace(name) ? "en-US" : name.Replace('_', '-');
    }
}
