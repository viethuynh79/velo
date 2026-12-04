using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Olaz.Core.Runtime;

/// <summary>
/// Persistent, RFC 6265-compliant cookie jar sealed on disk with Windows DPAPI.
/// Mirrors Electron's <c>session.cookies</c> domain-matching rules (including leading-dot
/// domain cookies like <c>.zaloapp.com</c>, <c>.zalo.me</c>, <c>.chat.zalo.me</c>).
/// </summary>
public sealed class PersistentCookieJar
{
    public sealed class StoredCookie
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Domain { get; set; } = "";
        public string Path { get; set; } = "/";
        public bool HostOnly { get; set; }
        public bool Secure { get; set; }
        public bool HttpOnly { get; set; }
        public DateTimeOffset? ExpiresUtc { get; set; }
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OlazWinCookieJarV1");
    private static readonly string[] ZaloSuffixes = ["zalo.me", "zaloapp.com", "zadn.vn", "zdn.vn", "zing.vn"];

    private readonly object _lock = new();
    private readonly string _storagePath;
    private readonly List<StoredCookie> _cookies = [];

    public PersistentCookieJar(string storagePath)
    {
        _storagePath = storagePath;
        Load();
    }

    public bool HasSessionCookie(Uri authDomain)
    {
        var list = GetCookiesFor(authDomain);
        return list.Any(c => c.Name == "zpw_sek" && !string.IsNullOrEmpty(c.Value));
    }

    public void SetDomainCookie(string name, string value, string domain, double days, bool httpOnly)
    {
        var normDomain = domain.TrimStart('.').ToLowerInvariant();
        var cookie = new StoredCookie
        {
            Name = name,
            Value = value,
            Domain = normDomain,
            Path = "/",
            HostOnly = false,
            Secure = true,
            HttpOnly = httpOnly,
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(days)
        };
        lock (_lock)
        {
            UpsertLocked(cookie);
            SaveLocked();
        }
    }

    public void ReplaceByName(string name, IEnumerable<string> domains, string value, double days, bool httpOnly)
    {
        lock (_lock)
        {
            _cookies.RemoveAll(c => c.Name == name);
            foreach (var domain in domains)
            {
                UpsertLocked(new StoredCookie
                {
                    Name = name,
                    Value = value,
                    Domain = domain.TrimStart('.').ToLowerInvariant(),
                    Path = "/",
                    HostOnly = false,
                    Secure = true,
                    HttpOnly = httpOnly,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddDays(days)
                });
            }
            SaveLocked();
        }
    }

    public void StoreFromSetCookieHeaders(Uri requestUri, IEnumerable<string> setCookieValues)
    {
        var changed = false;
        lock (_lock)
        {
            foreach (var header in setCookieValues)
            {
                var parsed = ParseSetCookie(header, requestUri);
                if (parsed is null) continue;
                if (parsed.ExpiresUtc.HasValue && parsed.ExpiresUtc.Value <= DateTimeOffset.UtcNow)
                {
                    _cookies.RemoveAll(c => SameKey(c, parsed));
                }
                else
                {
                    UpsertLocked(parsed);
                }
                changed = true;
            }
            if (changed) SaveLocked();
        }
    }

    public List<StoredCookie> GetCookiesFor(Uri uri)
    {
        var now = DateTimeOffset.UtcNow;
        var host = uri.Host.ToLowerInvariant();
        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        var isHttps = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                      uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase);

