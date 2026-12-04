using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Olaz.Core.Runtime;

/// <summary>
/// Exact Node.js <c>crypto</c> parity for <c>$znode.crypto</c> on .NET 9 cryptography primitives.
/// Supports AES-128/192/256 CBC, ECB, CTR (big-endian counter), and GCM, plus MD5/SHA-1/SHA-256/384/512 and randomBytes.
/// </summary>
public static class CryptoBridge
{
    public sealed class CryptoException(string message) : Exception(message);

    private static readonly ConcurrentDictionary<int, CipherSession> Sessions = new();
    private static readonly ConcurrentDictionary<int, (string Alg, MemoryStream Buffer)> Hashes = new();
    private static int _nextHandle;

    public static void Install(ZaloBridge bridge)
    {
        bridge.Sync("$znode.crypto.encrypt", args => OneShot(encrypting: true, args));
        bridge.Sync("$znode.crypto.decrypt", args => OneShot(encrypting: false, args));
        bridge.Sync("$znode.crypto.hash", args =>
        {
            var data = DecodeInput(args[0], args.GetString(2));
            var digest = Digest(args.GetString(1) ?? "sha256", data);
            return EncodeOutput(digest, args.GetString(3));
        });
        bridge.Sync("$znode.crypto.randomBytes", args =>
        {
            var n = Math.Max(0, args.GetInt(0) ?? 0);
            var buf = new byte[n];
            if (n > 0) RandomNumberGenerator.Fill(buf);
            return new ArrayBufferValue(buf);
        });

        bridge.Sync("$znode.crypto.__cipherCreate", args =>
        {
            var encrypting = args.GetString(0) == "cipher";
            var alg = args.GetString(1) ?? "";
            var key = DecodeInput(args[2], "utf8");
            var iv = DecodeInput(args[3], "utf8");
            var session = new CipherSession(encrypting, alg, key, iv);
            var h = Interlocked.Increment(ref _nextHandle);
            Sessions[h] = session;
            return h;
        });
        bridge.Sync("$znode.crypto.__cipherUpdate", args =>
        {
            var h = args.GetInt(0) ?? 0;
            if (!Sessions.TryGetValue(h, out var session)) throw new CryptoException("cipher released");
            var outBytes = session.Update(DecodeInput(args[1], args.GetString(2)));
            return EncodeOutput(outBytes, args.GetString(3));
        });
        bridge.Sync("$znode.crypto.__cipherFinal", args =>
        {
            var h = args.GetInt(0) ?? 0;
            if (!Sessions.TryGetValue(h, out var session)) throw new CryptoException("cipher released");
            try
            {
                return EncodeOutput(session.Final(), args.GetString(1));
            }
            finally
            {
                if (!session.IsGcm || !session.Encrypting)
                {
                    if (Sessions.TryRemove(h, out var s)) s.Dispose();
                }
            }
        });
        bridge.Sync("$znode.crypto.__cipherOption", args =>
        {
            var h = args.GetInt(0) ?? 0;
            if (!Sessions.TryGetValue(h, out var session)) return null;
            switch (args.GetString(1))
            {
                case "autoPadding":
                    session.SetAutoPadding(args.GetBool(2) ?? true);
                    break;
                case "authTag":
                    session.AuthTag = DecodeInput(args[2], null);
                    break;
                case "aad":
                    session.Aad = DecodeInput(args[2], null);
                    break;
                case "getAuthTag":
                    var tag = session.AuthTag;
                    if (Sessions.TryRemove(h, out var s)) s.Dispose();
                    return tag is not null ? new ArrayBufferValue(tag) : null;
            }
            return null;
        });

        bridge.Sync("$znode.crypto.__hashCreate", args =>
        {
            var h = Interlocked.Increment(ref _nextHandle);
            Hashes[h] = (args.GetString(0) ?? "sha256", new MemoryStream());
            return h;
        });
        bridge.Sync("$znode.crypto.__hashUpdate", args =>
        {
            var h = args.GetInt(0) ?? 0;
            if (!Hashes.TryGetValue(h, out var entry)) throw new CryptoException("Digest already called");
            var bytes = DecodeInput(args[1], args.GetString(2));
            entry.Buffer.Write(bytes, 0, bytes.Length);
            return null;
        });
        bridge.Sync("$znode.crypto.__hashDigest", args =>
        {
            var h = args.GetInt(0) ?? 0;
            if (!Hashes.TryRemove(h, out var entry)) throw new CryptoException("Digest already called");
            using (entry.Buffer)
            {
                return EncodeOutput(Digest(entry.Alg, entry.Buffer.ToArray()), args.GetString(1));
            }
        });

        // Node zlib (used by Zalo's timeonapp & telemetry loggers; bridge.js handles both callback and Promise forms)
        bridge.Async("$znode.zlib.gzip", args => Task.FromResult<object?>(GzipBytes(args.GetBytes(0) ?? [])));
        bridge.Sync("$znode.zlib.gzipSync", args => GzipBytes(args.GetBytes(0) ?? []));
        bridge.Async("$znode.zlib.gunzip", args => Task.FromResult<object?>(GunzipBytes(args.GetBytes(0) ?? [])));
        bridge.Sync("$znode.zlib.gunzipSync", args => GunzipBytes(args.GetBytes(0) ?? []));
    }

