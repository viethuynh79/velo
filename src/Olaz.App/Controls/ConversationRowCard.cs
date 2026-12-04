using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Olaz.App.Helpers;
using Olaz.Core.Models;
using Olaz.Core.Runtime;
using Windows.UI;

namespace Olaz.App.Controls;

/// <summary>
/// Immutable view snapshot bound to a recycled <see cref="ConversationRowCard"/> inside <see cref="ItemsRepeater"/>.
/// </summary>
public sealed record ConversationRowData(
    ConversationSummary Summary,
    bool IsSelected,
    bool IsPinned,
    bool IsMuted,
    bool IsSelf,
    bool IsMarkedUnread,
    ConversationLabel? Label,
    bool IsLastPinned = false);

/// <summary>
/// Pooled, zero-allocation-on-scroll Telegram conversation row for WinUI 3 <see cref="ItemsRepeater"/>.
/// Features flush title/preview alignment, pinned-section hairline divider, zero brush allocations on bind,
/// frame-0 cached avatar rendering, tactile GPU press feedback, and implicit GPU offset glide on pin reorder.
/// </summary>
public sealed class ConversationRowCard : Grid
{
    private readonly Border _cardSurface;
    private readonly Border _avatarCircle;
    private readonly TextBlock _avatarInitials;
    private readonly FontIcon _avatarCloudIcon;
    private readonly Ellipse _avatarPhoto;
    private readonly ImageBrush _avatarPhotoBrush;
    private readonly FontIcon _groupIcon;
    private readonly TextBlock _titleText;
    private readonly FontIcon _muteIcon;
    private readonly TextBlock _checkText;
    private readonly TextBlock _timeText;
    private readonly Grid _bottomRow;
    private readonly Border _labelBadge;
    private readonly TextBlock _labelText;
    private readonly TextBlock _fromMeText;
    private readonly TextBlock _previewText;
    private readonly FontIcon _pinIcon;
    private readonly Border _unreadBadge;
    private readonly TextBlock _unreadText;
    private readonly Border _pinnedDivider;

    private static readonly SolidColorBrush WhiteBrush = new(Colors.White);
    private static readonly SolidColorBrush WhiteSubBrush = new(Color.FromArgb(220, 255, 255, 255));
    private static readonly SolidColorBrush WhiteTagBgBrush = new(Color.FromArgb(55, 255, 255, 255));
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush SelfCloudBlueBrush = new(Color.FromArgb(255, 51, 144, 236));

    private string? _boundAvatarUrl;
    private bool _isHovered;

    public ConversationRowData? BoundData { get; private set; }
    public Action<string>? OnSelect { get; set; }
    public Action<ConversationSummary, FrameworkElement, Windows.Foundation.Point>? OnContextMenuRequested { get; set; }

