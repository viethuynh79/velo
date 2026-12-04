using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Olaz.Core.Runtime;
using Xunit;

namespace Olaz.Tests;

public class AsarAndRuntimeTests
{
    [Fact]
    public void AsarArchive_ReadsSyntheticArchiveCleanly()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), "olaz-asar-" + Guid.NewGuid().ToString("N") + ".asar");
        try
        {
            var htmlBytes = Encoding.UTF8.GetBytes("<html><body>Olaz</body></html>");
            var jsBytes = Encoding.UTF8.GetBytes("getClientVersion:function(){return 697}");

            var headerObj = new
            {
                files = new Dictionary<string, object>
                {
                    ["pc-dist"] = new
                    {
                        files = new Dictionary<string, object>
                        {
                            ["login.html"] = new { size = htmlBytes.Length, offset = "0" }
                        }
                    },
                    ["main-dist"] = new
                    {
                        files = new Dictionary<string, object>
                        {
                            ["main.js"] = new { size = jsBytes.Length, offset = htmlBytes.Length.ToString() }
                        }
                    }
                }
            };
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(headerObj);
            var alignedJsonLen = (jsonBytes.Length + 3) & ~3;
            var picklePayloadSize = (uint)(4 + alignedJsonLen);
            var headerPickleSize = picklePayloadSize + 4;

            using (var fs = File.Create(tmpFile))
            {
                var hdr = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), 4);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), headerPickleSize);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), picklePayloadSize);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), (uint)jsonBytes.Length);
                fs.Write(hdr);
                fs.Write(jsonBytes);
                if (alignedJsonLen > jsonBytes.Length)
                    fs.Write(new byte[alignedJsonLen - jsonBytes.Length]);
                fs.Write(htmlBytes);
                fs.Write(jsBytes);
            }

            using var archive = new AsarArchive(tmpFile);
            Assert.True(archive.Contains("pc-dist/login.html"));
            Assert.Equal(htmlBytes, archive.Read("/pc-dist/login.html"));
            var mainJs = archive.Read("main-dist/main.js");
            Assert.NotNull(mainJs);
            Assert.Equal("697", OfficialZaloInfo.ExtractClientVersion(mainJs!));
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [Fact]
    public void ExtractClientVersion_SupportsIntegerAndScientificNotation()
    {
        Assert.Equal("697", OfficialZaloInfo.ExtractClientVersion(Encoding.UTF8.GetBytes("x,getClientVersion:function(){return 697},y")));
        Assert.Equal("1000", OfficialZaloInfo.ExtractClientVersion(Encoding.UTF8.GetBytes("x,getClientVersion:function(){return 1e3},y")));
    }

    [Fact]
    public void LocalWindowsZalo_IfInstalled_IsDetectedAndVerified()
    {
        var local = ZaloRuntimeLocator.FindInstalledWindowsZalo();
        if (local is null) return; // CI or machine without Zalo PC
        Assert.True(File.Exists(local.AsarPath));
        using var asar = new AsarArchive(local.AsarPath);
        Assert.True(asar.Contains("pc-dist/login.html"));
        Assert.True(asar.Contains("pc-dist/index.html"));
        Assert.True(asar.Contains("main-dist/main.js"));
    }
}
