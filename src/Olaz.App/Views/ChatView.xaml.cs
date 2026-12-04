using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.Core.Models;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;

namespace Olaz.App.Views;

public sealed partial class ChatView : UserControl
{
    private sealed record TimelineEntry(
        string Key,
        DateOnly? DateDivider,
        ChatMessage? Message,
        bool IsGroup,
        bool IsFirstInGroup,
        bool IsLastInGroup,
        bool IsDark);

    private ZaloEngine? _engine;
    private Window? _hostWindow;
    private ChatMessage? _replyingTo;
    private readonly List<MessageMention> _pendingMentions = [];
    private ObservableCollection<TimelineEntry> _timeline = [];
    private ScrollViewer? _timelineScroller;
    private FrameThrottler? _scrollFabThrottler;
    private string _sharedKind = "images";
    private string? _lastRenderedConvId;
    private int _lastRenderedCount;
    private string _baseSubtitle = "";
    private bool _fabShown;
    private string? _animateNewMessageKey;
    private double _bubbleMaxWidth = 500;

    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush WhiteBrush = new(Colors.White);
    private static readonly SolidColorBrush MediaOverlayBg = new(Color.FromArgb(148, 0, 0, 0));

    private static readonly (string Emoji, string Label)[] QuickReactions =
    [
        ("❤️", "Yêu thích"),
        ("👍", "Thích"),
        ("😆", "Haha"),
        ("😮", "Ngạc nhiên"),
        ("😢", "Buồn"),
        ("😡", "Phẫn nộ")
    ];

    public ChatView()
    {
        InitializeComponent();
        MessagesList.ItemsSource = _timeline;

        ActualThemeChanged += (_, _) =>
        {
            RebuildSharedTabs();
            if (!string.IsNullOrEmpty(_engine?.OpenConversationId))
                SyncTimeline(forceScrollBottom: false, animateConversationSwitch: false);
        };
    }

    private void OnMessagesListLoaded(object sender, RoutedEventArgs e)
    {
        AttachTimelineScroller();
    }

    private ScrollViewer? AttachTimelineScroller()
    {
        if (_timelineScroller is not null) return _timelineScroller;
        _timelineScroller = FindDescendant<ScrollViewer>(MessagesList);
        if (_timelineScroller is not null)
            _timelineScroller.ViewChanged += OnMessagesViewChanged;
        return _timelineScroller;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    public void ApplyResponsiveWidth(double windowWidth)
    {
        _bubbleMaxWidth = windowWidth < 900 ? 380 : windowWidth < 1200 ? 460 : 540;
        if (windowWidth < 940 && InspectorPane.Visibility == Visibility.Visible)
        {
            InspectorToggle.IsChecked = false;
            TelegramMotion.SlideOutToRight(InspectorPane, () => InspectorColumn.Width = new GridLength(0));
        }
    }

    public void Bind(ZaloEngine engine, Window hostWindow)
    {
        _engine = engine;
        _hostWindow = hostWindow;
        _scrollFabThrottler = new FrameThrottler(DispatcherQueue, () => FrameRateBudget.ScrollObserveMs, UpdateFabFromScroll);

        engine.ConversationExtrasChanged += RefreshHeaderLabel;
        engine.NotificationsChanged += RefreshHeaderMuteIcon;

        engine.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(ZaloEngine.OpenConversationId):
                    _replyingTo = null;
                    _pendingMentions.Clear();
                    UpdateReplyBanner();
                    RefreshHeader();
                    if (InspectorPane.Visibility == Visibility.Visible) _ = LoadSharedMediaAsync();
                    break;
                case nameof(ZaloEngine.TypingIndicator):
                    UpdateTypingSubtitle();
                    break;
                case nameof(ZaloEngine.CurrentChatHasMore):
                    LoadOlderBtn.Visibility = engine.CurrentChatHasMore ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case nameof(ZaloEngine.CurrentPins):
                    RefreshPinsBar();
                    break;
            }
        };

        // Single batched notification per update (replaces O(N^2) CollectionChanged storm!)
        engine.CurrentMessagesChanged += (convId, isSwitch) =>
        {
            if (string.IsNullOrEmpty(convId))
            {
                _timeline.Clear();
                return;
            }
            if (convId != engine.OpenConversationId) return;

            var scroller = AttachTimelineScroller();
            var wasNearBottom = scroller is null || (scroller.ScrollableHeight - scroller.VerticalOffset) < 160;
            var newArrival = !isSwitch && _lastRenderedConvId == convId && engine.CurrentMessages.Count > _lastRenderedCount;
            if (newArrival && engine.CurrentMessages.Count > 0)
                _animateNewMessageKey = "m:" + engine.CurrentMessages[^1].Id;
            else
                _animateNewMessageKey = null;

            SyncTimeline(forceScrollBottom: isSwitch || (newArrival && wasNearBottom), animateConversationSwitch: isSwitch);
        };

