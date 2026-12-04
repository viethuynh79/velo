using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;

namespace Olaz.Core.Runtime;

/// <summary>
/// Thread-safe, non-blocking diagnostic logger writing shapes and lifecycle events
/// (never message content or tokens) to <c>%LOCALAPPDATA%\Velo\logs\engine.log</c>
/// on a single background writer so UI and WebView2 threads never stall on disk I/O.
/// </summary>
public sealed class EngineLog
{
    public static EngineLog Shared { get; } = new();

    private readonly string _logPath;
    private readonly ConcurrentQueue<string> _recent = new();
    private readonly Channel<string> _writeChannel;
    private const int MaxRecent = 250;
    private const long MaxFileBytes = 5 * 1024 * 1024;

    public event Action<string>? OnLine;

    public EngineLog(string? logDirectory = null)
    {
        var dir = logDirectory ?? Path.Combine(ZaloPlatform.DefaultAppRoot, "logs");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "engine.log");

        _writeChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(2048)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _ = Task.Run(FlushLoopAsync);
    }

    public string LogPath => _logPath;

    public IReadOnlyList<string> RecentLines => _recent.ToArray();

    public void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        _recent.Enqueue(line);
        while (_recent.Count > MaxRecent && _recent.TryDequeue(out _)) { }
        _writeChannel.Writer.TryWrite(line);
        OnLine?.Invoke(line);
    }

    private async Task FlushLoopAsync()
    {
        var sb = new StringBuilder(4096);
        var reader = _writeChannel.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            sb.Clear();
            while (reader.TryRead(out var line))
            {
                sb.AppendLine(line);
                if (sb.Length >= 16384) break;
            }
            if (sb.Length == 0) continue;

            try
            {
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxFileBytes)
                    File.Move(_logPath, _logPath + ".old", overwrite: true);
                await File.AppendAllTextAsync(_logPath, sb.ToString(), Encoding.UTF8).ConfigureAwait(false);
            }
            catch
            {
                // Logging must never crash the app.
            }
        }
    }

    /// <summary>
    /// Formats bridge argument shapes without leaking tokens or message contents.
    /// </summary>
    public static string Shape(IReadOnlyList<object?> args)
    {
        if (args.Count == 0) return "";
        var parts = new string[Math.Min(args.Count, 4)];
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = args[i] switch
            {
                null => "null",
                string s => $"str({s.Length})",
                byte[] b => $"bytes({b.Length})",
                bool b => b ? "true" : "false",
                int or long or double or float or decimal => "num",
                IDictionary<string, object?> d => $"obj({string.Join(",", d.Keys.Take(4))})",
                System.Collections.IList l => $"arr({l.Count})",
                _ => args[i]!.GetType().Name
            };
        }
        return "(" + string.Join(", ", parts) + (args.Count > 4 ? ", …" : "") + ")";
    }
}