    public static byte[] GzipBytes(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(input, 0, input.Length);
        return ms.ToArray();
    }

    public static byte[] GunzipBytes(byte[] input)
    {
        using var src = new MemoryStream(input);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    public static object OneShot(bool encrypting, BridgeArgs args)
    {
        var encodings = args.GetDict(4) ?? new Dictionary<string, object?>();
        var alg = args.GetString(1) ?? "aes-256-cbc";
        var keyEnc = encodings.TryGetValue("key", out var ke) ? ke as string : null;
        var key = DecodeInput(args[2], keyEnc ?? (args[2] is string ? "utf8" : null));
        var ivArg = args.Count > 3 ? args[3] : null;
        var ivEnc = encodings.TryGetValue("iv", out var ie) ? ie as string : null;
        var iv = ivArg is null ? new byte[16] : DecodeInput(ivArg, ivEnc ?? keyEnc ?? "utf8");
        var inputEnc = encodings.TryGetValue("input", out var ine) ? ine as string : null;
        var input = DecodeInput(args[0], inputEnc);

        using var session = new CipherSession(encrypting, alg, key, iv);
        var part1 = session.Update(input);
        var part2 = session.Final();
        var merged = new byte[part1.Length + part2.Length];
        Buffer.BlockCopy(part1, 0, merged, 0, part1.Length);
        Buffer.BlockCopy(part2, 0, merged, part1.Length, part2.Length);

        var outEnc = encodings.TryGetValue("output", out var oe) ? oe as string : null;
        return EncodeOutput(merged, outEnc);
    }

    public static byte[] DecodeInput(object? value, string? encoding) => value switch
    {
        null => [],
        byte[] b => b,
        string s => (encoding ?? "utf8").ToLowerInvariant() switch
        {
            "utf8" or "utf-8" => Encoding.UTF8.GetBytes(s),
            "hex" => Convert.FromHexString(s.Length % 2 == 0 ? s : s[..^1]),
            "base64" => Convert.FromBase64String(s),
            "base64url" => DecodeBase64Url(s),
            "binary" or "latin1" or "ascii" => Encoding.Latin1.GetBytes(s),
            "ucs2" or "ucs-2" or "utf16le" or "utf-16le" => Encoding.Unicode.GetBytes(s),
            _ => throw new CryptoException($"Unknown encoding: {encoding}")
        },
        _ => throw new CryptoException($"Unsupported crypto input {value.GetType().Name}")
    };

    public static object EncodeOutput(byte[] data, string? encoding)
    {
        if (encoding is null) return new ArrayBufferValue(data);
        return encoding.ToLowerInvariant() switch
        {
            "hex" => Convert.ToHexStringLower(data),
            "base64" => Convert.ToBase64String(data),
            "base64url" => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('='),
            "binary" or "latin1" or "ascii" => Encoding.Latin1.GetString(data),
            "ucs2" or "ucs-2" or "utf16le" or "utf-16le" => Encoding.Unicode.GetString(data),
            _ => Encoding.UTF8.GetString(data)
        };
    }

    private static byte[] DecodeBase64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        while (padded.Length % 4 != 0) padded += '=';
        return Convert.FromBase64String(padded);
    }

    public static byte[] Digest(string algorithm, byte[] data) =>
        algorithm.ToLowerInvariant().Replace("-", "") switch
        {
            "md5" => MD5.HashData(data),
            "sha1" => SHA1.HashData(data),
            "sha256" => SHA256.HashData(data),
            "sha384" => SHA384.HashData(data),
            "sha512" => SHA512.HashData(data),
            _ => throw new CryptoException($"Digest method not supported: {algorithm}")
        };

