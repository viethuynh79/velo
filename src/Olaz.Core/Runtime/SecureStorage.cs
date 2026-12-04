using System.Security.Cryptography;
using System.Text;

namespace Olaz.Core.Runtime;

/// <summary>
/// <c>zsafe-storage</c> vault backed by electron-store <c>zsafe-storage.json</c> (<c>zsskd.&lt;key&gt;</c>),
/// AES-256-CBC with official main process fixed key/IV (<c>zsskv = "2"</c>).
/// </summary>
public sealed class SafeStorageVault(ZaloPlatform platform)
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("d9c07b9de9915af401607d3f360211ac");
    private static readonly byte[] Iv = [155, 72, 37, 195, 9, 217, 80, 42, 145, 102, 171, 75, 214, 176, 134, 18];

    public object? Execute(string method, IReadOnlyList<object?> args) => method switch
    {
        "encryptString" => Encrypt(args.Count > 0 ? args[0] as string ?? "" : ""),
        "decryptString" => Decrypt(args.Count > 0 ? args[0] as string ?? "" : ""),
        "get" => Get(args.Count > 0 ? args[0] as string : null),
        "set" => Set(args.Count > 0 ? args[0] as string : null, args.Count > 1 ? args[1] as string : null),
        _ => throw new BridgeException($"zsafestorage: unknown method {method}")
    };

    private string? Get(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Contains('.')) return null;
        var store = platform.ReadStore("zsafe-storage");
        if (store.TryGetValue("zsskd", out var valuesObj) &&
            valuesObj is Dictionary<string, object?> values &&
            values.TryGetValue(key, out var sealedObj) &&
            sealedObj is string sealedStr)
        {
            try { return Decrypt(sealedStr); } catch { return null; }
        }
        return null;
    }

    private object? Set(string? key, string? value)
    {
        if (string.IsNullOrEmpty(key) || key.Contains('.')) return null;
        var store = platform.ReadStore("zsafe-storage");
        var values = store.TryGetValue("zsskd", out var existing) && existing is Dictionary<string, object?> d
            ? d
            : new Dictionary<string, object?>();
        if (value is not null) values[key] = Encrypt(value);
        else values.Remove(key);
        store["zsskd"] = values;
        store["zsskv"] = "2";
        platform.WriteStore("zsafe-storage", store);
        return null;
    }

    public static string Encrypt(string plain)
    {
        var cipher = AesCbcCrypt(Encoding.UTF8.GetBytes(plain), Key, Iv, encrypt: true);
        return Convert.ToBase64String(cipher);
    }

    public static string Decrypt(string sealedBase64)
    {
        var raw = Convert.FromBase64String(sealedBase64);
        var plain = AesCbcCrypt(raw, Key, Iv, encrypt: false);
        return Encoding.UTF8.GetString(plain);
    }

    internal static byte[] AesCbcCrypt(byte[] input, byte[] key, byte[] iv, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
        try
        {
            return transform.TransformFinalBlock(input, 0, input.Length);
        }
        catch (CryptographicException)
        {
            throw new BridgeException("bad decrypt");
        }
    }
}

/// <summary>
/// Trusted-device protocol cipher (<c>zproto-encrypt-with-keychain</c> / <c>zproto-decrypt-with-keychain</c>).
/// Windows 11 counterpart of macOS Keychain: seals per-identifier 32-byte root keys with Windows DPAPI
/// (<see cref="ProtectedData"/>, <see cref="DataProtectionScope.CurrentUser"/>) and produces the exact wire format
/// <c>[0x49][iv16][salt16][ct][hmac32]</c> with HKDF-SHA256(<c>"ZprotocolSecureKDF"</c>).
/// </summary>
public sealed class KeychainCipher(ZaloPlatform platform)
{
    private static readonly byte[] Info = Encoding.UTF8.GetBytes("ZprotocolSecureKDF");
    private const byte TypeRaw = 0x49;

