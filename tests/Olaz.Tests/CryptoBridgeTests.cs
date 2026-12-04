using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Olaz.Core.Runtime;
using Xunit;

namespace Olaz.Tests;

public class CryptoBridgeTests
{
    [Fact]
    public void Aes256Cbc_MatchesNodeCryptoByteForByte()
    {
        var key = "0123456789abcdef0123456789abcdef";
        var iv = "abcdef0123456789";
        var plain = "Xin chào Olaz Windows 11! 🎉";

        var enc = (string)CryptoBridge.OneShot(true, new BridgeArgs([
            plain, "aes-256-cbc", key, iv,
            new Dictionary<string, object?> { ["input"] = "utf8", ["output"] = "base64" }
        ]));

        var dec = (string)CryptoBridge.OneShot(false, new BridgeArgs([
            enc, "aes-256-cbc", key, iv,
            new Dictionary<string, object?> { ["input"] = "base64", ["output"] = "utf8" }
        ]));
        Assert.Equal(plain, dec);

        // Cross-check with real Node.js crypto if node is on PATH
        var nodeOut = RunNode($"const c=require('crypto').createCipheriv('aes-256-cbc',{JsonStr(key)},{JsonStr(iv)});console.log(Buffer.concat([c.update({JsonStr(plain)},'utf8'),c.final()]).toString('base64'));");
        if (nodeOut is not null) Assert.Equal(nodeOut.Trim(), enc);
    }

    [Fact]
    public void Aes256Ctr_And_Gcm_MatchNodeCrypto()
    {
        var key = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        var iv16 = Encoding.UTF8.GetBytes("0011223344556677");
        var plain = Encoding.UTF8.GetBytes("Zalo realtime CTR payload 0123456789ABCDEF!");

        using var ctr = new AesCtrStream(key, iv16);
        var ct = ctr.Transform(plain);
        using var ctrDec = new AesCtrStream(key, iv16);
        Assert.Equal(plain, ctrDec.Transform(ct));

        var nodeCtr = RunNode($"const c=require('crypto').createCipheriv('aes-256-ctr',Buffer.from('0123456789abcdef0123456789abcdef'),Buffer.from('0011223344556677'));console.log(Buffer.concat([c.update({JsonStr(Encoding.UTF8.GetString(plain))}),c.final()]).toString('hex'));");
        if (nodeCtr is not null) Assert.Equal(nodeCtr.Trim(), Convert.ToHexStringLower(ct));

        // GCM roundtrip + auth tag verification
        var iv12 = RandomNumberGenerator.GetBytes(12);
        using var gcmEnc = new CryptoBridge.CipherSession(true, "aes-256-gcm", key, iv12) { Aad = Encoding.UTF8.GetBytes("aad") };
        var gcmCt = gcmEnc.Update(plain).Concat(gcmEnc.Final()).ToArray();
        var tag = gcmEnc.AuthTag!;
        Assert.Equal(16, tag.Length);

        using var gcmDec = new CryptoBridge.CipherSession(false, "aes-256-gcm", key, iv12) { Aad = Encoding.UTF8.GetBytes("aad"), AuthTag = tag };
        var gcmPt = gcmDec.Update(gcmCt).Concat(gcmDec.Final()).ToArray();
        Assert.Equal(plain, gcmPt);

        // Tampered tag must fail
        var badTag = (byte[])tag.Clone();
        badTag[0] ^= 0xFF;
        using var gcmBad = new CryptoBridge.CipherSession(false, "aes-256-gcm", key, iv12) { Aad = Encoding.UTF8.GetBytes("aad"), AuthTag = badTag };
        Assert.Throws<CryptoBridge.CryptoException>(() => { gcmBad.Update(gcmCt); gcmBad.Final(); });
    }

    [Fact]
    public void Hashes_MatchExpectedDigests()
    {
        var md5 = Convert.ToHexStringLower(CryptoBridge.Digest("md5", Encoding.UTF8.GetBytes("ZaloPC-win32-24v697")));
        var sha256 = Convert.ToHexStringLower(CryptoBridge.Digest("sha256", Encoding.UTF8.GetBytes("olaz")));
        Assert.Equal(32, md5.Length);
        Assert.Equal(64, sha256.Length);
        var nodeSha = RunNode("console.log(require('crypto').createHash('sha256').update('olaz').digest('hex'))");
        if (nodeSha is not null) Assert.Equal(nodeSha.Trim(), sha256);
    }

    [Fact]
    public void SafeStorage_And_DpapiKeychainCipher_RoundTrip_And_RejectTamper()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "olaz-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var platform = new ZaloPlatform("26.11.12", "697", Path.Combine(tmpDir, "ZaloData"));
            var safe = new SafeStorageVault(platform);
            safe.Execute("set", ["token", "secret-value-123"]);
            Assert.Equal("secret-value-123", safe.Execute("get", ["token"]));

            var kc = new KeychainCipher(platform);
            var inputs = new[] { Encoding.UTF8.GetBytes("key-1"), Encoding.UTF8.GetBytes("key-2-longer-payload") };
            var sealedItems = kc.Encrypt("TrustDeviceId", inputs);
            Assert.Equal(2, sealedItems.Count);
            Assert.Equal(0x49, sealedItems[0][0]);

            var opened = kc.Decrypt("TrustDeviceId", sealedItems);
            Assert.Equal(inputs[0], opened[0]);
            Assert.Equal(inputs[1], opened[1]);

            // Flip 1 byte in MAC -> must throw
            var tampered = (byte[])sealedItems[0].Clone();
            tampered[^1] ^= 0x01;
            Assert.Throws<BridgeException>(() => kc.Decrypt("TrustDeviceId", [tampered]));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void DownloadSecureStream_BlockCtr_DecryptsFullBlocksAndPassesOverflow()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var iv = RandomNumberGenerator.GetBytes(16);
        var block0 = Encoding.UTF8.GetBytes(new string('A', 32));
        var block1 = Encoding.UTF8.GetBytes(new string('B', 32));
        var overflow = Encoding.UTF8.GetBytes("TAIL!");

        byte[] enc0, enc1;
        using (var c0 = new AesCtrStream(key, iv)) enc0 = c0.Transform(block0);
        using (var c1 = new AesCtrStream(key, iv)) enc1 = c1.Transform(block1);
        var wire = enc0.Concat(enc1).Concat(overflow).ToArray();

        var stream = new DownloadManager.SecureStream("aes-256-ctr", key, iv, null, isBlock: true, blockSize: 32);
        var decrypted = stream.Decrypt(wire);
        Assert.Equal(block0.Concat(block1).Concat(overflow).ToArray(), decrypted);
    }

    private static string JsonStr(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    private static string? RunNode(string script)
    {
        try
        {
            var psi = new ProcessStartInfo("node", $"-e \"{script.Replace("\"", "\\\"")}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return p.ExitCode == 0 ? output : null;
        }
        catch { return null; }
    }
}
