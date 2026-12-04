using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.App.Views;
using Olaz.Core.Models;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Olaz.App;

public sealed partial class MainWindow : Window
{
    private readonly ZaloEngine _engine;
    private Window? _debugWindow;
    private ElementTheme _currentTheme = ElementTheme.Default;
    private string _currentBackdrop = "None";
    private bool _confirmDialogOpen;

    public MainWindow()
    {
        InitializeComponent();

        // Restore saved appearance & FPS budget preferences
        ApplyBackdrop(FrameRateBudget.SavedBackdrop);
        ApplyTheme(FrameRateBudget.SavedTheme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        });
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ConfigureWindowChrome();

        UiPerfMonitor.HudSummaryUpdated += OnPerfHudUpdated;
        FrameRateBudget.Changed += SyncPerfHudVisibility;
        SyncPerfHudVisibility();

        _engine = new ZaloEngine(DispatcherQueue);
        _engine.AttachHostContainer(HeadlessHostPanel);

        SetupView.Bind(_engine);
        LoginView.Bind(_engine);
        MainShellView.Bind(_engine, this);

        LoginView.OpenDebugRequested += ShowDebugRendererWindow;
        MainShellView.OpenSettingsRequested += () => _ = ShowSettingsDialogAsync();
        MainShellView.OpenQuickSwitcherRequested += () => _ = ShowQuickSwitcherAsync();
        MainShellView.ToggleThemeRequested += ToggleLightDarkTheme;

