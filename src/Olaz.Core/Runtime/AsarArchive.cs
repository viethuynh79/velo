using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Olaz.Core.Runtime;

/// <summary>
/// Read-only access to an Electron <c>app.asar</c> archive.
/// Format: [u32 4][u32 headerPickleSize] followed by pickle [u32 payload][u32 jsonLen][json];
/// entry offsets in JSON are relative to 8 + headerPickleSize.
/// </summary>
public sealed class AsarArchive : IDisposable
{
    public readonly record struct Entry(long Offset, int Size, bool Unpacked);

    public string FilePath { get; }
    private readonly long _baseOffset;
    private readonly long _fileLength;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private bool _disposed;

    public AsarArchive(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Không tìm thấy {path}", path);

        FilePath = Path.GetFullPath(path);
        var info = new FileInfo(FilePath);
        _fileLength = info.Length;
        if (_fileLength <= 16)
            throw new InvalidDataException("app.asar không hợp lệ (file quá nhỏ).");

        using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Span<byte> header = stackalloc byte[16];
            if (fs.Read(header) != 16)
                throw new InvalidDataException("app.asar không hợp lệ.");

            var headerPickleSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            var jsonLength = BinaryPrimitives.ReadUInt32LittleEndian(header[12..16]);
            if (16L + jsonLength > _fileLength || jsonLength > 128 * 1024 * 1024)
                throw new InvalidDataException("app.asar header không hợp lệ.");

            var jsonBytes = new byte[jsonLength];
            var totalRead = 0;
            while (totalRead < jsonBytes.Length)
            {
                var n = fs.Read(jsonBytes, totalRead, jsonBytes.Length - totalRead);
                if (n == 0) throw new InvalidDataException("app.asar bị cắt cụt.");
                totalRead += n;
            }

            _baseOffset = 8L + headerPickleSize;
            using var doc = JsonDocument.Parse(jsonBytes);
            IndexNode(doc.RootElement, "");
        }

        _mmf = MemoryMappedFile.CreateFromFile(FilePath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _accessor = _mmf.CreateViewAccessor(0, _fileLength, MemoryMappedFileAccess.Read);
    }

    private void IndexNode(JsonElement node, string prefix)
    {
        if (!node.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in files.EnumerateObject())
        {
            var child = prop.Value;
            if (child.ValueKind != JsonValueKind.Object) continue;
            var path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}/{prop.Name}";
            if (child.TryGetProperty("files", out _))
            {
                IndexNode(child, path);
            }
            else if (child.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt32(out var size))
            {
                long offset = 0;
                if (child.TryGetProperty("offset", out var offEl))
                {
                    if (offEl.ValueKind == JsonValueKind.String)
                        long.TryParse(offEl.GetString(), out offset);
                    else if (offEl.ValueKind == JsonValueKind.Number)
                        offEl.TryGetInt64(out offset);
                }
                var unpacked = child.TryGetProperty("unpacked", out var unpEl) && unpEl.ValueKind == JsonValueKind.True;
                _entries[path] = new Entry(offset, size, unpacked);
            }
        }
    }

    public int EntryCount => _entries.Count;

    public bool Contains(string path) => _entries.ContainsKey(Normalize(path));

    public byte[]? Read(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = Normalize(path);
        if (!_entries.TryGetValue(key, out var entry))
            return null;

        if (entry.Unpacked)
        {
            var dir = Path.GetDirectoryName(FilePath) ?? "";
            var unpackedPath = Path.Combine(dir, "app.asar.unpacked", key.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(unpackedPath) ? File.ReadAllBytes(unpackedPath) : null;
        }

        var start = _baseOffset + entry.Offset;
        if (start < 0 || entry.Size < 0 || start + entry.Size > _fileLength)
            return null;

        var buffer = new byte[entry.Size];
        if (entry.Size > 0)
            _accessor.ReadArray(start, buffer, 0, entry.Size);
        return buffer;
    }

    public IReadOnlyList<string> PathsWithPrefix(string prefix)
    {
        var norm = Normalize(prefix);
        return _entries.Keys
            .Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
    }

    private static string Normalize(string path)
    {
        var p = Uri.UnescapeDataString(path).Replace('\\', '/');
        while (p.StartsWith('/')) p = p[1..];
        return p;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _accessor.Dispose();
        _mmf.Dispose();
    }
}

public sealed record OfficialZaloInfo(
    string RuntimeDirectory,
    string Version,
    string ClientVersion,
    AsarArchive Asar) : IDisposable
{
    public void Dispose() => Asar.Dispose();

    private static readonly Regex ClientVersionRegex = new(
        @"getClientVersion:function\(\)\{return\s+([0-9]+(?:e[0-9]+)?)\}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? ExtractClientVersion(byte[] mainJsBytes)
    {
        var source = Encoding.UTF8.GetString(mainJsBytes);
        var match = ClientVersionRegex.Match(source);
        if (!match.Success) return null;
        var raw = match.Groups[1].Value;
        if (double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var numeric) && numeric > 0)
        {
            return ((int)Math.Round(numeric)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return raw;
    }

    public static string? ExtractAppVersion(AsarArchive asar)
    {
        var pkg = asar.Read("package.json");
        if (pkg is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(pkg);
            if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        catch { }
        return null;
    }
}
