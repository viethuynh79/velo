using System.Text;

namespace Olaz.Core.Runtime;

public sealed class FsBridgeException(string code, string path) : Exception($"{code}: {path}")
{
    public string Code { get; } = code;
    public string TargetPath { get; } = path;
}

/// <summary>
/// Implements <c>$znode.fs</c>, <c>$znode.fsPromise</c>, <c>$znode.fsExtra</c>, <c>$znode.rimraf</c>,
/// <c>$znode.nativelibs.fileUtilitiesAddon / fileUtilsAddon</c>, and <c>$zFileManager.*</c>.
/// </summary>
public static class FileSystemBridge
{
    public static void Install(ZaloBridge bridge, ZaloPlatform platform)
    {
        string? Map(string? path) => platform.TranslatePath(path);

        string Writable(string? path)
        {
            var mapped = Map(path);
            if (string.IsNullOrWhiteSpace(mapped) || !platform.IsWritable(mapped))
                throw new FsBridgeException("EACCES", path ?? "");
            return mapped;
        }

        bool Exists(string? path)
        {
            var mapped = Map(path);
            return !string.IsNullOrWhiteSpace(mapped) && (File.Exists(mapped) || Directory.Exists(mapped));
        }

        string RequireExists(string? path)
        {
            var mapped = Map(path);
            if (string.IsNullOrWhiteSpace(mapped) || (!File.Exists(mapped) && !Directory.Exists(mapped)))
                throw new FsBridgeException("ENOENT", path ?? "");
            return mapped;
        }

        Dictionary<string, object?> Stat(string? rawPath)
        {
            var path = RequireExists(rawPath);
            var isDir = Directory.Exists(path);
            FileSystemInfo info = isDir ? new DirectoryInfo(path) : new FileInfo(path);
            long size = isDir ? 0 : ((FileInfo)info).Length;
            var mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            var ctime = new DateTimeOffset(info.CreationTimeUtc).ToUnixTimeMilliseconds();
            var atime = new DateTimeOffset(info.LastAccessTimeUtc).ToUnixTimeMilliseconds();
            var isSymLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;
            return new Dictionary<string, object?>
            {
                ["__stats"] = true,
                ["size"] = size,
                ["mode"] = isDir ? 16877 : 33188,
                ["mtimeMs"] = mtime,
                ["ctimeMs"] = mtime,
                ["atimeMs"] = atime,
                ["birthtimeMs"] = ctime,
                ["isFile"] = !isDir && !isSymLink,
                ["isDirectory"] = isDir,
                ["isSymbolicLink"] = isSymLink
            };
        }

        void MkDir(string? path, bool recursive)
        {
            var mapped = Map(path);
            if (recursive && !string.IsNullOrWhiteSpace(mapped) && Directory.Exists(mapped)) return;
            var target = Writable(path);
            if (!recursive)
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                    throw new FsBridgeException("ENOENT", target);
            }
            Directory.CreateDirectory(target);
        }

        void Remove(string? path)
        {
            if (!Exists(path)) return;
            var target = Writable(path);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            else if (File.Exists(target)) File.Delete(target);
        }