        _engine.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(ZaloEngine.Phase):
                    UpdatePhaseVisibility();
                    break;
                case nameof(ZaloEngine.ClientVersion):
                    TitleVersionBadge.Text = string.IsNullOrEmpty(_engine.ClientVersion) ? "" : $"· Zalo {_engine.ClientVersion}";
                    break;
                case nameof(ZaloEngine.UnreadBadgeCount):
                    var badge = _engine.UnreadBadgeCount;
                    Title = badge > 0 ? $"({(badge > 5 ? "5+" : badge.ToString())}) Velo" : "Velo";
                    TitleBarText.Text = Title;
                    break;
                case nameof(ZaloEngine.ToastMessage):
                    ToastInfoBar.Message = _engine.ToastMessage ?? "";
                    ToastInfoBar.IsOpen = !string.IsNullOrEmpty(_engine.ToastMessage);
                    break;
                case nameof(ZaloEngine.DeleteUndo):
                    if (_engine.DeleteUndo is { } u)
                    {
                        DeleteUndoText.Text = $"{u.Count} tin nhắn đã xóa";
                        TelegramMotion.PopShow(DeleteUndoBar, 150);
                    }
                    else
                    {
                        TelegramMotion.PopHide(DeleteUndoBar, 120);
                    }
                    break;
                case nameof(ZaloEngine.ComposerConfirm):
                    if (_engine.ComposerConfirm is { } confirm && !_confirmDialogOpen)
                        _ = ShowComposerConfirmAsync(confirm);
                    break;
            }
        };

        Closed += (_, _) =>
        {
            UiPerfMonitor.SetHudSampling(false);
            UiPerfMonitor.HudSummaryUpdated -= OnPerfHudUpdated;
            FrameRateBudget.Changed -= SyncPerfHudVisibility;
            _debugWindow?.Close();
            _engine.Dispose();
        };

        UpdatePhaseVisibility();
        _ = _engine.StartAsync();
    }

    private void ConfigureWindowChrome()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            appWindow.Resize(new SizeInt32(1260, 820));
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Resources", "Velo", "Velo.ico");
            if (File.Exists(icoPath)) appWindow.SetIcon(icoPath);
            appWindow.TitleBar.ButtonForegroundColor = Colors.White;
            appWindow.TitleBar.ButtonHoverForegroundColor = Colors.White;
            appWindow.TitleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(32, 255, 255, 255);
            appWindow.TitleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(160, 255, 255, 255);
        }
        catch { }
    }

    private void ApplyBackdrop(string kind)
    {
        _currentBackdrop = kind;
        FrameRateBudget.SetAppearance(backdrop: kind);
        SystemBackdrop = kind switch
        {
            "MicaAlt" => new MicaBackdrop { Kind = MicaKind.BaseAlt },
            "Mica" => new MicaBackdrop { Kind = MicaKind.Base },
            "Acrylic" => new DesktopAcrylicBackdrop(),
            _ => null
        };
    }

    private void ApplyTheme(ElementTheme theme)
    {
        _currentTheme = theme;
        RootGrid.RequestedTheme = theme;
        FrameRateBudget.SetAppearance(theme: theme switch
        {
            ElementTheme.Light => "Light",
            ElementTheme.Dark => "Dark",
            _ => "Default"
        });
    }

    private void SyncPerfHudVisibility()
    {
        var show = FrameRateBudget.ShowPerfHud;
        UiPerfMonitor.SetHudSampling(show);
        DispatcherQueue.TryEnqueue(() =>
        {
            PerfHudPill.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) PerfHudText.Text = UiPerfMonitor.FormatSummary();
        });
    }

    private void OnPerfHudUpdated(string summary)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (PerfHudPill.Visibility == Visibility.Visible)
                PerfHudText.Text = summary;
        });
    }

    private void ToggleLightDarkTheme()
    {
        var isCurrentlyDark = RootGrid.ActualTheme == ElementTheme.Dark;
        ApplyTheme(isCurrentlyDark ? ElementTheme.Light : ElementTheme.Dark);
    }

    private void UpdatePhaseVisibility()
    {
        var wasMainHidden = MainShellView.Visibility != Visibility.Visible;
        SetupView.Visibility = _engine.Phase is EnginePhase.Starting or EnginePhase.Preparing ? Visibility.Visible : Visibility.Collapsed;
        LoginView.Visibility = _engine.Phase == EnginePhase.Login ? Visibility.Visible : Visibility.Collapsed;
        SigningInPanel.Visibility = _engine.Phase == EnginePhase.SigningIn ? Visibility.Visible : Visibility.Collapsed;
        MainShellView.Visibility = _engine.Phase == EnginePhase.Ready ? Visibility.Visible : Visibility.Collapsed;
        if (wasMainHidden && MainShellView.Visibility == Visibility.Visible)
            TelegramMotion.FadeSlideIn(MainShellView, 0f, 8f, 190);
    }

    private void ShowDebugRendererWindow()
    {
        var webView = _engine.MainHost?.WebView;
        if (webView is null)
        {
            _engine.ShowToast("Trình kết xuất Zalo chưa khởi chạy.");
            return;
        }
        if (_debugWindow is not null)
        {
            _debugWindow.Activate();
            return;
        }

        HeadlessHostPanel.Children.Remove(webView);
        webView.Width = double.NaN;
        webView.Height = double.NaN;

        var host = new Grid();
        host.Children.Add(webView);
        var win = new Window { Title = "Velo — Zalo Renderer (Debug)", Content = host };
        win.Closed += (_, _) =>
        {
            host.Children.Remove(webView);
            webView.Width = 1100;
            webView.Height = 720;
            if (!HeadlessHostPanel.Children.Contains(webView))
                HeadlessHostPanel.Children.Add(webView);
            _debugWindow = null;
        };
        _debugWindow = win;
        win.Activate();
    }

    private async Task ShowSettingsDialogAsync()
    {
        if (RootGrid.XamlRoot is null) return;
        var dialog = new SettingsDialog(_engine, _currentTheme, _currentBackdrop, ApplyTheme, ApplyBackdrop, ShowDebugRendererWindow)
        {
            XamlRoot = RootGrid.XamlRoot
        };
        await dialog.ShowAsync();
    }

    private async Task ShowQuickSwitcherAsync()
    {
        if (RootGrid.XamlRoot is null || _engine.Phase != EnginePhase.Ready) return;
        var search = new TextBox { PlaceholderText = "Gõ tên bạn bè, nhóm hoặc phân loại…", CornerRadius = new CornerRadius(10) };
        var list = new ListView { Height = 320, SelectionMode = ListViewSelectionMode.Single };

        void Populate(string q)
        {
            list.Items.Clear();
            var needle = ContactsState.FoldVietnamese(q.Trim());
            foreach (var c in _engine.Conversations
                         .Where(c => string.IsNullOrEmpty(needle) || ContactsState.FoldVietnamese(c.DisplayName).Contains(needle))
                         .Take(30))
            {
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(2, 4, 2, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(AvatarPalette.BuildCircleAvatar(c.Id, c.DisplayName, 32, c.AvatarUrl, _engine.MediaLoader));

                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = c.DisplayName, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                if (!string.IsNullOrEmpty(c.PreviewLine))
                    text.Children.Add(new TextBlock { Text = c.PreviewLine, FontSize = 11.5, Opacity = 0.65, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(text, 1);
                row.Children.Add(text);

                list.Items.Add(new ListViewItem { Content = row, Tag = c.Id, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }

        search.TextChanged += (_, _) => Populate(search.Text ?? "");
        Populate("");

        var dialog = new ContentDialog
        {
            Title = "Chuyển nhanh hội thoại (Ctrl+K)",
            PrimaryButtonText = "Mở",
            CloseButtonText = "Đóng",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
            Content = new StackPanel { Width = 430, Spacing = 10, Children = { search, list } }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
            list.SelectedItem is ListViewItem item && item.Tag is string id)
        {
            _engine.OpenConversation(id);
        }
    }

    private async Task ShowComposerConfirmAsync(ComposerConfirm confirm)
    {
        if (RootGrid.XamlRoot is null) return;
        _confirmDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = confirm.Title,
                Content = confirm.Message,
                PrimaryButtonText = confirm.OkText,
                CloseButtonText = confirm.CancelText,
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            var res = await dialog.ShowAsync();
            _engine.AnswerComposerConfirm(res == ContentDialogResult.Primary);
        }
        finally
        {
            _confirmDialogOpen = false;
        }
    }

    private void OnQuickSwitcherShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = ShowQuickSwitcherAsync();
    }

    private void OnFocusSearchShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_engine.Phase != EnginePhase.Ready) return;
        args.Handled = true;
        MainShellView.FocusSearch();
    }

    private void OnFolderShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_engine.Phase != EnginePhase.Ready) return;
        var index = (int)sender.Key - (int)VirtualKey.Number1;
        if (index >= 0 && index < 9)
        {
            args.Handled = true;
            MainShellView.SelectFolderByIndex(index);
        }
    }

    private void OnTogglePerfHudShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        FrameRateBudget.SetShowPerfHud(!FrameRateBudget.ShowPerfHud);
    }

    private async void OnUndoDeleteClick(object sender, RoutedEventArgs e) => await _engine.UndoDeleteAsync();
    private void OnCommitDeleteClick(object sender, RoutedEventArgs e) => _engine.CommitDeleteUndo();
}