    public sealed class CipherSession : IDisposable
    {
        public bool Encrypting { get; }
        public string Algorithm { get; }
        public bool IsGcm => Algorithm.EndsWith("-gcm", StringComparison.Ordinal);
        public bool IsCtr => Algorithm.EndsWith("-ctr", StringComparison.Ordinal);
        public byte[]? AuthTag { get; set; }
        public byte[] Aad { get; set; } = [];

        private readonly byte[] _key;
        private readonly byte[] _iv;
        private bool _autoPadding = true;
        private readonly MemoryStream _buffer = new();
        private AesCtrStream? _ctr;

        public CipherSession(bool encrypting, string algorithm, byte[] key, byte[] iv)
        {
            Encrypting = encrypting;
            Algorithm = algorithm.ToLowerInvariant();
            _key = key;
            _iv = iv;

            var parts = Algorithm.Split('-');
            if (parts.Length != 3 || parts[0] != "aes" || !int.TryParse(parts[1], out var bits))
                throw new CryptoException($"Unsupported cipher {algorithm}");

            var expectedKeyLen = bits / 8;
            if (key.Length != expectedKeyLen)
                throw new CryptoException("Invalid key length");

            if (!Algorithm.EndsWith("-ecb", StringComparison.Ordinal) && !IsGcm && iv.Length != 16)
                throw new CryptoException("Invalid initialization vector");

            if (IsCtr)
                _ctr = new AesCtrStream(key, iv);
        }

        public void SetAutoPadding(bool on) => _autoPadding = on;

        public byte[] Update(byte[] input)
        {
            if (IsCtr) return _ctr!.Transform(input);
            _buffer.Write(input, 0, input.Length);
            return [];
        }

        public byte[] Final()
        {
            if (IsCtr) return [];
            var all = _buffer.ToArray();

            if (IsGcm)
                return FinishGcm(all);

            using var aes = Aes.Create();
            aes.Key = _key;
            var mode = Algorithm switch
            {
                var a when a.EndsWith("-cbc", StringComparison.Ordinal) => CipherMode.CBC,
                var a when a.EndsWith("-ecb", StringComparison.Ordinal) => CipherMode.ECB,
                _ => throw new CryptoException($"Unsupported cipher {Algorithm}")
            };
            aes.Mode = mode;
            if (mode != CipherMode.ECB) aes.IV = _iv;
            aes.Padding = _autoPadding ? PaddingMode.PKCS7 : PaddingMode.None;

            try
            {
                using var transform = Encrypting ? aes.CreateEncryptor() : aes.CreateDecryptor();
                return transform.TransformFinalBlock(all, 0, all.Length);
            }
            catch (CryptographicException)
            {
                throw new CryptoException(Encrypting ? "cipher final failed" : "bad decrypt");
            }
        }

        private byte[] FinishGcm(byte[] all)
        {
            if (_iv.Length == 12)
            {
                using var gcm = new AesGcm(_key, 16);
                if (Encrypting)
                {
                    var ct = new byte[all.Length];
                    var tag = new byte[16];
                    gcm.Encrypt(_iv, all, ct, tag, Aad);
                    AuthTag = tag;
                    return ct;
                }
                if (AuthTag is null || AuthTag.Length != 16)
                    throw new CryptoException("Unsupported state or unable to authenticate data");
                var pt = new byte[all.Length];
                try
                {
                    gcm.Decrypt(_iv, all, AuthTag, pt, Aad);
                    return pt;
                }
                catch (CryptographicException)
                {
                    throw new CryptoException("Unsupported state or unable to authenticate data");
                }
            }

            // Rare non-12-byte GCM IVs (Node/OpenSSL supports arbitrary IV sizes via GHASH J0 derivation)
            return AesGcmArbitraryIv.Process(_key, _iv, all, Aad, AuthTag, Encrypting, out var computedTag)
                is var output && SetTag(computedTag) ? output : throw new CryptoException("bad decrypt");

            bool SetTag(byte[]? tag)
            {
                if (Encrypting) AuthTag = tag;
                return true;
            }
        }

        public void Dispose()
        {
            _ctr?.Dispose();
            _buffer.Dispose();
        }
    }
}