        lock (_lock)
        {
            _cookies.RemoveAll(c => c.ExpiresUtc.HasValue && c.ExpiresUtc.Value <= now);
            return _cookies
                .Where(c => (!c.Secure || isHttps) && DomainMatches(c, host) && PathMatches(c.Path, path))
                .OrderByDescending(c => c.Path.Length)
                .ToList();
        }
    }

    public string BuildCookieHeader(Uri uri)
    {
        var matched = GetCookiesFor(uri);
        if (matched.Count == 0) return "";
        return string.Join("; ", matched.Select(c => $"{c.Name}={c.Value}"));
    }

    public void ClearZaloCookies()
    {
        lock (_lock)
        {
            _cookies.RemoveAll(c => IsZaloDomain(c.Domain));
            SaveLocked();
        }
    }

    public static bool IsZaloDomain(string domain)
    {
        var d = domain.TrimStart('.').ToLowerInvariant();
        return ZaloSuffixes.Any(s => d == s || d.EndsWith("." + s, StringComparison.Ordinal));
    }

    private void UpsertLocked(StoredCookie cookie)
    {
        _cookies.RemoveAll(c => SameKey(c, cookie));
        _cookies.Add(cookie);
    }

    private static bool SameKey(StoredCookie a, StoredCookie b) =>
        a.Name == b.Name &&
        a.Domain.Equals(b.Domain, StringComparison.OrdinalIgnoreCase) &&
        a.Path == b.Path;

    private static bool DomainMatches(StoredCookie c, string requestHost)
    {
        if (c.HostOnly) return requestHost.Equals(c.Domain, StringComparison.OrdinalIgnoreCase);
        return requestHost.Equals(c.Domain, StringComparison.OrdinalIgnoreCase) ||
               requestHost.EndsWith("." + c.Domain, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathMatches(string cookiePath, string requestPath)
    {
        if (requestPath == cookiePath) return true;
        if (requestPath.StartsWith(cookiePath, StringComparison.Ordinal))
            return cookiePath.EndsWith('/') || requestPath[cookiePath.Length] == '/';
        return false;
    }

    public static StoredCookie? ParseSetCookie(string header, Uri uri)
    {
        var parts = header.Split(';');
        if (parts.Length == 0) return null;
        var eq = parts[0].IndexOf('=');
        if (eq <= 0) return null;

        var name = parts[0][..eq].Trim();
        var value = parts[0][(eq + 1)..].Trim();
        if (string.IsNullOrEmpty(name)) return null;

        var cookie = new StoredCookie
        {
            Name = name,
            Value = value,
            Domain = uri.Host.ToLowerInvariant(),
            Path = "/",
            HostOnly = true
        };

        for (var i = 1; i < parts.Length; i++)
        {
            var attr = parts[i].Trim();
            if (string.IsNullOrEmpty(attr)) continue;
            var aEq = attr.IndexOf('=');
            var attrName = (aEq >= 0 ? attr[..aEq] : attr).Trim().ToLowerInvariant();
            var attrVal = aEq >= 0 ? attr[(aEq + 1)..].Trim() : "";

            switch (attrName)
            {
                case "domain" when !string.IsNullOrEmpty(attrVal):
                    cookie.Domain = attrVal.TrimStart('.').ToLowerInvariant();
                    cookie.HostOnly = false;
                    break;
                case "path" when !string.IsNullOrEmpty(attrVal):
                    cookie.Path = attrVal;
                    break;
                case "secure":
                    cookie.Secure = true;
                    break;
                case "httponly":
                    cookie.HttpOnly = true;
                    break;
                case "max-age" when long.TryParse(attrVal, out var secs):
                    cookie.ExpiresUtc = secs <= 0 ? DateTimeOffset.MinValue : DateTimeOffset.UtcNow.AddSeconds(secs);
                    break;
                case "expires" when DateTimeOffset.TryParse(attrVal, out var dt):
                    cookie.ExpiresUtc = dt.ToUniversalTime();
                    break;
            }
        }
        return cookie;
    }

    private void Load()
    {
        if (!File.Exists(_storagePath)) return;
        try
        {
            var raw = File.ReadAllBytes(_storagePath);
            var plain = ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.CurrentUser);
            var loaded = JsonSerializer.Deserialize<List<StoredCookie>>(plain);
            if (loaded is not null)
            {
                var now = DateTimeOffset.UtcNow;
                _cookies.AddRange(loaded.Where(c => !c.ExpiresUtc.HasValue || c.ExpiresUtc.Value > now));
            }
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"cookies: failed to load persisted jar ({ex.Message})");
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var plain = JsonSerializer.SerializeToUtf8Bytes(_cookies);
            var sealedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var tmp = _storagePath + ".tmp";
            File.WriteAllBytes(tmp, sealedBytes);
            File.Move(tmp, _storagePath, overwrite: true);
        }
        catch (Exception ex)
        {
            EngineLog.Shared.Write($"cookies: failed to persist jar ({ex.Message})");
        }
    }
}
