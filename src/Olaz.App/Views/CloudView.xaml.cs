using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.Core.Models;

namespace Olaz.App.Views;

public sealed partial class CloudView : UserControl
{
    private ZaloEngine? _engine;
    private string _currentKind = "";

    public CloudView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => RebuildFilterChips();
    }

    public void Bind(ZaloEngine engine)
    {
        _engine = engine;
        engine.CloudChanged += RefreshHeader;
        RebuildFilterChips();
        RefreshHeader();
    }

    public void Activate()
    {
        _engine?.RefreshCloud();
        RebuildFilterChips();
        _ = LoadItemsAsync();
    }

    private void RebuildFilterChips()
    {
        FilterChipsPanel.Children.Clear();
        foreach (var (tag, label) in new[]
                 {
                     ("", "Tất cả"),
                     ("photo", "Ảnh"),
                     ("video", "Video"),
                     ("file", "Tệp"),
                     ("voice", "Tin nhắn thoại")
                 })
        {
            var active = _currentKind == tag;
            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["TgChipButtonStyle"],
                Background = AvatarPalette.ThemeBrush(this, active ? "TgChipActiveBgBrush" : "TgChipBgBrush"),
                Foreground = AvatarPalette.ThemeBrush(this, active ? "TgChipActiveFgBrush" : "TgChipFgBrush"),
                Content = label
            };
            var k = tag;
            btn.Click += (_, _) =>
            {
                _currentKind = k;
                RebuildFilterChips();
                _ = LoadItemsAsync();
            };
            FilterChipsPanel.Children.Add(btn);
        }
    }

    private void RefreshHeader()
    {
        if (_engine is null) return;
        var cl = _engine.Cloud;
        if (cl.Plan is { } p)
        {
            PlanTitleText.Text = p.Name;
            QuotaText.Text = $"{CloudState.FormatBytes(p.Usage + p.Family)} / {CloudState.FormatBytes(p.Quota)}";
            UsageBar.Value = p.UsageFraction * 100.0;
        }
        else
        {
            PlanTitleText.Text = cl.Loaded ? "Cloud của tôi" : "Đang tải thông tin zCloud…";
            QuotaText.Text = "";
            UsageBar.Value = 0;
        }
        BreakdownText.Text = $"Ảnh: {CloudState.FormatBytes(cl.Media.Photo)} · Video: {CloudState.FormatBytes(cl.Media.Video)} · Tệp: {CloudState.FormatBytes(cl.Media.File)} · Thoại: {CloudState.FormatBytes(cl.Media.Voice)}";
    }

    private async Task LoadItemsAsync()
    {
        if (_engine is null) return;
        CloudItemsStack.Children.Clear();
        CloudItemsStack.Children.Add(new TextBlock
        {
            Text = "Đang tải dữ liệu zCloud…",
            FontSize = 13,
            Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush")
        });

        var items = await _engine.ListCloudItemsAsync(_currentKind);
        CloudItemsStack.Children.Clear();
        if (items.Count == 0)
        {
            CloudItemsStack.Children.Add(new TextBlock
            {
                Text = "Chưa có mục nào trong danh mục này.",
                FontSize = 13,
                Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush")
            });
            return;
        }

        foreach (var item in items)
        {
            var grid = new Grid { Padding = new Thickness(12, 9, 12, 9), ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var glyph = item.Kind switch
            {
                "photo" => "\uEB9F",
                "video" => "\uE714",
                "voice" => "\uE720",
                _ => "\uE7C3"
            };
            grid.Children.Add(new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(19),
                Background = AvatarPalette.ThemeBrush(this, "TgAccentSoftBrush"),
                Child = new FontIcon { Glyph = glyph, FontSize = 16, Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush") }
            });

            var title = string.IsNullOrWhiteSpace(item.Title) ? $"[{item.Kind.ToUpperInvariant()}] {item.ConversationName}" : item.Title;
            var meta = $"{item.ConversationName} · {CloudState.FormatBytes(item.Size)}" + (item.Date.HasValue ? $" · {item.Date.Value.ToLocalTime():dd/MM/yyyy}" : "");

            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            info.Children.Add(new TextBlock { Text = meta, FontSize = 12, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush") });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var dlBtn = new Button
            {
                Style = (Style)Application.Current.Resources["TgGhostIconButtonStyle"],
                Content = new FontIcon { Glyph = "\uE896", FontSize = 15 }
            };
            ToolTipService.SetToolTip(dlBtn, "Tải về và mở");
            var key = item.Id;
            dlBtn.Click += async (_, _) => await _engine.DownloadAndOpenCloudItemAsync(key);
            Grid.SetColumn(dlBtn, 2);
            grid.Children.Add(dlBtn);

            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Colors.Transparent),
                Child = grid
            };
            row.PointerEntered += (_, _) => row.Background = AvatarPalette.ThemeBrush(this, "TgRowHoverBrush");
            row.PointerExited += (_, _) => row.Background = new SolidColorBrush(Colors.Transparent);
            CloudItemsStack.Children.Add(row);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Activate();

    private void OnOpenMyCloudClick(object sender, RoutedEventArgs e)
    {
        var selfId = _engine?.SelfConversationId ?? _engine?.Cloud.SelfId;
        if (!string.IsNullOrEmpty(selfId)) _engine?.OpenConversation(selfId);
        else _engine?.ShowToast("Chưa xác định được hội thoại Cloud của tôi.");
    }
}