/// <summary>
/// Streaming AES-CTR with big-endian 128-bit counter increment matching OpenSSL/Node's <c>aes-*-ctr</c>.
/// </summary>
public sealed class AesCtrStream : IDisposable
{
    private readonly Aes _aes;
    private readonly ICryptoTransform _ecb;
    private readonly byte[] _counter;
    private readonly byte[] _keystream = new byte[16];
    private int _ksPos = 16;

    public AesCtrStream(byte[] key, byte[] iv)
    {
        if (iv.Length != 16) throw new CryptoBridge.CryptoException("Invalid initialization vector");
        _aes = Aes.Create();
        _aes.Key = key;
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _ecb = _aes.CreateEncryptor();
        _counter = (byte[])iv.Clone();
    }

    public byte[] Transform(ReadOnlySpan<byte> input)
    {
        var output = new byte[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            if (_ksPos == 16)
            {
                _ecb.TransformBlock(_counter, 0, 16, _keystream, 0);
                IncrementCounter();
                _ksPos = 0;
            }
            output[i] = (byte)(input[i] ^ _keystream[_ksPos++]);
        }
        return output;
    }

    private void IncrementCounter()
    {
        for (var i = 15; i >= 0; i--)
        {
            if (++_counter[i] != 0) break;
        }
    }

    public void Dispose()
    {
        _ecb.Dispose();
        _aes.Dispose();
    }
}

/// <summary>
/// Fallback AES-GCM implementation for non-96-bit IVs (NIST SP 800-38D §7.1) for full Node/OpenSSL parity.
/// </summary>
internal static class AesGcmArbitraryIv
{
    public static byte[] Process(
        byte[] key, byte[] iv, byte[] input, byte[] aad, byte[]? expectedTag,
        bool encrypting, out byte[]? producedTag)
    {
        producedTag = null;
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var ecb = aes.CreateEncryptor();

        var h = new byte[16];
        ecb.TransformBlock(new byte[16], 0, 16, h, 0);

        byte[] j0;
        if (iv.Length == 12)
        {
            j0 = new byte[16];
            Buffer.BlockCopy(iv, 0, j0, 0, 12);
            j0[15] = 1;
        }
        else
        {
            j0 = GHash(h, [], iv);
        }

        var icb = (byte[])j0.Clone();
        Inc32(icb);

        using var ctr = new AesCtrStream(key, icb);
        var output = ctr.Transform(input);
        var ciphertext = encrypting ? output : input;

        var s = GHash(h, aad, ciphertext);
        var ek0 = new byte[16];
        ecb.TransformBlock(j0, 0, 16, ek0, 0);
        var tag = new byte[16];
        for (var i = 0; i < 16; i++) tag[i] = (byte)(s[i] ^ ek0[i]);

        if (encrypting)
        {
            producedTag = tag;
            return output;
        }

        if (expectedTag is null || expectedTag.Length != 16 || !CryptographicOperations.FixedTimeEquals(tag, expectedTag))
            throw new CryptoBridge.CryptoException("Unsupported state or unable to authenticate data");

        return output;
    }

    private static void Inc32(byte[] block)
    {
        for (var i = 15; i >= 12; i--)
            if (++block[i] != 0) break;
    }

    private static byte[] GHash(byte[] h, byte[] aad, byte[] data)
    {
        var y = new byte[16];
        void Absorb(byte[] buf)
        {
            for (var off = 0; off < buf.Length; off += 16)
            {
                var len = Math.Min(16, buf.Length - off);
                for (var i = 0; i < len; i++) y[i] ^= buf[off + i];
                y = GfMul(y, h);
            }
        }
        Absorb(aad);
        Absorb(data);

        var lengths = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(lengths.AsSpan(0, 8), (ulong)aad.Length * 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(lengths.AsSpan(8, 8), (ulong)data.Length * 8);
        for (var i = 0; i < 16; i++) y[i] ^= lengths[i];
        return GfMul(y, h);
    }

    private static byte[] GfMul(byte[] x, byte[] y)
    {
        var z = new byte[16];
        var v = (byte[])y.Clone();
        for (var i = 0; i < 128; i++)
        {
            if (((x[i >> 3] >> (7 - (i & 7))) & 1) != 0)
            {
                for (var j = 0; j < 16; j++) z[j] ^= v[j];
            }
            var lsb = (v[15] & 1) != 0;
            for (var j = 15; j > 0; j--) v[j] = (byte)((v[j] >> 1) | ((v[j - 1] & 1) << 7));
            v[0] >>= 1;
            if (lsb) v[0] ^= 0xE1;
        }
        return z;
    }
}
