using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace Olaz.App.Helpers;

/// <summary>
/// Lightweight, zero-overhead-when-disabled UI performance profiler inspired by
/// <c>epicweb-dev/react-performance</c>. Measures live compositor FPS (only when HUD is active),
/// list/timeline diff durations, skipped redundant renders, and image cache hit ratio.
/// </summary>
public static class UiPerfMonitor
{
    private static bool _sampling;
    private static int _framesInWindow;
    private static long _windowStartTicks;
    private static double _currentFps;
    private static double _lastFrameMs;
    private static long _lastFrameTicks;

    public static double LastListSyncMs { get; private set; }
    public static int LastListCount { get; private set; }
    public static double LastTimelineSyncMs { get; private set; }
    public static int LastTimelineCount { get; private set; }
    public static long RailRebuilds { get; private set; }
    public static long RailSkipped { get; private set; }

    public static event Action<string>? HudSummaryUpdated;

    public static void RecordListSync(long startTicks, int count)
    {
        LastListSyncMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        LastListCount = count;
    }

    public static void RecordTimelineSync(long startTicks, int count)
    {
        LastTimelineSyncMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        LastTimelineCount = count;
    }

    public static void RecordRailRebuild() => RailRebuilds++;
    public static void RecordRailSkipped() => RailSkipped++;

    public static void SetHudSampling(bool enabled)
    {
        if (_sampling == enabled) return;
        _sampling = enabled;
        if (enabled)
        {
            _framesInWindow = 0;
            _windowStartTicks = Stopwatch.GetTimestamp();
            _lastFrameTicks = _windowStartTicks;
            CompositionTarget.Rendering += OnCompositionRendering;
            HudSummaryUpdated?.Invoke(FormatSummary());
        }
        else
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
        }
    }

    private static void OnCompositionRendering(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastFrameTicks != 0)
            _lastFrameMs = Stopwatch.GetElapsedTime(_lastFrameTicks, now).TotalMilliseconds;
        _lastFrameTicks = now;
        _framesInWindow++;

        var elapsedSec = Stopwatch.GetElapsedTime(_windowStartTicks, now).TotalSeconds;
        if (elapsedSec >= 0.5)
        {
            _currentFps = _framesInWindow / elapsedSec;
            _framesInWindow = 0;
            _windowStartTicks = now;
            HudSummaryUpdated?.Invoke(FormatSummary());
        }
    }

    public static string FormatSummary()
    {
        var (hits, misses, entries) = ImageCacheHelper.GetStats();
        var total = hits + misses;
        var hitPct = total > 0 ? (int)Math.Round(hits * 100.0 / total) : 100;
        var fpsLabel = _currentFps > 0 ? $"{_currentFps:F0} FPS ({_lastFrameMs:F1}ms)" : $"Cap {FrameRateBudget.TargetFps} FPS";
        return $"{fpsLabel} · List {LastListSyncMs:F1}ms ({LastListCount}) · Chat {LastTimelineSyncMs:F1}ms ({LastTimelineCount}) · Img {hitPct}% ({entries}) · Skip {RailSkipped}";
    }
}
