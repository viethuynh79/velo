using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.Core.Runtime;

namespace Olaz.App.Views;

public sealed partial class SettingsDialog : ContentDialog
{
    private readonly ZaloEngine _engine;
    private readonly Action<ElementTheme> _setTheme;
    private readonly Action<string> _setBackdrop;
    private readonly Action _openDebug;
    private bool _initializing = true;

    public SettingsDialog(
        ZaloEngine engine,
        ElementTheme currentTheme,
        string currentBackdrop,
        Action<ElementTheme> setTheme,
        Action<string> setBackdrop,
        Action openDebug)
    {
        InitializeComponent();
        _engine = engine;
        _setTheme = setTheme;
        _setBackdrop = setBackdrop;
        _openDebug = openDebug;

        ThemeCombo.SelectedIndex = currentTheme switch { ElementTheme.Light => 1, ElementTheme.Dark => 2, _ => 0 };
        BackdropCombo.SelectedIndex = currentBackdrop switch { "MicaAlt" => 1, "Mica" => 2, "Acrylic" => 3, _ => 0 };
        MotionPresetCombo.SelectedIndex = (int)FrameRateBudget.Preset;
        PerfHudToggle.IsOn = FrameRateBudget.ShowPerfHud;
        PerfStatsText.Text = UiPerfMonitor.FormatSummary();

        NotiToggle.IsOn = engine.NotificationSettings.Enabled;
        SoundToggle.IsOn = engine.NotificationSettings.Sound;

        StorageInfoText.Text = $"Bộ lưu trữ hiện tại: {(engine.StorageBackend == StorageBackend.Sqlite ? "SQLite (native DAL)" : "IndexedDB (WebView2)")}. Chuyển đổi sẽ đăng xuất và đồng bộ lại từ điện thoại.";
        SwitchSqliteBtn.IsEnabled = engine.StorageBackend != StorageBackend.Sqlite;
        SwitchIdbBtn.IsEnabled = engine.StorageBackend != StorageBackend.IndexedDB;

        RuntimeInfoText.Text = $"Runtime: Zalo PC {engine.ClientVersion ?? "?"}\nUser-Agent: {ClientFingerprint.UserAgent}\nLog: {EngineLog.Shared.LogPath}";
        LogText.Text = string.Join("\n", EngineLog.Shared.RecentLines.TakeLast(40));

        _initializing = false;
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var tag = (ThemeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        _setTheme(tag switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default });
    }

    private void OnBackdropChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var tag = (BackdropCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "None";
        _setBackdrop(tag);
    }

    private void OnMotionPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var tag = (MotionPresetCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var preset = tag switch
        {
            "Balanced30" => MotionPreset.Balanced30,
            "Lite15" => MotionPreset.Lite15,
            _ => MotionPreset.Smooth60
        };
        FrameRateBudget.SetMotionPreset(preset);
        PerfStatsText.Text = UiPerfMonitor.FormatSummary();
    }

    private void OnPerfHudToggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        FrameRateBudget.SetShowPerfHud(PerfHudToggle.IsOn);
    }

    private void OnNotiToggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _engine.SetNotificationsEnabled(NotiToggle.IsOn);
        SoundToggle.IsOn = _engine.NotificationSettings.Sound;
    }

    private void OnSoundToggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _engine.SetNotificationSound(SoundToggle.IsOn);
    }

    private void OnStartSyncClick(object sender, RoutedEventArgs e)
    {
        _engine.StartPhoneSync();
        Hide();
    }

    private void OnOpenLogClick(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(EngineLog.Shared.LogPath);
        if (!string.IsNullOrEmpty(dir)) _engine.OpenLocalOrWebUrl(dir);
    }

    private void OnSwitchSqlite(object sender, RoutedEventArgs e)
    {
        _engine.SwitchStorageAndRestart(StorageBackend.Sqlite);
        Hide();
    }

    private void OnSwitchIdb(object sender, RoutedEventArgs e)
    {
        _engine.SwitchStorageAndRestart(StorageBackend.IndexedDB);
        Hide();
    }

    private void OnOpenDebugClick(object sender, RoutedEventArgs e)
    {
        _openDebug();
        Hide();
    }

    private void OnLogoutClick(object sender, RoutedEventArgs e)
    {
        _engine.LogOut();
        Hide();
    }
}