    public ConversationRowCard()
    {
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(62) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Background = TransparentBrush;

        var row = new Grid { ColumnSpacing = 11, Padding = new Thickness(10, 0, 10, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 46px circular avatar container (created once, updated in-place!)
        var avGrid = new Grid { Width = 46, Height = 46, VerticalAlignment = VerticalAlignment.Center };
        _avatarInitials = new TextBlock
        {
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = WhiteBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _avatarCloudIcon = new FontIcon
        {
            Glyph = "\uE8A4",
            FontSize = 20,
            Foreground = WhiteBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var avInner = new Grid();
        avInner.Children.Add(_avatarInitials);
        avInner.Children.Add(_avatarCloudIcon);
        _avatarCircle = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            Child = avInner
        };
        _avatarPhotoBrush = new ImageBrush { Stretch = Stretch.UniformToFill };
        _avatarPhoto = new Ellipse
        {
            Width = 46,
            Height = 46,
            Fill = _avatarPhotoBrush,
            Visibility = Visibility.Collapsed
        };
        avGrid.Children.Add(_avatarCircle);
        avGrid.Children.Add(_avatarPhoto);
        row.Children.Add(avGrid);

        // Right 2-row content stack
        var right = new Grid { RowSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: [Group] Title [Mute] ---- [✓✓] Time
        var topRow = new Grid { ColumnSpacing = 6 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _groupIcon = new FontIcon
        {
            Glyph = "\uE902",
            FontSize = 12,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _titleText = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        _muteIcon = new FontIcon
        {
            Glyph = "\uE74F",
            FontSize = 11,
            Opacity = 0.72,
            Margin = new Thickness(5, 1, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(_groupIcon, 0);
        Grid.SetColumn(_titleText, 1);
        Grid.SetColumn(_muteIcon, 2);
        titleGrid.Children.Add(_groupIcon);
        titleGrid.Children.Add(_titleText);
        titleGrid.Children.Add(_muteIcon);
        topRow.Children.Add(titleGrid);

        var timeStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        _checkText = new TextBlock { Text = "✓✓", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _timeText = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        timeStack.Children.Add(_checkText);
        timeStack.Children.Add(_timeText);
        Grid.SetColumn(timeStack, 1);
        topRow.Children.Add(timeStack);
        right.Children.Add(topRow);

        // Row 1: [Label] [Bạn:] Preview ---- [Pin] [Unread]
        // ColumnSpacing = 0 + explicit Margin on prefix elements guarantees 0px phantom indent when collapsed!
        _bottomRow = new Grid { ColumnSpacing = 6 };
        _bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var previewGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _labelText = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold };
        _labelBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 0.5, 5, 1),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _labelText
        };
        _fromMeText = new TextBlock
        {
            Text = "Bạn:",
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _previewText = new TextBlock
        {
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(_labelBadge, 0);
        Grid.SetColumn(_fromMeText, 1);
        Grid.SetColumn(_previewText, 2);
        previewGrid.Children.Add(_labelBadge);
        previewGrid.Children.Add(_fromMeText);
        previewGrid.Children.Add(_previewText);
        _bottomRow.Children.Add(previewGrid);

        var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        _pinIcon = new FontIcon
        {
            Glyph = "\uE718",
            FontSize = 11.5,
            Opacity = 0.78,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _unreadText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _unreadBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            MinWidth = 20,
            Height = 20,
            Padding = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _unreadText
        };
        rightMeta.Children.Add(_pinIcon);
        rightMeta.Children.Add(_unreadBadge);
        Grid.SetColumn(rightMeta, 1);
        _bottomRow.Children.Add(rightMeta);

        Grid.SetRow(_bottomRow, 1);
        right.Children.Add(_bottomRow);
        Grid.SetColumn(right, 1);
        row.Children.Add(right);

        _cardSurface = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = TransparentBrush,
            Child = row
        };
        Children.Add(_cardSurface);

        // Subtle Telegram pinned-section separator line shown only beneath the last pinned conversation
        _pinnedDivider = new Border
        {
            Height = 1,
            Margin = new Thickness(66, 4, 12, 3),
            Opacity = 0.75,
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(_pinnedDivider, 1);
        Children.Add(_pinnedDivider);

        PointerEntered += (_, _) => { _isHovered = true; ApplyRowBackground(); };
        PointerExited += (_, _) => { _isHovered = false; ApplyRowBackground(); TelegramMotion.PressScale(_cardSurface, false); };
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                TelegramMotion.PressScale(_cardSurface, true, 0.985f);
        };
        PointerReleased += (_, _) => TelegramMotion.PressScale(_cardSurface, false);
        PointerCanceled += (_, _) => TelegramMotion.PressScale(_cardSurface, false);
        PointerCaptureLost += (_, _) => TelegramMotion.PressScale(_cardSurface, false);

        Tapped += (_, _) =>
        {
            if (BoundData is { } d) OnSelect?.Invoke(d.Summary.Id);
        };
        RightTapped += (_, e) =>
        {
            if (BoundData is { } d)
            {
                e.Handled = true;
                OnContextMenuRequested?.Invoke(d.Summary, _cardSurface, e.GetPosition(_cardSurface));
            }
        };
    }

    public void Bind(ConversationRowData data, MediaLoader? mediaLoader)
    {
        BoundData = data;
        var conv = data.Summary;
        var sel = data.IsSelected;

        TelegramMotion.EnableImplicitOffset(this, 185);

        var primaryFg = sel ? WhiteBrush : AvatarPalette.ThemeBrush(this, "TgPrimaryTextBrush");
        var secondaryFg = sel ? WhiteSubBrush : AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush");
        var accentFg = sel ? WhiteBrush : AvatarPalette.ThemeBrush(this, "TgAccentBrush");

        // Avatar
        var displayName = data.IsSelf ? "Cloud của tôi" : conv.DisplayName;
        if (data.IsSelf)
        {
            _avatarCircle.Background = SelfCloudBlueBrush;
            _avatarInitials.Visibility = Visibility.Collapsed;
            _avatarCloudIcon.Visibility = Visibility.Visible;
            _avatarPhoto.Visibility = Visibility.Collapsed;
            _boundAvatarUrl = null;
        }
        else
        {
            _avatarCircle.Background = AvatarPalette.AvatarBrush(conv.Id);
            _avatarCloudIcon.Visibility = Visibility.Collapsed;
            _avatarInitials.Visibility = Visibility.Visible;
            _avatarInitials.Text = AvatarPalette.Initials(displayName);

            var url = conv.AvatarUrl;
            if (_boundAvatarUrl != url)
            {
                _boundAvatarUrl = url;
                if (string.IsNullOrEmpty(url))
                {
                    _avatarPhoto.Visibility = Visibility.Collapsed;
                }
                else
                {
                    var cached = ImageCacheHelper.TryGetCached(url, 70);
                    if (cached is not null)
                    {
                        _avatarPhotoBrush.ImageSource = cached;
                        _avatarPhoto.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        _avatarPhoto.Visibility = Visibility.Collapsed;
                        _ = LoadAvatarAsync(url, mediaLoader);
                    }
                }
            }
        }

        // Row 0
        _groupIcon.Visibility = conv.IsGroup ? Visibility.Visible : Visibility.Collapsed;
        _groupIcon.Foreground = secondaryFg;
        _titleText.Text = displayName;
        _titleText.Foreground = primaryFg;
        _muteIcon.Visibility = data.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        _muteIcon.Foreground = secondaryFg;

        var fromMe = conv.Preview?.FromMe == true;
        _checkText.Visibility = fromMe ? Visibility.Visible : Visibility.Collapsed;
        _checkText.Foreground = sel ? WhiteBrush : AvatarPalette.ThemeBrush(this, "TgOutMetaBrush");
        _timeText.Text = conv.TimeLabel;
        _timeText.Foreground = secondaryFg;

        // Row 1
        if (data.Label is { } lbl)
        {
            var c = AvatarPalette.ParseHexColor(lbl.ColorHex, Color.FromArgb(255, 51, 144, 236));
            _labelBadge.Visibility = Visibility.Visible;
            _labelBadge.Background = sel ? WhiteTagBgBrush : AvatarPalette.CachedBrush(Color.FromArgb(34, c.R, c.G, c.B));
            _labelText.Text = lbl.Name;
            _labelText.Foreground = sel ? WhiteBrush : AvatarPalette.CachedBrush(c);
        }
        else
        {
            _labelBadge.Visibility = Visibility.Collapsed;
        }

        _fromMeText.Visibility = fromMe ? Visibility.Visible : Visibility.Collapsed;
        _fromMeText.Foreground = accentFg;

        var previewStr = (conv.Preview?.Text ?? "").Trim();
        var hasUnread = conv.Unread > 0 || data.IsMarkedUnread;
        _previewText.Text = previewStr;
        _previewText.Foreground = secondaryFg;
        _previewText.FontWeight = hasUnread && !sel ? FontWeights.Medium : FontWeights.Normal;

        // Keep pin icon clearly visible on pinned chats (even alongside unread badges, like Telegram Desktop)
        _pinIcon.Visibility = data.IsPinned ? Visibility.Visible : Visibility.Collapsed;
        _pinIcon.Foreground = sel ? WhiteSubBrush : AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush");

        if (hasUnread)
        {
            _unreadBadge.Visibility = Visibility.Visible;
            _unreadBadge.Background = sel
                ? WhiteBrush
                : AvatarPalette.ThemeBrush(this, data.IsMuted ? "TgMutedBadgeBrush" : "TgUnreadBadgeBrush");
            _unreadText.Text = conv.Unread > 0 ? conv.UnreadBadge : " ";
            _unreadText.Foreground = sel ? AvatarPalette.ThemeBrush(this, "TgRowSelectedBrush") : WhiteBrush;
        }
        else
        {
            _unreadBadge.Visibility = Visibility.Collapsed;
        }

        var hasBottomContent = data.Label is not null || fromMe || !string.IsNullOrEmpty(previewStr) || data.IsPinned || hasUnread;
        _bottomRow.Visibility = hasBottomContent ? Visibility.Visible : Visibility.Collapsed;

        // Hairline divider separating pinned block from regular conversations
        _pinnedDivider.Visibility = data.IsLastPinned ? Visibility.Visible : Visibility.Collapsed;
        if (data.IsLastPinned)
            _pinnedDivider.Background = AvatarPalette.ThemeBrush(this, "TgDividerBrush");

        ApplyRowBackground();
    }

    public void ApplyRowBackground()
    {
        if (BoundData is null) { _cardSurface.Background = TransparentBrush; return; }
        if (BoundData.IsSelected)
            _cardSurface.Background = AvatarPalette.ThemeBrush(this, "TgRowSelectedBrush");
        else if (_isHovered)
            _cardSurface.Background = AvatarPalette.ThemeBrush(this, "TgRowHoverBrush");
        else if (BoundData.IsPinned)
            _cardSurface.Background = AvatarPalette.ThemeBrush(this, "TgRowPinnedBgBrush");
        else
            _cardSurface.Background = TransparentBrush;
    }

    private async Task LoadAvatarAsync(string url, MediaLoader? loader)
    {
        var src = await ImageCacheHelper.LoadUrlAsync(url, loader, 70);
        if (src is null || _boundAvatarUrl != url) return;
        _avatarPhotoBrush.ImageSource = src;
        _avatarPhoto.Visibility = Visibility.Visible;
    }
}

/// <summary>
/// Pools <see cref="ConversationRowCard"/> elements for <see cref="ItemsRepeater"/>.
/// </summary>
public sealed class ConversationRowElementFactory : IElementFactory
{
    private readonly Stack<ConversationRowCard> _pool = new();

    public UIElement GetElement(ElementFactoryGetArgs args) =>
        _pool.Count > 0 ? _pool.Pop() : new ConversationRowCard();

    public void RecycleElement(ElementFactoryRecycleArgs args)
    {
        if (args.Element is ConversationRowCard card)
            _pool.Push(card);
    }
}