    public List<byte[]> Encrypt(string identifier, IEnumerable<byte[]> items)
    {
        var root = GetOrCreateRootKey(identifier, create: true);
        var result = new List<byte[]>();
        foreach (var plain in items)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var iv = RandomNumberGenerator.GetBytes(16);
            var (encKey, macKey) = Derive(root, salt);
            var ct = SafeStorageVault.AesCbcCrypt(plain, encKey, iv, encrypt: true);

            var macInput = new byte[ct.Length + 32];
            Buffer.BlockCopy(ct, 0, macInput, 0, ct.Length);
            Buffer.BlockCopy(iv, 0, macInput, ct.Length, 16);
            Buffer.BlockCopy(salt, 0, macInput, ct.Length + 16, 16);
            var tag = HMACSHA256.HashData(macKey, macInput);

            var packet = new byte[1 + 16 + 16 + ct.Length + 32];
            packet[0] = TypeRaw;
            Buffer.BlockCopy(iv, 0, packet, 1, 16);
            Buffer.BlockCopy(salt, 0, packet, 17, 16);
            Buffer.BlockCopy(ct, 0, packet, 33, ct.Length);
            Buffer.BlockCopy(tag, 0, packet, 33 + ct.Length, 32);
            result.Add(packet);
        }
        return result;
    }

    public List<byte[]> Decrypt(string identifier, IEnumerable<byte[]> items)
    {
        var root = GetOrCreateRootKey(identifier, create: false);
        var result = new List<byte[]>();
        foreach (var sealedBytes in items)
        {
            if (sealedBytes.Length < 65)
                throw new BridgeException("Invalid encrypted data length");

            var iv = sealedBytes[1..17];
            var salt = sealedBytes[17..33];
            var ctLen = sealedBytes.Length - 65;
            var ct = sealedBytes[33..(33 + ctLen)];
            var tag = sealedBytes[^32..];

            var (encKey, macKey) = Derive(root, salt);
            var macInput = new byte[ct.Length + 32];
            Buffer.BlockCopy(ct, 0, macInput, 0, ct.Length);
            Buffer.BlockCopy(iv, 0, macInput, ct.Length, 16);
            Buffer.BlockCopy(salt, 0, macInput, ct.Length + 16, 16);
            var expectedTag = HMACSHA256.HashData(macKey, macInput);

            if (!CryptographicOperations.FixedTimeEquals(tag, expectedTag))
                throw new BridgeException("Invalid MAC");

            result.Add(SafeStorageVault.AesCbcCrypt(ct, encKey, iv, encrypt: false));
        }
        return result;
    }

    public void DeleteAllKeys()
    {
        if (!Directory.Exists(platform.KeysDir)) return;
        foreach (var file in Directory.EnumerateFiles(platform.KeysDir, "zproto_*.dpapi"))
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static (byte[] EncKey, byte[] MacKey) Derive(byte[] root, byte[] salt)
    {
        var okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, root, 64, salt, Info);
        return (okm[..32], okm[32..64]);
    }

    private byte[] GetOrCreateRootKey(string identifier, bool create)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identifier.ToLowerInvariant())));
        var keyFile = Path.Combine(platform.KeysDir, $"zproto_{hash}.dpapi");
        if (File.Exists(keyFile))
        {
            try
            {
                var protectedBytes = File.ReadAllBytes(keyFile);
                return ProtectedData.Unprotect(protectedBytes, optionalEntropy: Info, scope: DataProtectionScope.CurrentUser);
            }
            catch (Exception ex)
            {
                throw new BridgeException($"DPAPI read failed ({ex.Message})");
            }
        }
        if (!create) throw new BridgeException($"No secret for {identifier}");

        Directory.CreateDirectory(platform.KeysDir);
        var key = RandomNumberGenerator.GetBytes(32);
        var sealedKey = ProtectedData.Protect(key, optionalEntropy: Info, scope: DataProtectionScope.CurrentUser);
        var tmp = keyFile + ".tmp";
        File.WriteAllBytes(tmp, sealedKey);
        File.Move(tmp, keyFile, overwrite: true);
        return key;
    }
}