        RebuildSharedTabs();
        UpdateSendButtonAccent();
    }

    private void RefreshHeader()
    {
        if (_engine is null) return;
        var id = _engine.OpenConversationId;
        if (string.IsNullOrEmpty(id))
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            ActiveChatGrid.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ActiveChatGrid.Visibility = Visibility.Visible;

        var conv = _engine.Conversations.FirstOrDefault(c => c.Id == id);
        var isSelf = !string.IsNullOrEmpty(_engine.SelfConversationId) && id == _engine.SelfConversationId;
        var title = isSelf ? "Cloud của tôi" : (conv?.DisplayName ?? "Cuộc trò chuyện");
        _baseSubtitle = isSelf
            ? "Tin nhắn đã lưu & tệp cá nhân"
            : (conv is { IsGroup: true } ? $"{conv.Members} thành viên" : "Trò chuyện cá nhân");

        HeaderTitle.Text = title;
        InspectorTitle.Text = title;
        InspectorSub.Text = _baseSubtitle;
        UpdateTypingSubtitle();

        HeaderAvatarHost.Children.Clear();
        HeaderAvatarHost.Children.Add(AvatarPalette.BuildCircleAvatar(id, title, 38, conv?.AvatarUrl, _engine.MediaLoader, isSelfCloud: isSelf));

        InspectorAvatarHost.Children.Clear();
        InspectorAvatarHost.Children.Add(AvatarPalette.BuildCircleAvatar(id, title, 52, conv?.AvatarUrl, _engine.MediaLoader, isSelfCloud: isSelf));

        RefreshHeaderLabel();
        RefreshHeaderMuteIcon();
        RefreshPinsBar();
    }

    private void UpdateTypingSubtitle()
    {
        if (_engine is null) return;
        if (!string.IsNullOrEmpty(_engine.TypingIndicator))
        {
            HeaderSubtitle.Text = _engine.TypingIndicator;
            HeaderSubtitle.Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush");
        }
        else
        {
            HeaderSubtitle.Text = _baseSubtitle;
            HeaderSubtitle.Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush");
        }
    }

    private void RefreshHeaderMuteIcon()
    {
        if (_engine?.OpenConversationId is not string id) return;
        var muted = _engine.NotificationSettings.IsMuted(id);
        HeaderMuteIcon.Glyph = muted ? "\uE74F" : "\uEA8F";
    }

    private void RefreshHeaderLabel()
    {
        if (_engine?.OpenConversationId is not string id) return;
        var lbl = _engine.ConversationExtras.LabelOf(id);
        if (lbl is not null)
        {
            var col = AvatarPalette.ParseHexColor(lbl.ColorHex, Color.FromArgb(255, 51, 144, 236));
            HeaderLabelBadge.Background = new SolidColorBrush(Color.FromArgb(34, col.R, col.G, col.B));
            HeaderLabelText.Text = lbl.Name;
            HeaderLabelText.Foreground = new SolidColorBrush(col);
            HeaderLabelBadge.Visibility = Visibility.Visible;
        }
        else
        {
            HeaderLabelBadge.Visibility = Visibility.Collapsed;
        }

        HeaderLabelFlyout.Items.Clear();
        var none = new MenuFlyoutItem { Text = "Bỏ phân loại" };
        none.Click += (_, _) => _engine.SetConversationLabel(id, null);
        HeaderLabelFlyout.Items.Add(none);
        if (_engine.ConversationExtras.Labels.Count > 0)
        {
            HeaderLabelFlyout.Items.Add(new MenuFlyoutSeparator());
            foreach (var l in _engine.ConversationExtras.Labels)
            {
                var item = new ToggleMenuFlyoutItem { Text = l.Name, IsChecked = lbl?.Id == l.Id };
                var lid = l.Id;
                item.Click += (_, _) => _engine.SetConversationLabel(id, lid);
                HeaderLabelFlyout.Items.Add(item);
            }
        }
    }

    private void RefreshPinsBar()
    {
        if (_engine is null || _engine.CurrentPins.Items.Count == 0)
        {
            PinnedBar.Visibility = Visibility.Collapsed;
            return;
        }
        var wasHidden = PinnedBar.Visibility != Visibility.Visible;
        var top = _engine.CurrentPins.Items[0];
        var countSuffix = _engine.CurrentPins.Items.Count > 1 ? $" · {_engine.CurrentPins.Items.Count} mục" : "";
        PinHeaderText.Text = $"{top.KindLabel} đã ghim{countSuffix}";
        PinTitleText.Text = string.IsNullOrEmpty(top.Sender) ? top.Title : $"{top.Sender}: {top.Title}";
        UnpinTopBtn.Visibility = _engine.CurrentPins.CanPin ? Visibility.Visible : Visibility.Collapsed;
        PinnedBar.Visibility = Visibility.Visible;
        if (wasHidden) TelegramMotion.FadeSlideIn(PinnedBar, 0f, -6f, 140);
    }

    // ---- Virtualized Incremental Telegram Timeline ----

    private void SyncTimeline(bool forceScrollBottom, bool animateConversationSwitch)
    {
        if (_engine is null) return;
        var perfStart = Stopwatch.GetTimestamp();
        var convId = _engine.OpenConversationId;
        if (string.IsNullOrEmpty(convId)) return;

        var conv = _engine.Conversations.FirstOrDefault(c => c.Id == convId);
        var isGroup = conv?.IsGroup == true;
        var isDark = ActualTheme == ElementTheme.Dark;
        var switchingConv = _lastRenderedConvId != convId;

        _lastRenderedConvId = convId;
        _lastRenderedCount = _engine.CurrentMessages.Count;
        LoadOlderBtn.Visibility = _engine.CurrentChatHasMore ? Visibility.Visible : Visibility.Collapsed;

        var msgs = _engine.CurrentMessages;
        var next = new List<TimelineEntry>(msgs.Count + 8);
        DateOnly? lastDay = null;

        for (var i = 0; i < msgs.Count; i++)
        {
            var msg = msgs[i];
            var day = DateOnly.FromDateTime(msg.Date.ToLocalTime().DateTime);
            if (lastDay != day)
            {
                lastDay = day;
                next.Add(new TimelineEntry("d:" + day.ToString("yyyyMMdd"), day, null, false, true, true, isDark));
            }

            if (msg.IsStandalone)
            {
                next.Add(new TimelineEntry("m:" + msg.Id, null, msg, isGroup, true, true, isDark));
                continue;
            }

            var prev = i > 0 ? msgs[i - 1] : null;
            var nextMsg = i + 1 < msgs.Count ? msgs[i + 1] : null;

            bool SameGroup(ChatMessage? other)
            {
                if (other is null || other.IsStandalone) return false;
                if (other.IsMine != msg.IsMine) return false;
                if (!msg.IsMine && !string.Equals(other.SenderId, msg.SenderId, StringComparison.Ordinal)) return false;
                if (DateOnly.FromDateTime(other.Date.ToLocalTime().DateTime) != day) return false;
                return Math.Abs((msg.Date - other.Date).TotalMinutes) <= 5.0;
            }

            next.Add(new TimelineEntry("m:" + msg.Id, null, msg, isGroup, !SameGroup(prev), !SameGroup(nextMsg), isDark));
        }

        if (switchingConv)
        {
            // Single atomic ItemsSource swap = 1 layout pass instead of N+1 CollectionChanged notifications!
            _timeline = new ObservableCollection<TimelineEntry>(next);
            MessagesList.ItemsSource = _timeline;
        }
        else
        {
            // Same conversation: incremental in-place diff so existing bubbles stay untouched!
            for (var i = 0; i < next.Count; i++)
            {
                var desired = next[i];
                if (i < _timeline.Count)
                {
                    if (_timeline[i] != desired)
                        _timeline[i] = desired;
                }
                else
                {
                    _timeline.Add(desired);
                }
            }
            while (_timeline.Count > next.Count)
                _timeline.RemoveAt(_timeline.Count - 1);
        }

        UiPerfMonitor.RecordTimelineSync(perfStart, next.Count);

        if (animateConversationSwitch)
            TelegramMotion.FadeSlideIn(TimelineHost, offsetX: 10f, offsetY: 0f, durationMs: 155);

        if (forceScrollBottom && _timeline.Count > 0)
        {
            var lastItem = _timeline[^1];
            DispatcherQueue.TryEnqueue(() =>
            {
                MessagesList.ScrollIntoView(lastItem, ScrollIntoViewAlignment.Leading);
                var scroller = AttachTimelineScroller();
                if (scroller is not null)
                {
                    scroller.UpdateLayout();
                    scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: switchingConv);
                }
                HideFab();
            });
        }
    }

    private void OnMessageContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        args.Handled = true;
        if (args.ItemContainer is not ListViewItem container) return;

        if (args.InRecycleQueue)
        {
            container.Content = null;
            container.Tag = null;
            return;
        }

        if (args.Item is not TimelineEntry entry) return;
        if (ReferenceEquals(container.Tag, entry) && container.Content is not null) return;

        container.Tag = entry;

        FrameworkElement built;
        if (entry.DateDivider is { } day)
            built = BuildDateSeparator(day);
        else if (entry.Message is { IsStandalone: true } standalone)
            built = BuildStandalonePill(standalone);
        else if (entry.Message is { } msg)
            built = BuildMessageElement(msg, entry.IsGroup, entry.IsFirstInGroup, entry.IsLastInGroup, entry.IsDark);
        else
            return;

        container.Content = built;

        // Directional Telegram pop-in animation for newly arriving / sent messages!
        if (_animateNewMessageKey == entry.Key)
        {
            _animateNewMessageKey = null;
            if (entry.Message is { } arrived)
                TelegramMotion.BubblePopIn(built, arrived.IsMine);
            else
                TelegramMotion.FadeSlideIn(built, offsetX: 0f, offsetY: 10f, durationMs: 165);
        }
    }

    private FrameworkElement BuildDateSeparator(DateOnly day)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var label = day == today
            ? "Hôm nay"
            : day == today.AddDays(-1)
                ? "Hôm qua"
                : day.ToString("dd 'tháng' M, yyyy");

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 8),
            Padding = new Thickness(12, 3.5, 12, 4),
            CornerRadius = new CornerRadius(12),
            Background = AvatarPalette.ThemeBrush(this, "TgDatePillBgBrush"),
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = AvatarPalette.ThemeBrush(this, "TgDatePillFgBrush")
            }
        };
    }

    private FrameworkElement BuildStandalonePill(ChatMessage msg) => new Border
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        MaxWidth = 500,
        Margin = new Thickness(0, 6, 0, 6),
        Padding = new Thickness(12, 4, 12, 4.5),
        CornerRadius = new CornerRadius(12),
        Background = AvatarPalette.ThemeBrush(this, "TgDatePillBgBrush"),
        Child = new TextBlock
        {
            Text = msg.Text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = AvatarPalette.ThemeBrush(this, "TgDatePillFgBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        }
    };

    private FrameworkElement BuildMessageElement(ChatMessage msg, bool isGroup, bool isFirstInGroup, bool isLastInGroup, bool isDark)
    {
        var isMine = msg.IsMine;
        var topGap = isFirstInGroup ? 8 : 2;
        var bottomGap = isLastInGroup ? 3 : 1;

        var outerRow = new Grid
        {
            Margin = new Thickness(0, topGap, 0, bottomGap),
            Background = TransparentBrush
        };

        var alignStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            HorizontalAlignment = isMine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        if (!isMine && isGroup)
        {
            if (isLastInGroup)
            {
                var av = AvatarPalette.BuildCircleAvatar(
                    msg.SenderId,
                    string.IsNullOrEmpty(msg.SenderName) ? "?" : msg.SenderName,
                    size: 32,
                    avatarUrl: msg.SenderAvatarUrl,
                    mediaLoader: _engine?.MediaLoader);
                av.VerticalAlignment = VerticalAlignment.Bottom;
                alignStack.Children.Add(av);
            }
            else
            {
                alignStack.Children.Add(new Border { Width = 32, Height = 1 });
            }
        }

        var bubbleColumn = new StackPanel { MaxWidth = _bubbleMaxWidth, Spacing = 3 };

        var isSticker = msg.KindType == MessageKindType.Sticker;
        var isVisualMediaOnly = msg.KindType is MessageKindType.Photo or MessageKindType.Gif or MessageKindType.Video
                                && (string.IsNullOrEmpty(msg.Text) || msg.Text.StartsWith('['));

        var bubbleBg = AvatarPalette.ThemeBrush(this, isMine ? "TgOutBubbleBrush" : "TgInBubbleBrush");
        var bubbleFg = AvatarPalette.ThemeBrush(this, isMine ? "TgOutBubbleFgBrush" : "TgInBubbleFgBrush");
        var metaFg = AvatarPalette.ThemeBrush(this, isMine ? "TgOutMetaBrush" : "TgInMetaBrush");

        var bubbleContent = new StackPanel { Spacing = 4 };

        if (!isMine && isGroup && isFirstInGroup && !isSticker && !string.IsNullOrEmpty(msg.SenderName))
        {
            bubbleContent.Children.Add(new TextBlock
            {
                Text = msg.SenderName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = AvatarPalette.SenderNameBrush(msg.SenderId, isDark),
                Margin = isVisualMediaOnly ? new Thickness(10, 6, 10, 2) : new Thickness(0, 0, 0, 1)
            });
        }

        if (msg.Quote is { } quote)
        {
            var qBarColor = AvatarPalette.ThemeBrush(this, isMine ? "TgQuoteOutBarBrush" : "TgAccentBrush");
            var qBg = AvatarPalette.ThemeBrush(this, isMine ? "TgQuoteOutBgBrush" : "TgQuoteBgBrush");
            var qGrid = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 5, 10, 5) };
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.5) });
            qGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            qGrid.Children.Add(new Border { Background = qBarColor, CornerRadius = new CornerRadius(1.5) });
            var qText = new StackPanel { Spacing = 1 };
            qText.Children.Add(new TextBlock { Text = quote.SenderName, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = qBarColor, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
            qText.Children.Add(new TextBlock { Text = quote.Text, FontSize = 11.5, Foreground = bubbleFg, Opacity = 0.82, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(qText, 1);
            qGrid.Children.Add(qText);
            bubbleContent.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = qBg,
                Margin = isVisualMediaOnly ? new Thickness(6, 4, 6, 2) : new Thickness(0, 0, 0, 2),
                Child = qGrid
            });
        }

        var metaText = BuildCompactMeta(msg);
        bubbleContent.Children.Add(BuildMessageBody(msg, bubbleFg, metaText, isVisualMediaOnly, outerRow));

        if (!isVisualMediaOnly)
        {
            var metaBlock = new TextBlock
            {
                Text = metaText,
                FontSize = 10.5,
                Foreground = isSticker
                    ? AvatarPalette.ThemeBrush(this, "TgDatePillFgBrush")
                    : (msg.Status == MessageStatus.Failed ? AvatarPalette.ThemeBrush(this, "TgDangerBrush") : metaFg),
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(8, -1, 0, 0)
            };

            if (isSticker)
            {
                bubbleContent.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Padding = new Thickness(7, 1.5, 7, 2),
                    CornerRadius = new CornerRadius(9),
                    Background = AvatarPalette.ThemeBrush(this, "TgDatePillBgBrush"),
                    Child = metaBlock
                });
            }
            else
            {
                bubbleContent.Children.Add(metaBlock);
            }
        }

        var radius = ComputeTelegramBubbleRadius(isMine, isFirstInGroup, isLastInGroup);
        var pad = isSticker
            ? new Thickness(2)
            : (isVisualMediaOnly ? new Thickness(3) : new Thickness(11, 7, 11, 6));

        var bubble = new Border
        {
            Padding = pad,
            CornerRadius = radius,
            Background = isSticker ? TransparentBrush : bubbleBg,
            BorderBrush = isSticker ? null : AvatarPalette.ThemeBrush(this, "TgBubbleBorderBrush"),
            BorderThickness = isSticker ? new Thickness(0) : new Thickness(0.75),
            Child = bubbleContent
        };

        // Lazy context menu on right-click (also handles ContextRequested for keyboard Menu key & bubbles)
        bubble.RightTapped += (_, e) =>
        {
            e.Handled = true;
            BuildMessageContextFlyout(msg, outerRow).ShowAt(bubble, e.GetPosition(bubble));
        };
        bubble.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.TryGetPosition(bubble, out var pt))
                BuildMessageContextFlyout(msg, outerRow).ShowAt(bubble, pt);
            else
                BuildMessageContextFlyout(msg, outerRow).ShowAt(bubble);
        };

        bubble.DoubleTapped += (_, _) =>
        {
            _replyingTo = msg;
            UpdateReplyBanner();
            ComposerInput.Focus(FocusState.Programmatic);
        };

        bubbleColumn.Children.Add(bubble);

        if (msg.Reactions.Count > 0)
        {
            var rxPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = isMine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Margin = new Thickness(2, 1, 2, 0)
            };
            foreach (var r in msg.Reactions)
            {
                var chipBg = AvatarPalette.ThemeBrush(this, r.IncludesMe ? "TgReactionMineBgBrush" : "TgReactionBgBrush");
                var btn = new Button
                {
                    Content = r.Display,
                    FontSize = 11.5,
                    Padding = new Thickness(8, 2, 8, 2),
                    MinHeight = 22,
                    CornerRadius = new CornerRadius(11),
                    BorderThickness = new Thickness(0),
                    Background = chipBg
                };
                var emoji = r.Emoji;
                btn.Click += (_, _) =>
                {
                    TelegramMotion.PulseTap(btn, 0.88f);
                    _engine?.ReactToMessage(msg.ConversationId, msg.Id, emoji);
                };
                rxPanel.Children.Add(btn);
            }
            bubbleColumn.Children.Add(rxPanel);
        }

        alignStack.Children.Add(bubbleColumn);

        // Lazy Hover Quick-Action Pill: created ONLY when pointer enters this message (0 elements while scrolling!)
        Border? lazyHoverPill = null;
        outerRow.PointerEntered += (_, _) =>
        {
            if (lazyHoverPill is null)
            {
                lazyHoverPill = BuildHoverActionPill(msg, outerRow);
                lazyHoverPill.Opacity = 0;
                lazyHoverPill.VerticalAlignment = VerticalAlignment.Center;
                if (isMine) alignStack.Children.Insert(0, lazyHoverPill);
                else alignStack.Children.Add(lazyHoverPill);
            }
            lazyHoverPill.IsHitTestVisible = true;
            TelegramMotion.FadeTo(lazyHoverPill, 1f, 95);
        };
        outerRow.PointerExited += (_, _) =>
        {
            if (lazyHoverPill is not null)
            {
                lazyHoverPill.IsHitTestVisible = false;
                TelegramMotion.FadeTo(lazyHoverPill, 0f, 110);
            }
        };

        outerRow.Children.Add(alignStack);
        return outerRow;
    }

    private Border BuildHoverActionPill(ChatMessage msg, UIElement rowVisual)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };

        var heartBtn = new Button
        {
            Content = new TextBlock { Text = "❤️", FontSize = 12 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Background = TransparentBrush,
            BorderThickness = new Thickness(0)
        };
        ToolTipService.SetToolTip(heartBtn, "Thả tim");
        heartBtn.Click += (_, _) =>
        {
            TelegramMotion.PulseTap(heartBtn, 0.84f);
            _engine?.ReactToMessage(msg.ConversationId, msg.Id, "❤️");
        };

        var replyBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE97A", FontSize = 12, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush") },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Background = TransparentBrush,
            BorderThickness = new Thickness(0)
        };
        ToolTipService.SetToolTip(replyBtn, "Trả lời");
        replyBtn.Click += (_, _) =>
        {
            TelegramMotion.PulseTap(replyBtn, 0.88f);
            _replyingTo = msg;
            UpdateReplyBanner();
            ComposerInput.Focus(FocusState.Programmatic);
        };

        var delBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 12, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush") },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Background = TransparentBrush,
            BorderThickness = new Thickness(0)
        };
        ToolTipService.SetToolTip(delBtn, "Xóa tin nhắn");
        delBtn.Click += async (_, _) =>
        {
            TelegramMotion.PulseTap(delBtn, 0.88f);
            await DeleteMessageWithMotionAsync(msg, rowVisual);
        };

        var moreBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE712", FontSize = 12, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush") },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Background = TransparentBrush,
            BorderThickness = new Thickness(0)
        };
        ToolTipService.SetToolTip(moreBtn, "Thêm tùy chọn");
        moreBtn.Click += (s, _) => { if (s is FrameworkElement fe) BuildMessageContextFlyout(msg, rowVisual).ShowAt(fe); };

        panel.Children.Add(heartBtn);
        panel.Children.Add(replyBtn);
        panel.Children.Add(delBtn);
        panel.Children.Add(moreBtn);

        return new Border
        {
            Padding = new Thickness(3, 2, 3, 2),
            CornerRadius = new CornerRadius(16),
            Background = AvatarPalette.ThemeBrush(this, "TgHoverToolbarBgBrush"),
            BorderBrush = AvatarPalette.ThemeBrush(this, "TgBubbleBorderBrush"),
            BorderThickness = new Thickness(0.75),
            Child = panel
        };
    }

    private async Task DeleteMessageWithMotionAsync(ChatMessage msg, UIElement? rowVisual)
    {
        if (_engine is null) return;
        if (rowVisual is not null)
            TelegramMotion.CollapseOut(rowVisual, durationMs: 145);

        var ok = await _engine.DeleteMessageForMeAsync(msg.ConversationId, msg.Id);
        if (!ok && rowVisual is not null)
            TelegramMotion.FadeSlideIn(rowVisual, offsetX: 0f, offsetY: 0f, durationMs: 120);
    }

    private static string BuildCompactMeta(ChatMessage msg)
    {
        var lockPrefix = msg.IsE2EE ? "🔒 " : "";
        if (!msg.IsMine) return lockPrefix + msg.TimeText;
        var tick = msg.Status switch
        {
            MessageStatus.Sending => " ⏱",
            MessageStatus.Sent => " ✓",
            MessageStatus.Delivered => " ✓✓",
            MessageStatus.Seen => " ✓✓",
            MessageStatus.Failed => " ⚠",
            _ => ""
        };
        return lockPrefix + msg.TimeText + tick;
    }

    private static CornerRadius ComputeTelegramBubbleRadius(bool isMine, bool isFirst, bool isLast)
    {
        const double r = 14;
        const double tight = 4;
        if (isMine)
            return new CornerRadius(r, isFirst ? r : tight, tight, r);
        return new CornerRadius(isFirst ? r : tight, r, r, tight);
    }

    private FrameworkElement BuildMessageBody(ChatMessage msg, Brush fg, string metaText, bool overlayMeta, UIElement rowVisual)
    {
        switch (msg.KindType)
        {
            case MessageKindType.Recalled:
                return new TextBlock
                {
                    Text = "Tin nhắn đã được thu hồi",
                    FontStyle = Windows.UI.Text.FontStyle.Italic,
                    FontSize = 13.5,
                    Foreground = fg,
                    Opacity = 0.62
                };

            case MessageKindType.Photo or MessageKindType.Gif or MessageKindType.Sticker:
            {
                var stack = new StackPanel { Spacing = 6 };
                var isSt = msg.KindType == MessageKindType.Sticker;
                var decodePx = isSt ? 180 : 420;

                // Reserve exact box dimensions BEFORE async decode so timeline layout never jumps or overlaps!
                double boxW, boxH;
                if (isSt)
                {
                    boxW = 144;
                    boxH = 144;
                }
                else
                {
                    const double maxDim = 320;
                    if (msg.Width > 0 && msg.Height > 0)
                    {
                        var ratio = Math.Min(maxDim / msg.Width, maxDim / msg.Height);
                        ratio = Math.Min(1.0, ratio);
                        boxW = Math.Clamp(Math.Round(msg.Width * ratio), 140, maxDim);
                        boxH = Math.Clamp(Math.Round(msg.Height * ratio), 110, maxDim);
                    }
                    else
                    {
                        boxW = 240;
                        boxH = 180;
                    }
                }

                var img = new Image
                {
                    Width = boxW,
                    Height = boxH,
                    Stretch = isSt ? Stretch.Uniform : Stretch.UniformToFill
                };
                var url = msg.MediaUrl ?? msg.ThumbnailUrl;
                var cached = ImageCacheHelper.TryGetCached(url, decodePx);
                if (cached is not null) img.Source = cached;
                else _ = LoadMessageImageAsync(img, msg, url, decodePx: decodePx);

                var mediaGrid = new Grid { Width = boxW, Height = boxH };
                mediaGrid.Children.Add(new Border
                {
                    Width = boxW,
                    Height = boxH,
                    CornerRadius = new CornerRadius(11),
                    Background = isSt ? TransparentBrush : AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                    Child = img
                });

                if (overlayMeta && !isSt)
                {
                    mediaGrid.Children.Add(new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(0, 0, 7, 7),
                        Padding = new Thickness(7, 2, 7, 2.5),
                        CornerRadius = new CornerRadius(10),
                        Background = MediaOverlayBg,
                        Child = new TextBlock { Text = metaText, FontSize = 10.5, Foreground = WhiteBrush }
                    });
                }

                if (msg.KindType == MessageKindType.Photo && !string.IsNullOrEmpty(url))
                {
                    mediaGrid.Tapped += (_, _) =>
                    {
                        if (_engine is null) return;
                        new MediaViewerWindow(_engine, url, msg.Text, msg.ConversationId, msg.Id).Activate();
                    };
                }
                stack.Children.Add(mediaGrid);
                if (!string.IsNullOrEmpty(msg.Text) && !msg.Text.StartsWith('['))
                {
                    var cap = CreateSelectableMessageTextBlock(msg, msg.Text, 13.5, 0, fg, rowVisual);
                    cap.Margin = new Thickness(4, 0, 4, 0);
                    stack.Children.Add(cap);
                }
                return stack;
            }

            case MessageKindType.Video:
            {
                var url = msg.ThumbnailUrl ?? msg.MediaUrl;
                var img = new Image { Width = 300, Height = 190, Stretch = Stretch.UniformToFill };
                var cached = ImageCacheHelper.TryGetCached(url, 380);
                if (cached is not null) img.Source = cached;
                else _ = LoadMessageImageAsync(img, msg, url, kind: "videoThumb", decodePx: 380);

                var overlay = new Grid { Width = 300, Height = 190 };
                overlay.Children.Add(new Border
                {
                    Width = 300,
                    Height = 190,
                    CornerRadius = new CornerRadius(11),
                    Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                    Child = img
                });
                overlay.Children.Add(new Border
                {
                    Width = 48,
                    Height = 48,
                    CornerRadius = new CornerRadius(24),
                    Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new FontIcon { Glyph = "\uE768", FontSize = 18, Foreground = WhiteBrush }
                });
                if (msg.DurationSec > 0)
                {
                    overlay.Children.Add(new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(8, 8, 0, 0),
                        Padding = new Thickness(7, 2, 7, 2),
                        CornerRadius = new CornerRadius(8),
                        Background = MediaOverlayBg,
                        Child = new TextBlock { Text = TimeSpan.FromSeconds(msg.DurationSec).ToString(@"m\:ss"), FontSize = 10.5, Foreground = WhiteBrush }
                    });
                }
                if (overlayMeta)
                {
                    overlay.Children.Add(new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(0, 0, 7, 7),
                        Padding = new Thickness(7, 2, 7, 2.5),
                        CornerRadius = new CornerRadius(10),
                        Background = MediaOverlayBg,
                        Child = new TextBlock { Text = metaText, FontSize = 10.5, Foreground = WhiteBrush }
                    });
                }
                overlay.Tapped += async (_, _) =>
                {
                    if (_engine is null) return;
                    var local = await _engine.ResolveMediaLocalPathAsync(msg.ConversationId, msg.Id, "video");
                    if (local is not null) _engine.OpenLocalOrWebUrl(local);
                    else if (!string.IsNullOrEmpty(msg.MediaUrl)) _engine.OpenLocalOrWebUrl(msg.MediaUrl);
                };
                return overlay;
            }

            case MessageKindType.Voice:
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, MinWidth = 170 };
                row.Children.Add(new Border
                {
                    Width = 36,
                    Height = 36,
                    CornerRadius = new CornerRadius(18),
                    Background = AvatarPalette.ThemeBrush(this, "TgAccentBrush"),
                    Child = new FontIcon { Glyph = "\uE768", FontSize = 14, Foreground = WhiteBrush }
                });
                var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                meta.Children.Add(new TextBlock { Text = "Tin nhắn thoại", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = fg });
                meta.Children.Add(new TextBlock
                {
                    Text = msg.DurationSec > 0 ? TimeSpan.FromSeconds(msg.DurationSec).ToString(@"m\:ss") : "Âm thanh",
                    FontSize = 11.5,
                    Foreground = fg,
                    Opacity = 0.7
                });
                row.Children.Add(meta);
                row.Tapped += (_, _) => { if (!string.IsNullOrEmpty(msg.MediaUrl)) _engine?.OpenLocalOrWebUrl(msg.MediaUrl); };
                return row;
            }

            case MessageKindType.File:
            {
                var grid = new Grid { ColumnSpacing = 10, MinWidth = 190 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                grid.Children.Add(new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(20),
                    Background = AvatarPalette.ThemeBrush(this, "TgAccentBrush"),
                    Child = new FontIcon { Glyph = "\uE7C3", FontSize = 17, Foreground = WhiteBrush }
                });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
                info.Children.Add(new TextBlock { Text = msg.FileName ?? msg.Text, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fg, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrEmpty(msg.FormattedFileSize))
                    info.Children.Add(new TextBlock { Text = msg.FormattedFileSize, FontSize = 11.5, Foreground = fg, Opacity = 0.7 });
                Grid.SetColumn(info, 1);
                grid.Children.Add(info);

                var btn = new Button { Content = grid, Background = TransparentBrush, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
                btn.Click += (_, _) => { if (!string.IsNullOrEmpty(msg.MediaUrl)) _engine?.OpenLocalOrWebUrl(msg.MediaUrl); };
                return btn;
            }

            case MessageKindType.Link:
            {
                var stack = new StackPanel { Spacing = 6 };
                if (!string.IsNullOrEmpty(msg.Text))
                    stack.Children.Add(CreateSelectableMessageTextBlock(msg, msg.Text, 13.5, 0, fg, rowVisual));

                var cardGrid = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 5, 8, 5) };
                cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.5) });
                cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                cardGrid.Children.Add(new Border { Background = AvatarPalette.ThemeBrush(this, "TgAccentBrush"), CornerRadius = new CornerRadius(1.5) });

                var cardInfo = new StackPanel { Spacing = 2 };
                var linkBtn = new HyperlinkButton
                {
                    Content = msg.LinkTitle ?? msg.MediaUrl ?? "Mở liên kết",
                    Padding = new Thickness(0),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold
                };
                linkBtn.Click += (_, _) => { if (!string.IsNullOrEmpty(msg.MediaUrl)) _engine?.OpenLocalOrWebUrl(msg.MediaUrl); };
                cardInfo.Children.Add(linkBtn);
                if (!string.IsNullOrEmpty(msg.LinkDescription))
                    cardInfo.Children.Add(new TextBlock { Text = msg.LinkDescription, FontSize = 12, Foreground = fg, Opacity = 0.78, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(cardInfo, 1);
                cardGrid.Children.Add(cardInfo);

                stack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = AvatarPalette.ThemeBrush(this, "TgQuoteBgBrush"),
                    Child = cardGrid
                });
                return stack;
            }

            case MessageKindType.Poll:
                return new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = "Bình chọn", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush") },
                        new TextBlock { Text = msg.PollQuestion ?? msg.Text, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fg, TextWrapping = TextWrapping.Wrap }
                    }
                };

            case MessageKindType.ContactCard:
                return new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "Danh thiếp", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush") },
                        new TextBlock { Text = msg.ContactName ?? msg.Text, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
                        new TextBlock { Text = msg.ContactPhone ?? "", FontSize = 12, Foreground = fg, Opacity = 0.78 }
                    }
                };

            case MessageKindType.Call:
                return new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 9,
                    Children =
                    {
                        new Border
                        {
                            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
                            Background = AvatarPalette.ThemeBrush(this, "TgAccentSoftBrush"),
                            Child = new FontIcon { Glyph = "\uE717", FontSize = 15, Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush") }
                        },
                        new StackPanel
                        {
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock { Text = msg.CallTitle ?? "Cuộc gọi", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
                                new TextBlock { Text = msg.CallDetail ?? "", FontSize = 11.5, Foreground = fg, Opacity = 0.72 }
                            }
                        }
                    }
                };

            default:
                return CreateSelectableMessageTextBlock(msg, msg.Text, 13.8, 19.5, fg, rowVisual);
        }
    }

    /// <summary>
    /// Creates a selectable message TextBlock whose right-click opens Velo's Telegram message menu
    /// (with Copy Selection when text is highlighted) instead of WinUI's built-in Copy-only menu swallowing right-click.
    /// </summary>
    private TextBlock CreateSelectableMessageTextBlock(ChatMessage msg, string text, double fontSize, double lineHeight, Brush fg, UIElement rowVisual)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = fg,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            ContextFlyout = null
        };
        if (lineHeight > 0) tb.LineHeight = lineHeight;

        tb.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            var sel = tb.SelectedText;
            var flyout = BuildMessageContextFlyout(msg, rowVisual, sel);
            if (e.TryGetPosition(tb, out var pt)) flyout.ShowAt(tb, pt);
            else flyout.ShowAt(tb);
        };
        tb.RightTapped += (_, e) =>
        {
            e.Handled = true;
            BuildMessageContextFlyout(msg, rowVisual, tb.SelectedText).ShowAt(tb, e.GetPosition(tb));
        };
        return tb;
    }

    private async Task LoadMessageImageAsync(Image img, ChatMessage msg, string? url, string kind = "photo", int decodePx = 420)
    {
        if (_engine is null) return;
        var src = await ImageCacheHelper.LoadUrlAsync(url, _engine.MediaLoader, decodePx);
        if (src is null)
        {
            var local = await _engine.ResolveMediaLocalPathAsync(msg.ConversationId, msg.Id, kind);
            if (local is not null) src = await ImageCacheHelper.LoadUrlAsync(local, _engine.MediaLoader, decodePx);
        }
        if (src is not null) img.Source = src;
    }

    private MenuFlyout BuildMessageContextFlyout(ChatMessage msg, UIElement? rowVisual = null, string? selectedText = null)
    {
        var menu = new MenuFlyout();

        if (!string.IsNullOrWhiteSpace(selectedText) && !msg.Menu.Protected)
        {
            var copySel = new MenuFlyoutItem { Text = "Sao chép đoạn đã chọn", Icon = new FontIcon { Glyph = "\uE8C8" } };
            var snippet = selectedText;
            copySel.Click += (_, _) => _engine?.CopyText(snippet);
            menu.Items.Add(copySel);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var reply = new MenuFlyoutItem { Text = "Trả lời", Icon = new FontIcon { Glyph = "\uE97A" } };
        reply.Click += (_, _) => { _replyingTo = msg; UpdateReplyBanner(); ComposerInput.Focus(FocusState.Programmatic); };
        menu.Items.Add(reply);

        var rxSub = new MenuFlyoutSubItem { Text = "Thả cảm xúc", Icon = new FontIcon { Glyph = "\uE76E" } };
        foreach (var (emoji, label) in QuickReactions)
        {
            var item = new MenuFlyoutItem { Text = $"{emoji}  {label}" };
            item.Click += (_, _) => _engine?.ReactToMessage(msg.ConversationId, msg.Id, emoji);
            rxSub.Items.Add(item);
        }
        menu.Items.Add(rxSub);

        if (!string.IsNullOrEmpty(msg.Text) && !msg.Menu.Protected)
        {
            var copy = new MenuFlyoutItem { Text = "Sao chép", Icon = new FontIcon { Glyph = "\uE8C8" } };
            copy.Click += (_, _) => _engine?.CopyText(msg.Text);
            menu.Items.Add(copy);
        }

        if (msg.Menu.Forward == "ok")
        {
            var fwd = new MenuFlyoutItem { Text = "Chuyển tiếp…", Icon = new FontIcon { Glyph = "\uE72A" } };
            fwd.Click += async (_, _) => await ShowForwardDialogAsync(msg);
            menu.Items.Add(fwd);
        }

        if (msg.Menu.Pin)
        {
            var pin = new MenuFlyoutItem { Text = "Ghim tin nhắn", Icon = new FontIcon { Glyph = "\uE718" } };
            pin.Click += async (_, _) => { if (_engine is not null) await _engine.PinMessageAsync(msg.ConversationId, msg.Id); };
            menu.Items.Add(pin);
        }

        if (msg.Menu.Star is "star" or "unstar")
        {
            var on = msg.Menu.Star == "star";
            var star = new MenuFlyoutItem { Text = on ? "Đánh dấu tin nhắn" : "Bỏ đánh dấu", Icon = new FontIcon { Glyph = "\uE734" } };
            star.Click += async (_, _) => { if (_engine is not null) await _engine.ToggleStarMessageAsync(msg.ConversationId, msg.Id, on); };
            menu.Items.Add(star);
        }

        var isSelfCloud = !string.IsNullOrEmpty(_engine?.SelfConversationId) && msg.ConversationId == _engine.SelfConversationId;
        var deleteMode = !string.IsNullOrEmpty(msg.Menu.Delete)
            ? msg.Menu.Delete
            : (!msg.IsStandalone ? (isSelfCloud || msg.Status == MessageStatus.Failed ? "plain" : "forMe") : "");

        if (msg.Menu.Recall || !string.IsNullOrEmpty(deleteMode))
            menu.Items.Add(new MenuFlyoutSeparator());

        if (msg.Menu.Recall)
        {
            var recall = new MenuFlyoutItem { Text = "Thu hồi", Icon = new FontIcon { Glyph = "\uE7A7" } };
            recall.Click += async (_, _) => { if (_engine is not null) await _engine.RecallMessageAsync(msg.ConversationId, msg.Id); };
            menu.Items.Add(recall);
        }

        if (!string.IsNullOrEmpty(deleteMode))
        {
            var del = new MenuFlyoutItem
            {
                Text = deleteMode == "plain" ? "Xóa tin nhắn" : "Xóa chỉ ở phía tôi",
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            del.Click += async (_, _) => await DeleteMessageWithMotionAsync(msg, rowVisual);
            menu.Items.Add(del);
        }

        return menu;
    }

    // ---- Scroll FAB (FPS-Throttled Observer + GPU Spring Pop) ----

    private void OnMessagesViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_scrollFabThrottler is not null) _scrollFabThrottler.Request(leading: true);
        else UpdateFabFromScroll();
    }

    private void UpdateFabFromScroll()
    {
        var scroller = AttachTimelineScroller();
        if (scroller is null) return;
        var distFromBottom = scroller.ScrollableHeight - scroller.VerticalOffset;
        if (distFromBottom > 180) ShowFab();
        else HideFab();
    }

    private void ShowFab()
    {
        if (_fabShown) return;
        _fabShown = true;
        TelegramMotion.PopShow(ScrollBottomFab, 160);
    }

    private void HideFab()
    {
        if (!_fabShown) return;
        _fabShown = false;
        TelegramMotion.PopHide(ScrollBottomFab, 120);
    }

    private void OnScrollBottomClick(object sender, RoutedEventArgs e)
    {
        TelegramMotion.PulseTap(ScrollBottomFab);
        if (_timeline.Count > 0)
            MessagesList.ScrollIntoView(_timeline[^1], ScrollIntoViewAlignment.Leading);
        var scroller = AttachTimelineScroller();
        scroller?.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: false);
    }

    // ---- Composer ----

    private void UpdateSendButtonAccent()
    {
        var hasText = !string.IsNullOrWhiteSpace(ComposerInput.Text);
        SendIcon.Foreground = hasText
            ? AvatarPalette.ThemeBrush(this, "TgAccentBrush")
            : AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush");
    }

    private void OnComposerPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _replyingTo is not null)
        {
            _replyingTo = null;
            UpdateReplyBanner();
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Enter)
        {
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (!shift)
            {
                e.Handled = true;
                TelegramMotion.PulseTap(SendBtn);
                _ = SendCurrentTextAsync();
            }
        }
    }

    private async void OnComposerTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSendButtonAccent();
        if (_engine is null || string.IsNullOrEmpty(_engine.OpenConversationId)) return;
        var text = ComposerInput.Text ?? "";
        var at = text.LastIndexOf('@');
        if (at >= 0 && (at == 0 || char.IsWhiteSpace(text[at - 1])))
        {
            var query = text[(at + 1)..];
            if (!query.Contains('\n') && query.Length <= 24)
            {
                var candidates = await _engine.GetMentionCandidatesAsync(_engine.OpenConversationId, query, _pendingMentions.Select(m => m.Uid).ToList());
                if (candidates.Count > 0)
                {
                    var wasHidden = MentionPanel.Visibility != Visibility.Visible;
                    MentionChips.Children.Clear();
                    foreach (var c in candidates.Take(8))
                    {
                        var chip = new Button
                        {
                            Style = (Style)Application.Current.Resources["TgChipButtonStyle"],
                            Content = $"@{c.Name}"
                        };
                        chip.Click += (_, _) => InsertMention(c, at);
                        MentionChips.Children.Add(chip);
                    }
                    MentionPanel.Visibility = Visibility.Visible;
                    if (wasHidden) TelegramMotion.FadeSlideIn(MentionPanel, 0f, 6f, 130);
                    return;
                }
            }
        }
        MentionPanel.Visibility = Visibility.Collapsed;
    }

    private void InsertMention(MentionCandidate candidate, int atIndex)
    {
        var text = ComposerInput.Text ?? "";
        var mentionText = "@" + candidate.Name;
        var prefix = text[..atIndex];
        ComposerInput.Text = prefix + mentionText + " ";
        ComposerInput.SelectionStart = ComposerInput.Text.Length;
        _pendingMentions.Add(new MessageMention(candidate.Id, atIndex, mentionText.Length, candidate.IsAll));
        MentionPanel.Visibility = Visibility.Collapsed;
        ComposerInput.Focus(FocusState.Programmatic);
    }

    private async Task SendCurrentTextAsync()
    {
        if (_engine is null || string.IsNullOrEmpty(_engine.OpenConversationId)) return;
        var text = ComposerInput.Text ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;

        var quoteId = _replyingTo?.Id;
        var mentions = _pendingMentions.ToList();
        ComposerInput.Text = "";
        _replyingTo = null;
        _pendingMentions.Clear();
        UpdateReplyBanner();
        MentionPanel.Visibility = Visibility.Collapsed;

        var ok = await _engine.SendTextAsync(_engine.OpenConversationId, text, quoteId, mentions);
        if (!ok && string.IsNullOrEmpty(ComposerInput.Text))
            ComposerInput.Text = text;
    }

    private void UpdateReplyBanner()
    {
        if (_replyingTo is null)
        {
            ReplyBanner.Visibility = Visibility.Collapsed;
            return;
        }
        var wasHidden = ReplyBanner.Visibility != Visibility.Visible;
        ReplyAuthorText.Text = $"Trả lời {(_replyingTo.IsMine ? "chính mình" : _replyingTo.SenderName)}";
        ReplyPreviewText.Text = _replyingTo.Text;
        ReplyBanner.Visibility = Visibility.Visible;
        if (wasHidden) TelegramMotion.FadeSlideIn(ReplyBanner, 0f, 8f, 145);
    }

    private async void OnPickMediaClick(object sender, RoutedEventArgs e) => await PickAndSendFilesAsync(asDocuments: false);
    private async void OnPickFilesClick(object sender, RoutedEventArgs e) => await PickAndSendFilesAsync(asDocuments: true);

    private async Task PickAndSendFilesAsync(bool asDocuments)
    {
        if (_engine is null || _hostWindow is null || string.IsNullOrEmpty(_engine.OpenConversationId)) return;
        var picker = new FileOpenPicker { ViewMode = asDocuments ? PickerViewMode.List : PickerViewMode.Thumbnail };
        if (asDocuments)
        {
            picker.FileTypeFilter.Add("*");
        }
        else
        {
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".mp4", ".mov" })
                picker.FileTypeFilter.Add(ext);
        }
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_hostWindow));
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;
        await _engine.SendMediaFilesAsync(_engine.OpenConversationId, files.Select(f => f.Path).ToList(), asDocuments);
    }

    private async void OnSendMyCardClick(object sender, RoutedEventArgs e)
    {
        if (_engine is not null && !string.IsNullOrEmpty(_engine.OpenConversationId))
            await _engine.SendMyContactCardAsync(_engine.OpenConversationId);
    }

    private async void OnCreateReminderClick(object sender, RoutedEventArgs e)
    {
        if (_engine is null || string.IsNullOrEmpty(_engine.OpenConversationId)) return;
        var titleBox = new TextBox { Header = "Nội dung nhắc hẹn", PlaceholderText = "Vd: Họp nhóm 15:00" };
        var timePicker = new TimePicker { Header = "Giờ nhắc", Time = DateTime.Now.AddHours(1).TimeOfDay };
        var datePicker = new DatePicker { Header = "Ngày nhắc", Date = DateTimeOffset.Now };
        var dialog = new ContentDialog
        {
            Title = "Tạo nhắc hẹn",
            PrimaryButtonText = "Tạo",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = new StackPanel { Spacing = 10, Children = { titleBox, datePicker, timePicker } }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(titleBox.Text))
        {
            var start = new DateTimeOffset(datePicker.Date.Date + timePicker.Time, DateTimeOffset.Now.Offset);
            await _engine.CreateReminderAsync(_engine.OpenConversationId, titleBox.Text.Trim(), start);
        }
    }

    private async Task ShowForwardDialogAsync(ChatMessage msg)
    {
        if (_engine is null) return;
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 360 };
        foreach (var conv in _engine.Conversations.Take(50))
            list.Items.Add(new ListViewItem { Content = conv.DisplayName, Tag = conv.Id });

        var dialog = new ContentDialog
        {
            Title = "Chuyển tiếp tin nhắn đến",
            PrimaryButtonText = "Gửi",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = list
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var targets = list.SelectedItems.OfType<ListViewItem>().Select(i => i.Tag as string).OfType<string>().ToList();
            if (targets.Count > 0) await _engine.ForwardMessageAsync(msg.ConversationId, msg.Id, targets);
        }
    }

    // ---- Sticker Picker ----

    private async void OnOpenStickerFlyout(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        StickerTabsPanel.Children.Clear();
        StickerGrid.Items.Clear();
        var tabs = await _engine.GetStickerTabsAsync();
        if (tabs.Count == 0)
        {
            StickerTabsPanel.Children.Add(new TextBlock { Text = "Chưa tải được sticker", FontSize = 12, Opacity = 0.7 });
            return;
        }
        foreach (var tab in tabs.Take(12))
        {
            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["TgChipButtonStyle"],
                Content = string.IsNullOrEmpty(tab.Name) ? $"#{tab.Id}" : tab.Name
            };
            var tabId = tab.Id;
            btn.Click += async (_, _) => await LoadStickerTabAsync(tabId);
            StickerTabsPanel.Children.Add(btn);
        }
        await LoadStickerTabAsync(tabs[0].Id);
    }

    private async Task LoadStickerTabAsync(int tabId)
    {
        if (_engine is null) return;
        StickerGrid.Items.Clear();
        var stickers = await _engine.GetStickersInTabAsync(tabId);
        foreach (var s in stickers.Take(48))
        {
            var img = new Image { Width = 68, Height = 68, Stretch = Stretch.Uniform, Tag = s };
            var cached = ImageCacheHelper.TryGetCached(s.Url, 96);
            if (cached is not null) img.Source = cached;
            else _ = LoadSimpleImageAsync(img, s.Url, 96);
            StickerGrid.Items.Add(img);
        }
    }

    private async Task LoadSimpleImageAsync(Image img, string url, int decodePx)
    {
        var src = await ImageCacheHelper.LoadUrlAsync(url, _engine?.MediaLoader, decodePx);
        if (src is not null) img.Source = src;
    }

    private async void OnStickerClicked(object sender, ItemClickEventArgs e)
    {
        if (_engine is null || string.IsNullOrEmpty(_engine.OpenConversationId)) return;
        if (e.ClickedItem is Image img && img.Tag is StickerEntry entry)
        {
            StickerFlyout.Hide();
            await _engine.SendStickerAsync(_engine.OpenConversationId, entry);
        }
    }

    // ---- Telegram Right Info & Shared Media Drawer ----

    private void RebuildSharedTabs()
    {
        SharedTabsPanel.Children.Clear();
        var accent = AvatarPalette.ThemeBrush(this, "TgAccentBrush");
        var secondary = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush");

        foreach (var (key, label) in new[] { ("images", "Ảnh/Video"), ("files", "Tệp"), ("links", "Liên kết") })
        {
            var active = _sharedKind == key;
            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? accent : secondary,
                Padding = new Thickness(8, 2, 8, 0)
            });
            stack.Children.Add(new Border
            {
                Height = 2.5,
                CornerRadius = new CornerRadius(1.5),
                Background = active ? accent : TransparentBrush
            });
            var k = key;
            var host = new Border { Background = TransparentBrush, Child = stack };
            host.Tapped += (_, _) =>
            {
                _sharedKind = k;
                RebuildSharedTabs();
                _ = LoadSharedMediaAsync();
            };
            SharedTabsPanel.Children.Add(host);
        }
    }

    private void OnToggleInspector(object sender, RoutedEventArgs e)
    {
        var open = InspectorToggle.IsChecked == true;
        if (open)
        {
            InspectorColumn.Width = new GridLength(306);
            InspectorPane.Visibility = Visibility.Visible;
            TelegramMotion.SlideInFromRight(InspectorPane, 34f, 195);
            _ = LoadSharedMediaAsync();
        }
        else
        {
            TelegramMotion.SlideOutToRight(InspectorPane, () => InspectorColumn.Width = new GridLength(0));
        }
    }

    private void OnCloseInspectorClick(object sender, RoutedEventArgs e)
    {
        InspectorToggle.IsChecked = false;
        TelegramMotion.SlideOutToRight(InspectorPane, () => InspectorColumn.Width = new GridLength(0));
    }

    private async Task LoadSharedMediaAsync()
    {
        if (_engine is null || string.IsNullOrEmpty(_engine.OpenConversationId)) return;
        SharedMediaStack.Children.Clear();
        SharedMediaStack.Children.Add(new TextBlock { Text = "Đang tải…", FontSize = 12.5, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush") });
        var (items, _, _) = await _engine.LoadSharedMediaAsync(_engine.OpenConversationId, _sharedKind);
        SharedMediaStack.Children.Clear();
        if (items.Count == 0)
        {
            SharedMediaStack.Children.Add(new TextBlock { Text = "Chưa có mục chia sẻ nào.", FontSize = 12.5, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush") });
            return;
        }

        if (_sharedKind == "images")
        {
            var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
            for (var c = 0; c < 3; c++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (var idx = 0; idx < items.Count; idx++)
            {
                var rowIdx = idx / 3;
                var colIdx = idx % 3;
                while (grid.RowDefinitions.Count <= rowIdx)
                    grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(88) });

                var item = items[idx];
                var img = new Image { Stretch = Stretch.UniformToFill };
                var url = item.ThumbnailUrl ?? item.MediaUrl;
                var cached = ImageCacheHelper.TryGetCached(url, 150);
                if (cached is not null) img.Source = cached;
                else _ = LoadMessageImageAsync(img, item, url, decodePx: 150);

                var tile = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                    Child = img
                };
                if (!string.IsNullOrEmpty(url))
                {
                    tile.Tapped += (_, _) => new MediaViewerWindow(_engine, url, item.Text, item.ConversationId, item.Id).Activate();
                }
                Grid.SetRow(tile, rowIdx);
                Grid.SetColumn(tile, colIdx);
                grid.Children.Add(tile);
                if (idx < 9 && FrameRateBudget.EnableStagger)
                    TelegramMotion.FadeSlideIn(tile, offsetX: 0f, offsetY: 8f, durationMs: 165, delayMs: idx * 20, scaleFrom: 0.94f);
            }
            SharedMediaStack.Children.Add(grid);
        }
        else
        {
            foreach (var item in items)
            {
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 7, 8, 7) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new Border
                {
                    Width = 34,
                    Height = 34,
                    CornerRadius = new CornerRadius(17),
                    Background = AvatarPalette.ThemeBrush(this, "TgAccentSoftBrush"),
                    Child = new FontIcon
                    {
                        Glyph = _sharedKind == "files" ? "\uE7C3" : "\uE71B",
                        FontSize = 14,
                        Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush")
                    }
                });
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = item.FileName ?? item.LinkTitle ?? item.Text,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                info.Children.Add(new TextBlock
                {
                    Text = !string.IsNullOrEmpty(item.FormattedFileSize) ? item.FormattedFileSize : item.Date.ToLocalTime().ToString("dd/MM/yyyy"),
                    FontSize = 11,
                    Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush")
                });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var card = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                    Child = row
                };
                card.Tapped += (_, _) => { if (!string.IsNullOrEmpty(item.MediaUrl)) _engine.OpenLocalOrWebUrl(item.MediaUrl); };
                SharedMediaStack.Children.Add(card);
            }
        }
    }

    private void OnSendClick(object sender, RoutedEventArgs e)
    {
        TelegramMotion.PulseTap(SendBtn);
        _ = SendCurrentTextAsync();
    }
    private void OnCancelReply(object sender, RoutedEventArgs e) { _replyingTo = null; UpdateReplyBanner(); }
    private void OnLoadOlderClick(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id) _engine.LoadOlderMessages(id); }
    private void OnUnpinTopClick(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id && _engine.CurrentPins.Items.Count > 0) _ = _engine.UnpinItemAsync(id, _engine.CurrentPins.Items[0].Ref); }
    private void OnMute1H(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id) _engine.MuteConversation(id, 1); }
    private void OnMute4H(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id) _engine.MuteConversation(id, 2); }
    private void OnMute8AM(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id) _engine.MuteConversation(id, 3); }
    private void OnMuteForever(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id) _engine.MuteConversation(id, 4); }
    private void OnUnmute(object sender, RoutedEventArgs e) { if (_engine?.OpenConversationId is string id) _engine.UnmuteConversation(id); }
}
