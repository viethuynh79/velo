using System.Text.Json;
using Microsoft.UI.Dispatching;
using Olaz.Core.Runtime;
using Windows.UI.ViewManagement;

namespace Olaz.App.Helpers;

/// <summary>
/// Per-channel frame-rate &amp; animation quality presets inspired by <c>stesel/react-frame-rate</c>
/// (adaptive 60 / 30 / 15 FPS budgets so high-frequency callbacks never starve scrolling or low-end laptops).
/// </summary>
public enum MotionPreset
{
    /// <summary>Full 60/120Hz GPU springs, staggered entrances, micro-interactions (default).</summary>
    Smooth60 = 0,
    /// <summary>Crisp fast transitions with 30 FPS throttled list/scroll callbacks.</summary>
    Balanced30 = 1,
    /// <summary>Minimal motion + 15 FPS callback budget for low-end devices &amp; battery saver.</summary>
    Lite15 = 2
}

public sealed class UiPreferences
{
    public MotionPreset MotionPreset { get; set; } = MotionPreset.Smooth60;
    public bool ShowPerfHud { get; set; }
    public string Theme { get; set; } = "Default";
    public string Backdrop { get; set; } = "None";
}

/// <summary>
/// Centralized frame-rate budget &amp; persisted UI preferences for Velo.
/// Automatically honors Windows' <see cref="UISettings.AnimationsEnabled"/> setting.
/// </summary>
public static class FrameRateBudget
{
    private static readonly UISettings OsUiSettings = new();
    private static readonly string PrefsPath = Path.Combine(ZaloPlatform.DefaultAppRoot, "velo-ui-prefs.json");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static UiPreferences _prefs = LoadPrefs();

    public static event Action? Changed;

    public static MotionPreset Preset => _prefs.MotionPreset;
    public static bool ShowPerfHud => _prefs.ShowPerfHud;
    public static string SavedTheme => _prefs.Theme;
    public static string SavedBackdrop => _prefs.Backdrop;

    /// <summary>True when GPU animations should animate smoothly (preset allows + Windows animations enabled).</summary>
    public static bool AnimationsAllowed
    {
        get
        {
            if (_prefs.MotionPreset == MotionPreset.Lite15) return false;
            try { return OsUiSettings.AnimationsEnabled; } catch { return true; }
        }
    }

    /// <summary>Target FPS cap for throttled UI channels (60 / 30 / 15).</summary>
    public static int TargetFps => _prefs.MotionPreset switch
    {
        MotionPreset.Smooth60 => 60,
        MotionPreset.Balanced30 => 30,
        _ => 15
    };

    /// <summary>Coalesce interval (ms) for conversation list &amp; badge updates.</summary>
    public static int ListCoalesceMs => _prefs.MotionPreset switch
    {
        MotionPreset.Smooth60 => 18,
        MotionPreset.Balanced30 => 33,
        _ => 66
    };

    /// <summary>Throttle interval (ms) for scroll-position observers (FAB show/hide).</summary>
    public static int ScrollObserveMs => _prefs.MotionPreset switch
    {
        MotionPreset.Smooth60 => 20,
        MotionPreset.Balanced30 => 36,
        _ => 72
    };

    /// <summary>Debounce interval (ms) for live search filtering.</summary>
    public static int SearchDebounceMs => _prefs.MotionPreset switch
    {
        MotionPreset.Smooth60 => 45,
        MotionPreset.Balanced30 => 75,
        _ => 115
    };

    /// <summary>Duration multiplier for GPU animations (1.0 full, 0.72 snappy balanced, 0.0 instant).</summary>
    public static double MotionScale => !AnimationsAllowed ? 0.0 : _prefs.MotionPreset switch
    {
        MotionPreset.Smooth60 => 1.0,
        MotionPreset.Balanced30 => 0.72,
        _ => 0.0
    };

    public static bool EnableStagger => AnimationsAllowed && _prefs.MotionPreset == MotionPreset.Smooth60;
    public static bool EnableMicroInteractions => AnimationsAllowed && _prefs.MotionPreset != MotionPreset.Lite15;

    public static int ScaleDuration(int baseMs)
    {
        var scale = MotionScale;
        return scale <= 0.01 ? 0 : Math.Max(60, (int)Math.Round(baseMs * scale));
    }

    public static void SetMotionPreset(MotionPreset preset)
    {
        if (_prefs.MotionPreset == preset) return;
        _prefs.MotionPreset = preset;
        SavePrefs();
        Changed?.Invoke();
    }

    public static void SetShowPerfHud(bool show)
    {
        if (_prefs.ShowPerfHud == show) return;
        _prefs.ShowPerfHud = show;
        SavePrefs();
        Changed?.Invoke();
    }

    public static void SetAppearance(string? theme = null, string? backdrop = null)
    {
        var dirty = false;
        if (!string.IsNullOrEmpty(theme) && _prefs.Theme != theme) { _prefs.Theme = theme; dirty = true; }
        if (!string.IsNullOrEmpty(backdrop) && _prefs.Backdrop != backdrop) { _prefs.Backdrop = backdrop; dirty = true; }
        if (dirty) SavePrefs();
    }

    private static UiPreferences LoadPrefs()
    {
        try
        {
            if (File.Exists(PrefsPath))
            {
                var parsed = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(PrefsPath));
                if (parsed is not null) return parsed;
            }
        }
        catch { }
        return new UiPreferences();
    }

    private static void SavePrefs()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PrefsPath)!);
            File.WriteAllText(PrefsPath, JsonSerializer.Serialize(_prefs, JsonOpts));
        }
        catch { }
    }
}

/// <summary>
/// Per-callback frame-rate limiter inspired by <c>stesel/react-frame-rate</c>.
/// Guarantees a high-frequency callback (scroll events, resize events, WebSocket ticks)
/// runs at most once per configured FPS interval while always delivering the trailing update.
/// </summary>
public sealed class FrameThrottler
{
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<int> _intervalMsProvider;
    private readonly Action _callback;
    private long _lastRunTicks;
    private bool _pendingTrailing;

    public FrameThrottler(DispatcherQueue dispatcher, Func<int> intervalMsProvider, Action callback)
    {
        _intervalMsProvider = intervalMsProvider;
        _callback = callback;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) =>
        {
            if (!_pendingTrailing) return;
            _pendingTrailing = false;
            _lastRunTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _callback();
        };
    }

    /// <summary>Triggers the callback immediately if the FPS window has elapsed, or schedules one trailing call.</summary>
    public void Request(bool leading = true)
    {
        var intervalMs = Math.Max(8, _intervalMsProvider());
        var elapsedMs = _lastRunTicks == 0
            ? double.MaxValue
            : System.Diagnostics.Stopwatch.GetElapsedTime(_lastRunTicks).TotalMilliseconds;

        if (leading && elapsedMs >= intervalMs && !_timer.IsRunning)
        {
            _pendingTrailing = false;
            _lastRunTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _callback();
            return;
        }

        _pendingTrailing = true;
        if (!_timer.IsRunning)
        {
            var remaining = Math.Max(8, intervalMs - (int)Math.Min(intervalMs, elapsedMs));
            _timer.Interval = TimeSpan.FromMilliseconds(leading ? remaining : intervalMs);
            _timer.Start();
        }
    }

    /// <summary>Debounces until input stays quiet for the full interval (ideal for search boxes).</summary>
    public void Debounce()
    {
        _pendingTrailing = true;
        _timer.Stop();
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, _intervalMsProvider()));
        _timer.Start();
    }

    public void Cancel()
    {
        _pendingTrailing = false;
        _timer.Stop();
    }
}
