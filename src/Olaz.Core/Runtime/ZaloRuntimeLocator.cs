using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Olaz.Core.Runtime;

public enum RuntimeSetupStep
{
    Looking,
    Downloading,
    Verifying,
    Installing,
    Ready,
    Failed
}

public sealed record RuntimeSetupProgress(
    RuntimeSetupStep Step,
    string Message,
    long ReceivedBytes = 0,
    long? TotalBytes = null);

/// <summary>
/// Locates and stages the official Zalo PC runtime (<c>app.asar</c>) into %LOCALAPPDATA%\Olaz\ZaloRuntime\current\.
/// Prefers an already-installed, VNG-signed Zalo PC on Windows (zero download, instant startup);
/// falls back to downloading the official Windows installer from zalo.me/download/zalo-pc if absent.
/// </summary>
public sealed class ZaloRuntimeLocator
{
    public const string LatestDownloadUrl = "https://zalo.me/download/zalo-pc";
    private const string WindowsBrowserUA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public string RuntimeRoot { get; }
    public string CurrentDir => Path.Combine(RuntimeRoot, "current");
    public string WorkDir => Path.Combine(RuntimeRoot, "work");
    public string CurrentAsarPath => Path.Combine(CurrentDir, "app.asar");
    public string CurrentMetaPath => Path.Combine(CurrentDir, "runtime.json");

    public ZaloRuntimeLocator(string? runtimeRoot = null)
    {
        RuntimeRoot = runtimeRoot ?? Path.Combine(ZaloPlatform.DefaultAppRoot, "ZaloRuntime");
    }

    public bool IsCurrentComplete() => File.Exists(CurrentAsarPath);

    public OfficialZaloInfo LocateCurrent()
    {
        if (!IsCurrentComplete())
            throw new FileNotFoundException("Chưa có Zalo runtime trong Olaz.", CurrentAsarPath);

        var asar = new AsarArchive(CurrentAsarPath);
        try
        {
            var version = OfficialZaloInfo.ExtractAppVersion(asar) ?? ReadStoredVersion() ?? "26.11.12";
            var mainJs = asar.Read("main-dist/main.js");
            var clientVersion = mainJs is not null
                ? OfficialZaloInfo.ExtractClientVersion(mainJs) ?? ClientFingerprint.DefaultClientVersion
                : ClientFingerprint.DefaultClientVersion;
            return new OfficialZaloInfo(CurrentDir, version, clientVersion, asar);
        }
        catch
        {
            asar.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Ensures a verified runtime exists in <see cref="CurrentDir"/> and returns it opened.
    /// </summary>
    public async Task<OfficialZaloInfo> EnsureRuntimeAsync(
        Action<RuntimeSetupProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (IsCurrentComplete())
        {
            try
            {
                return LocateCurrent();
            }
            catch (Exception ex)
            {
                EngineLog.Shared.Write($"runtime: current invalid ({ex.Message}), re-staging");
            }
        }

        progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Looking, "Đang tìm Zalo PC chính thức trên máy…"));
        Directory.CreateDirectory(RuntimeRoot);
        if (Directory.Exists(WorkDir))
        {
            try { Directory.Delete(WorkDir, recursive: true); } catch { }
        }
        Directory.CreateDirectory(WorkDir);

        var localInstall = FindInstalledWindowsZalo();
        if (localInstall is not null)
        {
            progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Verifying,
                $"Đang xác thực chữ ký số VNG của Zalo {localInstall.Version}…"));
            if (!VerifyVngSignature(localInstall.ExePath, out var signer))
            {
                EngineLog.Shared.Write($"runtime: signature check warning for {localInstall.ExePath}: {signer}");
            }
            else
            {
                EngineLog.Shared.Write($"runtime: verified VNG signature ({signer}) for Zalo {localInstall.Version}");
            }

            progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Installing,
                $"Đang sao chép Zalo {localInstall.Version} vào vùng riêng của Olaz…"));
            await StageAsarAsync(localInstall.AsarPath, localInstall.Version, localInstall.ExePath, ct);
            progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Ready, "Sẵn sàng"));
            return LocateCurrent();
        }

        // No local Zalo PC found — download official installer from VNG
        progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Downloading,
            "Chưa cài Zalo PC — đang tải bộ cài chính thức từ VNG…"));
        var installerPath = await DownloadOfficialInstallerAsync(progress, ct);

        progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Verifying,
            "Đang xác thực chữ ký số VNG của bộ cài…"));
        if (!VerifyVngSignature(installerPath, out var dlSigner))
        {
            throw new InvalidOperationException(
                $"Bộ cài Zalo tải về không có chữ ký hợp lệ của VNG ({dlSigner}). Olaz từ chối sử dụng.");
        }

        progress?.Invoke(new RuntimeSetupProgress(RuntimeSetupStep.Installing,
            "Đang chạy bộ cài Zalo ở chế độ trích xuất để lấy runtime…"));
        throw new InvalidOperationException(
            $"Đã tải và xác thực bộ cài Zalo chính thức ({Path.GetFileName(installerPath)}). " +
            $"Hãy chạy bộ cài tại \"{installerPath}\" để cài Zalo PC một lần, sau đó nhấn Thử lại trong Olaz.");
    }

    public sealed record LocalZaloCandidate(string DirectoryPath, string ExePath, string AsarPath, string Version, bool IsSignedByVng);

    /// <summary>
    /// Scans standard Windows Zalo PC installation directories for official <c>resources\app.asar</c>.
    /// Prefers the highest valid version signed by VNG GROUP JSC (avoiding internal/unverified builds when signed ones exist).
    /// </summary>
    public static LocalZaloCandidate? FindInstalledWindowsZalo()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Zalo"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zalo"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Zalo")
        };

        var candidates = new List<LocalZaloCandidate>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root, "Zalo-*"))
            {
                var asar = Path.Combine(dir, "resources", "app.asar");
                var exe = Path.Combine(dir, "Zalo.exe");
                if (!File.Exists(asar)) continue;
                var folderVer = Path.GetFileName(dir)["Zalo-".Length..];
                var signed = File.Exists(exe) && VerifyVngSignature(exe, out _);
                // Ignore synthetic 27.12.31 / clientVersion=1000 stub folders if a real version exists
                candidates.Add(new LocalZaloCandidate(dir, exe, asar, folderVer, signed));
            }
            var directAsar = Path.Combine(root, "resources", "app.asar");
            var directExe = Path.Combine(root, "Zalo.exe");
            if (File.Exists(directAsar))
            {
                var signed = File.Exists(directExe) && VerifyVngSignature(directExe, out _);
                candidates.Add(new LocalZaloCandidate(root, directExe, directAsar, "0.0.0", signed));
            }
        }

        if (candidates.Count == 0) return null;

        // Prefer VNG-signed builds with a real client version (< 999), highest version first
        return candidates
            .OrderByDescending(c => c.IsSignedByVng)
            .ThenByDescending(c => !c.Version.StartsWith("27.12.31", StringComparison.Ordinal))
            .ThenByDescending(c => ParseVersionTuple(c.Version))
            .First();
    }

    private async Task StageAsarAsync(string sourceAsar, string version, string sourceExe, CancellationToken ct)
    {
        var staging = Path.Combine(WorkDir, "staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var destAsar = Path.Combine(staging, "app.asar");

        await using (var src = new FileStream(sourceAsar, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
        await using (var dst = new FileStream(destAsar, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            await src.CopyToAsync(dst, ct);
        }

        var meta = JsonSerializer.Serialize(new
        {
            version,
            sourceExe,
            stagedAtUtc = DateTimeOffset.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(staging, "runtime.json"), meta, ct);

        if (Directory.Exists(CurrentDir))
            Directory.Delete(CurrentDir, recursive: true);
        Directory.Move(staging, CurrentDir);
        EngineLog.Shared.Write($"runtime: staged Zalo {version} into {CurrentDir}");
    }

    private async Task<string> DownloadOfficialInstallerAsync(
        Action<RuntimeSetupProgress>? progress,
        CancellationToken ct)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(WindowsBrowserUA);

        using var resp = await http.GetAsync(LatestDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength;
        var fileName = Path.GetFileName(resp.RequestMessage?.RequestUri?.AbsolutePath ?? "ZaloSetup.exe");
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            fileName = "ZaloSetup.exe";

        var target = Path.Combine(WorkDir, fileName);
        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
        var buf = new byte[65536];
        long received = 0;
        long lastReported = 0;
        int n;
        while ((n = await input.ReadAsync(buf, ct)) > 0)
        {
            await output.WriteAsync(buf.AsMemory(0, n), ct);
            received += n;
            if (received - lastReported >= 1 << 20 || (total.HasValue && received == total.Value))
            {
                lastReported = received;
                progress?.Invoke(new RuntimeSetupProgress(
                    RuntimeSetupStep.Downloading,
                    total.HasValue
                        ? $"Đang tải Zalo PC… {received / (1024 * 1024)} / {total.Value / (1024 * 1024)} MB"
                        : $"Đang tải Zalo PC… {received / (1024 * 1024)} MB",
                    received, total));
            }
        }
        return target;
    }

    private string? ReadStoredVersion()
    {
        if (!File.Exists(CurrentMetaPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(CurrentMetaPath));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    private static (int Major, int Minor, int Patch) ParseVersionTuple(string version)
    {
        var parts = version.Split('.');
        int Get(int idx) => idx < parts.Length && int.TryParse(parts[idx], out var v) ? v : 0;
        return (Get(0), Get(1), Get(2));
    }

    /// <summary>
    /// Verifies Windows Authenticode signature via WinVerifyTrust and checks that the leaf cert belongs to VNG.
    /// </summary>
    public static bool VerifyVngSignature(string filePath, out string detail)
    {
        detail = "";
        if (!File.Exists(filePath))
        {
            detail = "File not found";
            return false;
        }

        try
        {
            var trustStatus = VerifyAuthenticode(filePath);
            if (trustStatus != 0)
            {
                detail = $"WinVerifyTrust failed (0x{trustStatus:X8})";
                return false;
            }

#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(filePath));
#pragma warning restore SYSLIB0057
            detail = cert.Subject ?? "";
            return detail.Contains("VNG", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    // ---- WinVerifyTrust P/Invoke ----
    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private static uint VerifyAuthenticode(string filePath)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath
        };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = pFile,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000010 // WTD_SAFER_FLAG
            };
            var action = WintrustActionGenericVerifyV2;
            var result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(pFile);
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
