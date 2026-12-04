using System.Text;
using System.Text.Json;

namespace Olaz.Core.Runtime;

/// <summary>
/// Host-side state the bridge exposes to the renderer: isolated data directories,
/// device identity (imei), electron-store JSON files, and path sandboxing.
/// Never touches official Zalo PC's %APPDATA%\ZaloData.
/// </summary>
public sealed class ZaloPlatform
{
    public string AppVersion { get; }
    public string ClientType { get; }
    public string ClientVersion { get; }
    public string UserDataDir { get; }
    public string ZaloPcDir { get; }
    public string RuntimeRootDir { get; }
    public string KeysDir { get; }

    private readonly object _storeLock = new();
    private string? _imei;

    private static string? _resolvedAppRoot;

    public static string DefaultAppRoot
    {
        get
        {
            if (_resolvedAppRoot is not null) return _resolvedAppRoot;
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var veloRoot = Path.Combine(localAppData, "Velo");
            var legacyRoot = Path.Combine(localAppData, "Olaz");
            if (!Directory.Exists(veloRoot) && Directory.Exists(legacyRoot))
            {
                try { Directory.Move(legacyRoot, veloRoot); } catch { }
            }
            _resolvedAppRoot = Directory.Exists(veloRoot) || !Directory.Exists(legacyRoot) ? veloRoot : legacyRoot;
            return _resolvedAppRoot;
        }
    }

    public static string DefaultUserDataDir => Path.Combine(DefaultAppRoot, "ZaloData");

    private static string OfficialLocalZaloPcDir =>
        Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZaloPC")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public ZaloPlatform(
        string appVersion,
        string clientVersion = ClientFingerprint.DefaultClientVersion,
        string? userDataDir = null)
    {
        AppVersion = appVersion;
        ClientType = ClientFingerprint.ClientType;
        ClientVersion = clientVersion;
        UserDataDir = Path.GetFullPath(userDataDir ?? DefaultUserDataDir);
        var root = Path.GetDirectoryName(UserDataDir) ?? DefaultAppRoot;
        ZaloPcDir = Path.Combine(root, "ZaloPC");
        RuntimeRootDir = Path.Combine(root, "ZaloRuntime");
        KeysDir = Path.Combine(root, "keys");

        Directory.CreateDirectory(UserDataDir);
        Directory.CreateDirectory(ZaloPcDir);
        Directory.CreateDirectory(GetPath("temp"));
        Directory.CreateDirectory(KeysDir);
    }

    public string Imei
    {
        get
        {
            if (_imei is not null) return _imei;
            var store = ReadStore("olaz-device");
            if (store.TryGetValue("imei", out var existing) && existing is string s && !string.IsNullOrWhiteSpace(s))
            {
                _imei = s;
                return _imei;
            }
            _imei = Guid.NewGuid().ToString("D").ToLowerInvariant();
            store["imei"] = _imei;
            WriteStore("olaz-device", store);
            return _imei;
        }
    }

    /// <summary>Electron app.getPath(name) on Windows 11.</summary>
    public string GetPath(string name)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return name switch
        {
            "userData" or "appData" => UserDataDir,
            "db" => Path.Combine(UserDataDir, "sqlite"),
            "temp" => Path.Combine(Path.GetTempPath(), "Olaz"),
            "home" => userProfile,
            "downloads" => Path.Combine(userProfile, "Downloads"),
            "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "logs" => Path.Combine(UserDataDir, "logs"),
            "exe" => Environment.ProcessPath ?? Path.Combine(UserDataDir, "Olaz.exe"),
            _ => UserDataDir
        };
    }

    public string StoreFilePath(string name)
    {
        var safe = name.Replace('/', '_').Replace('\\', '_').Replace("..", "_");
        return Path.Combine(UserDataDir, $"{safe}.json");
    }

    public Dictionary<string, object?> ReadStore(string name)
    {
        lock (_storeLock)
        {
            var path = StoreFilePath(name);
            if (!File.Exists(path)) return new Dictionary<string, object?>();
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    return (Dictionary<string, object?>)JsonConvertHelper.FromElement(doc.RootElement)!;
            }
            catch { }
            return new Dictionary<string, object?>();
        }
    }

    public void WriteStore(string name, Dictionary<string, object?> data)
    {
        lock (_storeLock)
        {
            Directory.CreateDirectory(UserDataDir);
            var target = StoreFilePath(name);
            var tmp = target + ".tmp";
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, target, overwrite: true);
        }
    }

    /// <summary>
    /// Redirects hardcoded Windows Zalo PC paths under <c>%LOCALAPPDATA%\ZaloPC</c> into Olaz's
    /// isolated <see cref="ZaloPcDir"/> so the renderer can create cache/action folders without
    /// ever reading or modifying an official Zalo PC installation.
    /// </summary>
    public string? TranslatePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        try
        {
            var hasTrailingSep = path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar);
            var resolved = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var official = OfficialLocalZaloPcDir;
            if (resolved.Equals(official, StringComparison.OrdinalIgnoreCase))
                return hasTrailingSep ? ZaloPcDir + Path.DirectorySeparatorChar : ZaloPcDir;

            if (resolved.StartsWith(official + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                var rel = resolved[(official.Length + 1)..];
                var mapped = Path.Combine(ZaloPcDir, rel);
                return hasTrailingSep ? mapped + Path.DirectorySeparatorChar : mapped;
            }
        }
        catch { }
        return path;
    }

    /// <summary>
    /// Confines renderer writes to Olaz's userData, isolated ZaloPC cache, temp, and Downloads folders, rejecting path traversal.
    /// </summary>
    public bool IsWritable(string? path)
    {
        var translated = TranslatePath(path);
        if (string.IsNullOrWhiteSpace(translated)) return false;
        try
        {
            var resolved = Path.GetFullPath(translated).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var allowed = new[]
            {
                Path.GetFullPath(UserDataDir),
                Path.GetFullPath(ZaloPcDir),
                Path.GetFullPath(GetPath("temp")),
                Path.GetFullPath(GetPath("downloads"))
            };
            foreach (var root in allowed)
            {
                var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (resolved.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                    resolved.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }
}

/// <summary>
/// Converts System.Text.Json elements cleanly to/from primitive CLR dictionaries/lists.
/// </summary>
public static class JsonConvertHelper
{
    public static object? FromElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.Array => el.EnumerateArray().Select(FromElement).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => FromElement(p.Value)),
        _ => null
    };
}
