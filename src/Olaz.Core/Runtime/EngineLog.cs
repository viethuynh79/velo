using System.Collections.Concurrent;
using System.Text;

namespace Olaz.Core.Runtime;

/// <summary>
/// Thread-safe diagnostic logger writing shapes and lifecycle events (never message content or tokens)
/// to %LOCALAPPDATA%\Olaz\logs\engine.log.
/// </summary>
public sealed class EngineLog
{
    public static EngineLog Shared { get; } = new();

    private readonly object _gate = new();
    private readonly string _logPath;
    private readonly ConcurrentQueue<string> _recent = new();
    private const int MaxRecent = 300;
    private const long MaxFileBytes = 5 * 1024 * 1024;

    public event Action<string>? OnLine;

    public EngineLog(string? logDirectory = null)
    {
        var dir = logDirectory ?? Path.Combine(ZaloPlatform.DefaultAppRoot, "logs");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "engine.log");
    }

    public string LogPath => _logPath;

    public IReadOnlyList<string> RecentLines => _recent.ToArray();

    public void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
        _recent.Enqueue(line);
        while (_recent.Count > MaxRecent && _recent.TryDequeue(out _)) { }

        lock (_gate)
        {
            try
            {
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxFileBytes)
                {
                    var rotated = _logPath + ".old";
                    File.Move(_logPath, rotated, overwrite: true);
                }
                File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash the app.
            }
        }

        OnLine?.Invoke(line);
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