        List<object?> ReadDir(string? path)
        {
            var dir = RequireExists(path);
            return Directory.EnumerateFileSystemEntries(dir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .OrderBy(n => n, StringComparer.Ordinal)
                .Cast<object?>()
                .ToList();
        }

        void Move(string? from, string? to)
        {
            var src = RequireExists(from);
            var dst = Writable(to);
            if (Exists(dst)) Remove(dst);
            var dstParent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
            if (Directory.Exists(src)) Directory.Move(src, dst);
            else File.Move(src, dst);
        }

        void Copy(string? from, string? to)
        {
            var src = RequireExists(from);
            var dst = Writable(to);
            if (Exists(dst)) Remove(dst);
            var dstParent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
            if (Directory.Exists(src)) CopyDirectory(src, dst);
            else File.Copy(src, dst, overwrite: true);
        }

        static bool IsRecursive(object? opts) =>
            opts is Dictionary<string, object?> d && d.TryGetValue("recursive", out var r) && r is true;

        void RegisterBoth(string[] asyncNames, string[] syncNames, ZaloBridge.SyncHandler body)
        {
            foreach (var name in asyncNames) bridge.Async(name, a => Task.FromResult(body(a)));
            foreach (var name in syncNames) bridge.Sync(name, body);
        }

        RegisterBoth(["$znode.fs.access", "$znode.fsPromise.access"], ["$znode.fs.accessSync"], args =>
        {
            RequireExists(args.GetString(0));
            return null;
        });

        bridge.Sync("$znode.fs.existsSync", args => Exists(args.GetString(0)));
        bridge.Sync("$znode.fsExtra.existsSync", args => Exists(args.GetString(0)));
        bridge.Async("$znode.fsExtra.pathExists", args => Task.FromResult<object?>(Exists(args.GetString(0))));
        bridge.Async("$znode.fs.exists", args => Task.FromResult<object?>(Exists(args.GetString(0))));

        RegisterBoth(
            ["$znode.fs.stat", "$znode.fs.lstat", "$znode.fsPromise.stat", "$znode.fsPromise.lstat"],
            ["$znode.fs.statSync", "$znode.fsExtra.statSync"],
            args => Stat(args.GetString(0)));

        RegisterBoth(["$znode.fs.mkdir", "$znode.fsPromise.mkdir"], ["$znode.fs.mkdirSync"], args =>
        {
            MkDir(args.GetString(0), IsRecursive(args[1]));
            return null;
        });

        RegisterBoth(["$znode.fsExtra.ensureDir"], ["$znode.fsExtra.ensureDirSync"], args =>
        {
            MkDir(args.GetString(0), recursive: true);
            return null;
        });

        RegisterBoth(["$znode.fs.readdir", "$znode.fsPromise.readdir"], ["$znode.fs.readdirSync"],
            args => ReadDir(args.GetString(0)));

        RegisterBoth(
            ["$znode.fs.unlink", "$znode.fsPromise.unlink", "$znode.fs.rmdir", "$znode.fsPromise.rmdir", "$znode.fsPromise.rm", "$znode.fsExtra.remove"],
            ["$znode.fs.unlinkSync", "$znode.fsExtra.removeSync"],
            args => { Remove(args.GetString(0)); return null; });

        RegisterBoth(["$znode.fsExtra.move", "$znode.fsExtra.rename"], ["$znode.fsExtra.renameSync"], args =>
        {
            Move(args.GetString(0), args.GetString(1));
            return null;
        });

        RegisterBoth(["$znode.fsExtra.copy"], ["$znode.fsExtra.copySync"], args =>
        {
            Copy(args.GetString(0), args.GetString(1));
            return null;
        });

        RegisterBoth(["$znode.fs.link", "$znode.fsPromise.link"], [], args =>
        {
            Copy(args.GetString(0), args.GetString(1));
            return null;
        });

        bridge.Async("$znode.rimraf", args => { Remove(args.GetString(0)); return Task.FromResult<object?>(null); });

        bridge.Async("$znode.nativelibs.fileUtilitiesAddon.detectHardlinksAsync", _ =>
            Task.FromResult<object?>(new List<object?>()));

        static Dictionary<string, object?> DetectFilesystem(string? rawPath)
        {
            var fsType = "NTFS";
            try
            {
                var root = Path.GetPathRoot(string.IsNullOrWhiteSpace(rawPath) ? "C:\\" : rawPath);
                if (!string.IsNullOrEmpty(root))
                {
                    var d = new DriveInfo(root);
                    if (d.IsReady && !string.IsNullOrWhiteSpace(d.DriveFormat))
                        fsType = d.DriveFormat;
                }
            }
            catch { }
            return new Dictionary<string, object?> { ["filesystemType"] = fsType };
        }

        bridge.Async("$znode.nativelibs.fileUtilitiesAddon.detectFilesystemAsync", args =>
            Task.FromResult<object?>(DetectFilesystem(Map(args.GetString(0)))));
        bridge.Sync("$znode.nativelibs.fileUtilitiesAddon.detectFilesystemSync", args =>
            DetectFilesystem(Map(args.GetString(0))));
        bridge.Async("$znode.nativelibs.fileUtilitiesAddon.getDirectorySizeAsync", _ =>
            Task.FromResult<object?>(new Dictionary<string, object?> { ["size"] = 0L }));

        bridge.Async("$znode.nativelibs.zfileAddon.diskInfo", _ =>
        {
            var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    var root = d.Name.ToUpperInvariant();
                    var total = d.TotalSize;
                    var free = d.AvailableFreeSpace;
                    map[root] = new Dictionary<string, object?>
                    {
                        ["name"] = root,
                        ["label"] = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel,
                        ["totalSpace"] = total,
                        ["usedSpace"] = Math.Max(0L, total - free),
                        ["freeSpace"] = free,
                        ["isExternal"] = d.DriveType is DriveType.Removable or DriveType.CDRom or DriveType.Network
                    };
                }
                catch { }
            }
            return Task.FromResult<object?>(map);
        });

        bridge.Sync("$znode.nativelibs.zfileAddon.canReadAndWrite", args =>
            platform.IsWritable(args.GetString(0)));

        bridge.Sync("$znode.nativelibs.fileUtilsAddon.getDiskUsage", args =>
        {
            var root = Path.GetPathRoot(Map(args.GetString(0)) ?? platform.UserDataDir) ?? "C:\\";
            var drive = new DriveInfo(root);
            var total = drive.TotalSize;
            var free = drive.AvailableFreeSpace;
            return new Dictionary<string, object?>
            {
                ["total"] = total,
                ["free"] = free,
                ["available"] = free,
                ["used"] = Math.Max(0, total - free)
            };
        });

        bridge.Async("$znode.fs.readFile", args =>
        {
            var path = RequireExists(args.GetString(0));
            var bytes = File.ReadAllBytes(path);
            var enc = args.GetString(1) ?? (args.GetDict(1)?.TryGetValue("encoding", out var e) == true ? e as string : null);
            return Task.FromResult<object?>(enc is null ? bytes : Encoding.UTF8.GetString(bytes));
        });

        bridge.Async("$znode.fs.writeFile", args =>
        {
            var path = Writable(args.GetString(0));
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, args.GetBytes(1) ?? []);
            File.Move(tmp, path, overwrite: true);
            return Task.FromResult<object?>(null);
        });

        InstallFileManager(bridge, platform);
    }

    private static void InstallFileManager(ZaloBridge bridge, ZaloPlatform platform)
    {
        var logDir = Path.Combine(platform.UserDataDir, "cal");

        bridge.Sync("$zFileManager.getSentryConfig", _ => null);
        bridge.Async("$zFileManager.saveSentryConfig", _ => Task.FromResult<object?>(null));

        bridge.Async("$zFileManager.getViewerkey", args =>
        {
            var dir = args.GetString(0) ?? platform.UserDataDir;
            var file = Path.Combine(dir, "z_u.txt");
            if (!File.Exists(file))
                throw new BridgeException("z_u.txt not found");
            return Task.FromResult<object?>(File.ReadAllText(file, Encoding.UTF8));
        });

        bridge.Async("$zFileManager.writeRecentId", args =>
        {
            var target = Path.Combine(platform.UserDataDir, "z_u.txt");
            var tmp = target + ".tmp";
            File.WriteAllText(tmp, args.GetString(0) ?? "", Encoding.UTF8);
            File.Move(tmp, target, overwrite: true);
            return Task.FromResult<object?>(null);
        });

        string LogFile(string? name) => Path.Combine(logDir, Path.GetFileName(name ?? "z.log"));

        bridge.Async("$zFileManager.writeZLog", args =>
        {
            Directory.CreateDirectory(logDir);
            var target = LogFile(args.GetString(0));
            var bytes = args.GetBytes(1) ?? [];
            var overwrite = args.GetDict(2)?.TryGetValue("overwrite", out var ov) == true && ov is true;
            if (overwrite || !File.Exists(target)) File.WriteAllBytes(target, bytes);
            else
            {
                using var fs = new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.Read);
                fs.Write(bytes, 0, bytes.Length);
            }
            return Task.FromResult<object?>(null);
        });

        bridge.Async("$zFileManager.writeZLogBetween", args =>
        {
            Directory.CreateDirectory(logDir);
            var target = LogFile(args.GetString(0));
            var bytes = args.GetBytes(1) ?? [];
            using var fs = new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(bytes, 0, bytes.Length);
            return Task.FromResult<object?>(null);
        });

        bridge.Async("$zFileManager.readZLog", args =>
        {
            var target = LogFile(args.GetString(0));
            return Task.FromResult<object?>(File.Exists(target) ? File.ReadAllText(target, Encoding.UTF8) : null);
        });

        bridge.Async("$zFileManager.scandirLog", _ =>
            Task.FromResult<object?>(Directory.Exists(logDir)
                ? Directory.EnumerateFiles(logDir).Select(Path.GetFileName).Cast<object?>().ToList()
                : new List<object?>()));

        bridge.Async("$zFileManager.getExtraLogFiles", _ => Task.FromResult<object?>(new List<object?>()));

        foreach (var name in new[] { "getQosLog", "getActionLog", "readUptimeLog" })
            bridge.Async($"$zFileManager.{name}", _ => Task.FromResult<object?>(""));

        // Lightweight in-memory header store for Zalo's binary .calf log instructions
        // so ZLOG._flush never spins in an exponential-backoff retry loop.
        var binaryLogHeaders = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        bridge.Async("$zFileManager.initBinaryLogFile", args =>
        {
            var file = args.GetString(0) ?? "";
            var initBytes = args.GetBytes(1) ?? [];
            binaryLogHeaders[file] = initBytes;
            return Task.FromResult<object?>(new Dictionary<string, object?> { ["type"] = "OK" });
        });

        bridge.Async("$zFileManager.readLogRange", args =>
        {
            var file = args.GetString(0) ?? "";
            var offset = args.GetInt(1) ?? 0;
            var length = args.GetInt(2) ?? 8;
            if (binaryLogHeaders.TryGetValue(file, out var buf) && offset == 0 && buf.Length >= length)
            {
                var slice = new byte[length];
                Buffer.BlockCopy(buf, 0, slice, 0, length);
                return Task.FromResult<object?>(new Dictionary<string, object?> { ["type"] = "OK", ["data"] = slice });
            }
            return Task.FromResult<object?>(new Dictionary<string, object?> { ["type"] = "ERROR" });
        });

        bridge.Async("$zFileManager.writeLogRange", args =>
        {
            var file = args.GetString(0) ?? "";
            var offset = args.GetInt(1) ?? 0;
            var data = args.GetBytes(2) ?? [];
            if (offset == 0 && data.Length <= 64)
                binaryLogHeaders[file] = data;
            return Task.FromResult<object?>(new Dictionary<string, object?> { ["type"] = "OK" });
        });

        foreach (var name in new[]
                 {
                     "removeQosLog", "removeActionLog", "writeActionLog", "writeUptimeLog", "truncateFileUpto",
                     "cleanupLogFileDescriptors", "sealCalfLog", "mergeCalfLogGroup", "trustBlob"
                 })
        {
            bridge.Async($"$zFileManager.{name}", _ => Task.FromResult<object?>(null));
        }

        bridge.Async("$zFileManager.getInstallSource", _ =>
            throw new BridgeException("ENOENT: install source"));

        bridge.Async("$zFileManager.getFileArrayBuffer", args =>
        {
            var p = platform.TranslatePath(args.GetString(0)) ?? "";
            if (!File.Exists(p)) throw new FsBridgeException("ENOENT", args.GetString(0) ?? "");
            return Task.FromResult<object?>(new ArrayBufferValue(File.ReadAllBytes(p)));
        });

        bridge.Async("$zFileManager.readFileAsync", args =>
        {
            var p = platform.TranslatePath(args.GetString(0)) ?? "";
            if (!File.Exists(p)) throw new FsBridgeException("ENOENT", args.GetString(0) ?? "");
            var data = File.ReadAllBytes(p);
            var enc = args.GetString(1) ?? (args.GetDict(1)?.TryGetValue("encoding", out var e) == true ? e as string : null);
            return Task.FromResult<object?>(enc is null ? data : Encoding.UTF8.GetString(data));
        });

        bridge.Async("$zFileManager.svcStatAsync", args =>
        {
            var p = platform.TranslatePath(args.GetString(0)) ?? "";
            if (!File.Exists(p)) throw new FsBridgeException("ENOENT", args.GetString(0) ?? "");
            return Task.FromResult<object?>(new Dictionary<string, object?> { ["size"] = new FileInfo(p).Length });
        });

        bridge.Async("$zFileManager.writeBufferToPath", args =>
        {
            var rawTarget = args.GetString(0) ?? "";
            var target = platform.TranslatePath(rawTarget) ?? "";
            if (!platform.IsWritable(target)) throw new FsBridgeException("EACCES", rawTarget);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var tmp = target + ".tmp";
            File.WriteAllBytes(tmp, args.GetBytes(1) ?? []);
            File.Move(tmp, target, overwrite: true);
            return Task.FromResult<object?>(true);
        });
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }
}
