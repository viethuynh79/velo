using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Olaz.App.Controls;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.Core.Models;
using Windows.UI;

namespace Olaz.App.Views;

public sealed partial class MainShellView : UserControl
{
    private ZaloEngine? _engine;
    private string _searchQuery = "";
    private string _activeFolderId = "all";
    private string _subFilter = "all"; // all | unread | pinned
    private bool _viewingStrangers;
    private bool _showingMessages = true;
    private List<ChatFolderTab> _railTabs = [];

    // Virtualized, recycled ItemsRepeater backing store + O(1) selection tracking
    private readonly ObservableCollection<ConversationRowData> _visibleRows = [];
    private readonly ConversationRowElementFactory _rowFactory = new();
    private string? _renderedSelectedId;

    // Adaptive FPS-budgeted coalescer & search debouncer (react-frame-rate pattern)
    private FrameThrottler? _refreshThrottler;
    private FrameThrottler? _searchDebouncer;
    private bool _pendingRailRefresh;
    private bool _pendingChipsRefresh;
    private bool _pendingListRefresh;

    // Memoized signatures to eliminate redundant FolderRail & SubChips DOM rebuilds (react-performance pattern)
    private string _lastRailSignature = "";
    private string _lastChipsSignature = "";
    private double _lastResponsiveWidth;

    private static readonly (string Glyph, string Name)[] FolderIcons =
    [
        ("\uE8B7", "Thư mục"),
        ("\uE734", "Ngôi sao"),
        ("\uE821", "Công việc"),
        ("\uEB51", "Yêu thích"),
        ("\uE8A4", "Đã lưu"),
        ("\uE902", "Nhóm"),
        ("\uE8EC", "Nhãn"),
        ("\uE718", "Ghim")
    ];

    public event Action? OpenSettingsRequested;
    public event Action? OpenQuickSwitcherRequested;
    public event Action? ToggleThemeRequested;

    public MainShellView()
    {
        InitializeComponent();
        ConversationsRepeater.ItemTemplate = _rowFactory;
        ConversationsRepeater.ItemsSource = _visibleRows;

        ActualThemeChanged += (_, _) =>
        {
            _lastRailSignature = "";
            _lastChipsSignature = "";
            RebuildFolderRail();
            RebuildSubChips();
            ForceRebindVisibleCards();
        };

        SizeChanged += (_, e) => ApplyResponsiveLayout(e.NewSize.Width);
    }

    private double ComputeListColumnWidth(double totalWidth)
    {
        if (totalWidth <= 0) return 338;
        if (totalWidth < 860) return 256;
        if (totalWidth < 1140) return 296;
        return 338;
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (Math.Abs(width - _lastResponsiveWidth) < 12) return;
        _lastResponsiveWidth = width;
        RailColumn.Width = new GridLength(width < 860 ? 60 : 72);
        if (_showingMessages)
            ListColumn.Width = new GridLength(ComputeListColumnWidth(width));
        ChatView.ApplyResponsiveWidth(width);
    }

    public void Bind(ZaloEngine engine, Window hostWindow)
    {
        _engine = engine;
        ChatView.Bind(engine, hostWindow);
        ContactsView.Bind(engine);
        CloudView.Bind(engine);

        _refreshThrottler = new FrameThrottler(DispatcherQueue, () => FrameRateBudget.ListCoalesceMs, FlushCoalescedRefresh);
        _searchDebouncer = new FrameThrottler(DispatcherQueue, () => FrameRateBudget.SearchDebounceMs, () => SyncVisibleConversations(animate: false));

        engine.ConversationsChanged += () => ScheduleRefresh(rail: true, chips: false, list: true);
        engine.ConversationExtrasChanged += () => ScheduleRefresh(rail: true, chips: true, list: true);
        engine.FoldersChanged += () => ScheduleRefresh(rail: true, chips: true, list: true);
        engine.NotificationsChanged += () => ScheduleRefresh(rail: true, chips: false, list: true);
        engine.ContactsChanged += () =>
        {
            var reqs = engine.Contacts.PendingRequestCount;
            NavReqPill.Visibility = reqs > 0 ? Visibility.Visible : Visibility.Collapsed;
            NavReqText.Text = reqs > 9 ? "9+" : reqs.ToString();
            MenuContactsItem.Text = reqs > 0 ? $"Danh bạ ({reqs} lời mời)" : "Danh bạ";
        };
        engine.OpenConversationRequested += id =>
        {
            ShowMessagesSection();
            UpdateSelectionVisuals(id);
        };
        engine.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(ZaloEngine.Profile):
                    if (engine.Profile is { } p)
                        MenuProfileItem.Text = p.DisplayName;
                    break;
                case nameof(ZaloEngine.Transfer):
                    RefreshTransferBanner();
                    break;
                case nameof(ZaloEngine.OpenConversationId):
                    UpdateSelectionVisuals(engine.OpenConversationId);
                    break;
                case nameof(ZaloEngine.UnreadBadgeCount):
                    ScheduleRefresh(rail: true, chips: false, list: false);
                    break;
            }
        };

        if (engine.Profile is { } prof) MenuProfileItem.Text = prof.DisplayName;
        RefreshTransferBanner();
        RebuildFolderRail();
        RebuildSubChips();
        SyncVisibleConversations(animate: false);
    }

    private void ScheduleRefresh(bool rail, bool chips, bool list)
    {
        _pendingRailRefresh |= rail;
        _pendingChipsRefresh |= chips;
        _pendingListRefresh |= list;
        _refreshThrottler?.Request(leading: false);
    }

    private void FlushCoalescedRefresh()
    {
        var rail = _pendingRailRefresh;
        var chips = _pendingChipsRefresh;
        var list = _pendingListRefresh;
        _pendingRailRefresh = _pendingChipsRefresh = _pendingListRefresh = false;

        if (rail) RebuildFolderRail();
        if (chips) RebuildSubChips();
        if (list) SyncVisibleConversations(animate: false);
    }

    public void SelectFolderByIndex(int zeroBasedIndex)
    {
        if (zeroBasedIndex < 0 || zeroBasedIndex >= _railTabs.Count) return;
        SelectFolder(_railTabs[zeroBasedIndex]);
    }

    public void FocusSearch()
    {
        ShowMessagesSection();
        SearchInput.Focus(FocusState.Programmatic);
        SearchInput.SelectAll();
    }

    // ---- Telegram Folder Rail ----

    private void RebuildFolderRail()
    {
        if (_engine is null) return;
        _railTabs = _engine.Folders.BuildRailTabs(_engine.ConversationExtras);
        if (!_railTabs.Any(t => t.Id == _activeFolderId))
            _activeFolderId = "all";

        var contactsActive = !_showingMessages && ContactsView.Visibility == Visibility.Visible;
        var sig = new StringBuilder(160);
        sig.Append(ActualTheme).Append('|').Append(_showingMessages).Append('|').Append(_viewingStrangers).Append('|').Append(contactsActive).Append('|').Append(_activeFolderId);

        var tabCounts = new List<(ChatFolderTab Tab, int Total, int Unmuted)>(_railTabs.Count);
        foreach (var tab in _railTabs)
        {
            var (unreadTotal, unreadUnmuted) = ChatFolderStore.CountUnreadForTab(
                tab, _engine.Conversations, _engine.SelfConversationId,
                _engine.ConversationExtras, _engine.ConversationActions, _engine.NotificationSettings);
            tabCounts.Add((tab, unreadTotal, unreadUnmuted));
            sig.Append(';').Append(tab.Id).Append(':').Append(tab.Name).Append(':').Append(tab.IconGlyph).Append(':').Append(unreadTotal).Append('/').Append(unreadUnmuted);
        }

        var nextSig = sig.ToString();
        if (nextSig == _lastRailSignature)
        {
            UiPerfMonitor.RecordRailSkipped();
            return;
        }
        _lastRailSignature = nextSig;
        UiPerfMonitor.RecordRailRebuild();

        FolderRailPanel.Children.Clear();
        var activeBg = AvatarPalette.ThemeBrush(this, "TgRailActiveBgBrush");
        var hoverBg = AvatarPalette.ThemeBrush(this, "TgRailHoverBrush");
        var normalFg = AvatarPalette.ThemeBrush(this, "TgRailFgBrush");
        var activeFg = AvatarPalette.ThemeBrush(this, "TgRailActiveFgBrush");
        var badgeBlue = AvatarPalette.ThemeBrush(this, "TgUnreadBadgeBrush");
        var badgeMuted = AvatarPalette.CachedBrush(Color.FromArgb(255, 86, 108, 128));
        var whiteBrush = AvatarPalette.CachedBrush(Colors.White);
        var clearBrush = AvatarPalette.CachedBrush(Colors.Transparent);

        foreach (var (tab, unreadTotal, unreadUnmuted) in tabCounts)
        {
            var isSelected = _showingMessages && !_viewingStrangers && tab.Id == _activeFolderId;

            var rootGrid = new Grid { Width = 60, Height = 54 };

            if (isSelected)
            {
                var pill = new Border
                {
                    Width = 3,
                    Height = 28,
                    CornerRadius = new CornerRadius(2),
                    Background = activeFg,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                };
                rootGrid.Children.Add(pill);
            }

            var contentStack = new StackPanel
            {
                Spacing = 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 2, 0)
            };

            Brush iconBrush = isSelected ? activeFg : normalFg;
            if (tab.Kind == ChatFolderKind.ZaloLabel && !string.IsNullOrEmpty(tab.AccentHex))
                iconBrush = AvatarPalette.BrushFromHex(tab.AccentHex, Color.FromArgb(255, 106, 179, 243));

            contentStack.Children.Add(new FontIcon
            {
                Glyph = tab.IconGlyph,
                FontSize = 18,
                Foreground = iconBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            contentStack.Children.Add(new TextBlock
            {
                Text = tab.Name,
                FontSize = 10,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isSelected ? activeFg : normalFg,
                MaxWidth = 54,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            rootGrid.Children.Add(contentStack);

            if (unreadTotal > 0)
            {
                var badgeText = unreadTotal > 99 ? "99+" : unreadTotal.ToString();
                rootGrid.Children.Add(new Border
                {
                    Background = unreadUnmuted > 0 ? badgeBlue : badgeMuted,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(5, 0.5, 5, 1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 3, 2, 0),
                    Child = new TextBlock
                    {
                        Text = badgeText,
                        Foreground = whiteBrush,
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold
                    }
                });
            }

            var tile = new Border
            {
                Width = 60,
                Height = 54,
                CornerRadius = new CornerRadius(10),
                Background = isSelected ? activeBg : clearBrush,
                Child = rootGrid
            };
            ToolTipService.SetToolTip(tile, tab.Name + (unreadTotal > 0 ? $" ({unreadTotal} chưa đọc)" : ""));

            var captured = tab;
            tile.PointerEntered += (_, _) => { if (!isSelected) tile.Background = hoverBg; };
            tile.PointerExited += (_, _) => { if (!isSelected) tile.Background = clearBrush; };
            tile.Tapped += (_, _) =>
            {
                TelegramMotion.PulseTap(tile);
                SelectFolder(captured);
            };

            if (tab.Kind == ChatFolderKind.Custom && tab.Custom is { } custom)
            {
                tile.RightTapped += (_, e) =>
                {
                    e.Handled = true;
                    var ctx = new MenuFlyout();
                    var editItem = new MenuFlyoutItem { Text = "Chỉnh sửa thư mục" };
                    editItem.Click += async (_, _) => await ShowFolderEditorDialogAsync(custom);
                    var delItem = new MenuFlyoutItem { Text = "Xóa thư mục" };
                    delItem.Click += (_, _) => _engine.Folders.RemoveCustomFolder(custom.Id);
                    ctx.Items.Add(editItem);
                    ctx.Items.Add(delItem);
                    ctx.ShowAt(tile, e.GetPosition(tile));
                };
            }

            FolderRailPanel.Children.Add(tile);
        }

        RailContactsIcon.Foreground = contactsActive ? activeFg : normalFg;
        RailContactsLabel.Foreground = contactsActive ? activeFg : normalFg;
    }

    private void SelectFolder(ChatFolderTab tab)
    {
        var changed = _activeFolderId != tab.Id || _viewingStrangers || !_showingMessages;
        _activeFolderId = tab.Id;
        _viewingStrangers = false;
        _subFilter = "all";
        ShowMessagesSection();

        if (_engine is not null)
        {
            if (tab.Kind == ChatFolderKind.ZaloLabel && !string.IsNullOrEmpty(tab.ZaloLabelId))
                _engine.SetConversationFilter(ConversationTypeFilter.All, [tab.ZaloLabelId]);
            else if (tab.Kind == ChatFolderKind.Archived)
                _engine.SetConversationFilter(ConversationTypeFilter.Other, []);
            else if (tab.Kind == ChatFolderKind.Unread)
                _engine.SetConversationFilter(ConversationTypeFilter.Unread, []);
            else
                _engine.SetConversationFilter(
                    _engine.ConversationExtras.ArchivedEnabled ? ConversationTypeFilter.Focused : ConversationTypeFilter.All,
                    []);
        }

        RebuildFolderRail();
        RebuildSubChips();
        SyncVisibleConversations(animate: changed);
        if (changed) ConversationsScroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    // ---- Sub-filter & Smart Categorization Chips ----

    private void RebuildSubChips()
    {
        if (_engine is null) return;

        var activeTab = _railTabs.FirstOrDefault(t => t.Id == _activeFolderId)
                        ?? new ChatFolderTab("all", "Tất cả", "\uE8BD", ChatFolderKind.All);

        var sig = new StringBuilder(128);
        sig.Append(ActualTheme).Append('|').Append(_viewingStrangers).Append('|').Append(activeTab.Id).Append('|').Append(activeTab.Name).Append('|').Append(_subFilter);
        if (!_viewingStrangers && activeTab.Kind == ChatFolderKind.All)
        {
            foreach (var lbl in _engine.ConversationExtras.Labels.Take(6))
                sig.Append(';').Append(lbl.Id).Append(':').Append(lbl.Name).Append(':').Append(lbl.ColorHex);
        }
        var nextSig = sig.ToString();
        if (nextSig == _lastChipsSignature) return;
        _lastChipsSignature = nextSig;

        SubChipsPanel.Children.Clear();
        ActiveFolderTitle.Text = _viewingStrangers ? "Tin nhắn từ người lạ" : activeTab.Name;
        EditCurrentFolderBtn.Visibility = !_viewingStrangers && activeTab.Kind == ChatFolderKind.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;

        AddSubChip("all", "Tất cả");
        if (activeTab.Kind != ChatFolderKind.Unread)
            AddSubChip("unread", "Chưa đọc");
        AddSubChip("pinned", "Đã ghim");

        if (!_viewingStrangers && activeTab.Kind == ChatFolderKind.All && _engine.ConversationExtras.Labels.Count > 0)
        {
            foreach (var lbl in _engine.ConversationExtras.Labels.Take(6))
            {
                var chipKey = "lbl:" + lbl.Id;
                var chip = MakeChip(lbl.Name, _subFilter == chipKey, lbl.ColorHex);
                chip.Click += (_, _) =>
                {
                    TelegramMotion.PulseTap(chip, 0.93f);
                    _subFilter = _subFilter == chipKey ? "all" : chipKey;
                    RebuildSubChips();
                    SyncVisibleConversations(animate: true);
                };
                SubChipsPanel.Children.Add(chip);
            }
        }
    }

    private void AddSubChip(string key, string label)
    {
        var chip = MakeChip(label, _subFilter == key, dotHex: null);
        chip.Click += (_, _) =>
        {
            TelegramMotion.PulseTap(chip, 0.93f);
            _subFilter = key;
            RebuildSubChips();
            SyncVisibleConversations(animate: true);
        };
        SubChipsPanel.Children.Add(chip);
    }

    private Button MakeChip(string label, bool active, string? dotHex)
    {
        var bg = AvatarPalette.ThemeBrush(this, active ? "TgChipActiveBgBrush" : "TgChipBgBrush");
        var fg = AvatarPalette.ThemeBrush(this, active ? "TgChipActiveFgBrush" : "TgChipFgBrush");

        var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(dotHex))
        {
            inner.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Background = active ? new SolidColorBrush(Colors.White) : AvatarPalette.BrushFromHex(dotHex, Color.FromArgb(255, 51, 144, 236)),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        inner.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = fg });

        return new Button
        {
            Style = (Style)Application.Current.Resources["TgChipButtonStyle"],
            Background = bg,
            Foreground = fg,
            Content = inner
        };
    }

    // ---- Virtualized Incremental Conversation Sync (120 FPS) ----

    private void SyncVisibleConversations(bool animate)
    {
        if (_engine is null) return;
        var perfStart = Stopwatch.GetTimestamp();
        var extras = _engine.ConversationExtras;
        var actions = _engine.ConversationActions;
        var noti = _engine.NotificationSettings;

        if (extras.StrangerBox.Chats > 0 && !_viewingStrangers && _activeFolderId == "all")
        {
            StrangerFolderRow.Visibility = Visibility.Visible;
            StrangerFolderIcon.Glyph = "\uE7B8";
            StrangerFolderText.Text = $"Tin nhắn từ người lạ ({extras.StrangerBox.Chats})";
            StrangerFolderSub.Text = extras.StrangerBox.UnreadMessages > 0
                ? $"{extras.StrangerBox.UnreadMessages} tin nhắn chưa đọc"
                : "Nhấn để xem các hội thoại từ người lạ";
        }
        else if (_viewingStrangers)
        {
            StrangerFolderRow.Visibility = Visibility.Visible;
            StrangerFolderIcon.Glyph = "\uE72B";
            StrangerFolderText.Text = "Quay lại danh sách chính";
            StrangerFolderSub.Text = "Đang xem hộp thư người lạ";
        }
        else
        {
            StrangerFolderRow.Visibility = Visibility.Collapsed;
        }

        var activeTab = _viewingStrangers
            ? new ChatFolderTab("strangers", "Người lạ", "\uE77B", ChatFolderKind.Strangers)
            : (_railTabs.FirstOrDefault(t => t.Id == _activeFolderId) ?? new ChatFolderTab("all", "Tất cả", "\uE8BD", ChatFolderKind.All));

        var needle = ContactsState.FoldVietnamese(_searchQuery.Trim());
        IEnumerable<ConversationSummary> source = _engine.Conversations.Where(c =>
            ChatFolderStore.MatchesTab(activeTab, c, _engine.SelfConversationId, extras, actions, noti));

        if (_subFilter == "unread")
            source = source.Where(c => c.Unread > 0 || actions.GetFlags(c.Id).HasFlag(ConversationActionFlags.UnreadMark));
        else if (_subFilter == "pinned")
            source = source.Where(c => c.Pinned || actions.IsPinned(c.Id));
        else if (_subFilter.StartsWith("lbl:", StringComparison.Ordinal))
        {
            var lid = _subFilter[4..];
            source = source.Where(c => extras.LabelByConversation.GetValueOrDefault(c.Id) == lid);
        }

        if (!string.IsNullOrEmpty(needle))
        {
            source = source.Where(c =>
                ContactsState.FoldVietnamese(c.DisplayName).Contains(needle) ||
                ContactsState.FoldVietnamese(c.PreviewLine).Contains(needle));
        }

        // Enforce strict Telegram/Zalo pin ordering everywhere: pinned always at top in exact pin priority order
        var ordered = source
            .OrderByDescending(c => c.Pinned || actions.IsPinned(c.Id))
            .ThenBy(c => (c.Pinned || actions.IsPinned(c.Id)) ? actions.GetPinRank(c.Id) : int.MaxValue)
            .ThenByDescending(c => (c.Pinned || actions.IsPinned(c.Id)) ? actions.GetPinPriority(c.Id) : long.MinValue)
            .ThenByDescending(c => c.Preview?.Date ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var selectedId = _engine.OpenConversationId;
        _renderedSelectedId = selectedId;

        var pinnedCount = ordered.Count(c => c.Pinned || actions.IsPinned(c.Id));
        var showPinnedDivider = pinnedCount > 0 && pinnedCount < ordered.Count;

        var next = new List<ConversationRowData>(ordered.Count);
        for (var idx = 0; idx < ordered.Count; idx++)
        {
            var conv = ordered[idx];
            var isPinned = conv.Pinned || actions.IsPinned(conv.Id);
            next.Add(new ConversationRowData(
                conv,
                IsSelected: conv.Id == selectedId,
                IsPinned: isPinned,
                IsMuted: noti.IsMuted(conv.Id),
                IsSelf: !string.IsNullOrEmpty(_engine.SelfConversationId) && conv.Id == _engine.SelfConversationId,
                IsMarkedUnread: actions.GetFlags(conv.Id).HasFlag(ConversationActionFlags.UnreadMark),
                Label: extras.LabelOf(conv.Id),
                IsLastPinned: showPinnedDivider && idx == pinnedCount - 1));
        }

        ActiveFolderCount.Text = next.Count > 0 ? $"· {next.Count}" : "";

        if (next.Count == 0)
        {
            _visibleRows.Clear();
            EmptyConversationsText.Text = string.IsNullOrEmpty(needle)
                ? "Chưa có hội thoại nào trong mục này"
                : "Không tìm thấy hội thoại phù hợp";
            EmptyConversationsPanel.Visibility = Visibility.Visible;
            UiPerfMonitor.RecordListSync(perfStart, 0);
            return;
        }

        EmptyConversationsPanel.Visibility = Visibility.Collapsed;

        // In-place diff against _visibleRows (zero unnecessary recycling or scroll jumps!)
        for (var i = 0; i < next.Count; i++)
        {
            var desired = next[i];
            if (i < _visibleRows.Count)
            {
                if (_visibleRows[i] != desired)
                    _visibleRows[i] = desired;
            }
            else
            {
                _visibleRows.Add(desired);
            }
        }
        while (_visibleRows.Count > next.Count)
            _visibleRows.RemoveAt(_visibleRows.Count - 1);

        UiPerfMonitor.RecordListSync(perfStart, next.Count);

        if (animate)
        {
            if (FrameRateBudget.EnableStagger)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    var cards = new List<UIElement>(8);
                    for (var i = 0; i < Math.Min(8, _visibleRows.Count); i++)
                    {
                        if (ConversationsRepeater.TryGetElement(i) is UIElement el)
                            cards.Add(el);
                    }
                    if (cards.Count > 0)
                        TelegramMotion.StaggerFadeSlideIn(cards, offsetX: 0f, offsetY: 9f, durationMs: 160, staggerMs: 18);
                });
            }
            else
            {
                TelegramMotion.FadeSlideIn(ConversationsRepeater, offsetX: 0f, offsetY: 7f, durationMs: 130);
            }
        }
    }

    private void OnConversationElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not ConversationRowCard card) return;
        if (args.Index < 0 || args.Index >= _visibleRows.Count) return;

        card.OnSelect = OnRowCardSelected;
        card.OnContextMenuRequested = OnRowContextMenuRequested;
        card.Bind(_visibleRows[args.Index], _engine?.MediaLoader);
    }

    private void OnRowCardSelected(string convId)
    {
        ShowMessagesSection();
        _engine?.OpenConversation(convId);
    }

    private void OnRowContextMenuRequested(ConversationSummary conv, FrameworkElement anchor, Windows.Foundation.Point pos)
    {
        var menu = BuildConversationContextMenu(conv);
        menu.ShowAt(anchor, pos);
    }

    private void UpdateSelectionVisuals(string? newSelectedId)
    {
        if (_renderedSelectedId == newSelectedId) return;
        var prevId = _renderedSelectedId;
        _renderedSelectedId = newSelectedId;

        for (var i = 0; i < _visibleRows.Count; i++)
        {
            var row = _visibleRows[i];
            if (row.Summary.Id == prevId && row.IsSelected)
            {
                var updated = row with { IsSelected = false };
                _visibleRows[i] = updated;
                if (ConversationsRepeater.TryGetElement(i) is ConversationRowCard c)
                    c.Bind(updated, _engine?.MediaLoader);
            }
            else if (row.Summary.Id == newSelectedId && !row.IsSelected)
            {
                var updated = row with { IsSelected = true };
                _visibleRows[i] = updated;
                if (ConversationsRepeater.TryGetElement(i) is ConversationRowCard c)
                    c.Bind(updated, _engine?.MediaLoader);
            }
        }
    }

    private void ForceRebindVisibleCards()
    {
        for (var i = 0; i < _visibleRows.Count; i++)
        {
            if (ConversationsRepeater.TryGetElement(i) is ConversationRowCard card)
                card.Bind(_visibleRows[i], _engine?.MediaLoader);
        }
    }

    private MenuFlyout BuildConversationContextMenu(ConversationSummary conv)
    {
        var menu = new MenuFlyout();
        if (_engine is null) return menu;
        var flags = _engine.ConversationActions.GetFlags(conv.Id);
        var isPinned = conv.Pinned || flags.HasFlag(ConversationActionFlags.Pinned);

        var pinItem = new MenuFlyoutItem
        {
            Text = isPinned ? "Bỏ ghim hội thoại" : "Ghim lên đầu",
            Icon = new FontIcon { Glyph = "\uE718" }
        };
        pinItem.Click += async (_, _) => await _engine.TogglePinConversationAsync(conv.Id, !isPinned);
        menu.Items.Add(pinItem);

        var readItem = new MenuFlyoutItem
        {
            Text = conv.Unread > 0 ? "Đánh dấu đã đọc" : "Đánh dấu chưa đọc",
            Icon = new FontIcon { Glyph = "\uE8C3" }
        };
        readItem.Click += async (_, _) => await _engine.MarkConversationReadAsync(conv.Id, conv.Unread > 0);
        menu.Items.Add(readItem);

        var folderSub = new MenuFlyoutSubItem
        {
            Text = "Thêm vào thư mục",
            Icon = new FontIcon { Glyph = "\uE8B7" }
        };
        foreach (var folder in _engine.Folders.CustomFolders)
        {
            var inFolder = folder.IncludedConvIds.Contains(conv.Id);
            var fi = new ToggleMenuFlyoutItem { Text = folder.Name, IsChecked = inFolder };
            var fid = folder.Id;
            fi.Click += (_, _) => _engine.Folders.ToggleConversationInFolder(fid, conv.Id);
            folderSub.Items.Add(fi);
        }
        if (_engine.Folders.CustomFolders.Count > 0)
            folderSub.Items.Add(new MenuFlyoutSeparator());
        var createFolderItem = new MenuFlyoutItem
        {
            Text = "Tạo thư mục mới với hội thoại này…",
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        createFolderItem.Click += async (_, _) =>
        {
            var draft = new CustomChatFolder
            {
                IncludeDirect = false,
                IncludeGroups = false,
                IncludedConvIds = [conv.Id]
            };
            await ShowFolderEditorDialogAsync(draft, isNew: true);
        };
        folderSub.Items.Add(createFolderItem);
        menu.Items.Add(folderSub);

        if (_engine.ConversationExtras.Labels.Count > 0)
        {
            var labelSub = new MenuFlyoutSubItem
            {
                Text = "Phân loại Zalo (Nhãn)",
                Icon = new FontIcon { Glyph = "\uE8EC" }
            };
            var currentLabelId = _engine.ConversationExtras.LabelByConversation.GetValueOrDefault(conv.Id);
            var none = new MenuFlyoutItem { Text = "Bỏ phân loại" };
            none.Click += (_, _) => _engine.SetConversationLabel(conv.Id, null);
            labelSub.Items.Add(none);
            labelSub.Items.Add(new MenuFlyoutSeparator());
            foreach (var lbl in _engine.ConversationExtras.Labels)
            {
                var li = new ToggleMenuFlyoutItem { Text = lbl.Name, IsChecked = lbl.Id == currentLabelId };
                var lid = lbl.Id;
                li.Click += (_, _) => _engine.SetConversationLabel(conv.Id, lid);
                labelSub.Items.Add(li);
            }
            menu.Items.Add(labelSub);
        }

        if (_engine.ConversationExtras.ArchivedEnabled && !flags.HasFlag(ConversationActionFlags.CannotArchive))
        {
            var isArchived = flags.HasFlag(ConversationActionFlags.Archived);
            var archItem = new MenuFlyoutItem
            {
                Text = isArchived ? "Chuyển về Ưu tiên" : "Lưu trữ (Chuyển sang Khác)",
                Icon = new FontIcon { Glyph = "\uE7B8" }
            };
            archItem.Click += async (_, _) => await _engine.ToggleArchiveConversationAsync(conv.Id, !isArchived);
            menu.Items.Add(archItem);
        }

        var muted = _engine.NotificationSettings.IsMuted(conv.Id);
        if (muted)
        {
            var unmute = new MenuFlyoutItem { Text = "Bật thông báo", Icon = new FontIcon { Glyph = "\uEA8F" } };
            unmute.Click += (_, _) => _engine.UnmuteConversation(conv.Id);
            menu.Items.Add(unmute);
        }
        else
        {
            var muteSub = new MenuFlyoutSubItem { Text = "Tắt thông báo", Icon = new FontIcon { Glyph = "\uE74F" } };
            foreach (var (text, mode) in new[] { ("Trong 1 giờ", 1), ("Trong 4 giờ", 2), ("Đến 8:00 AM", 3), ("Cho đến khi mở lại", 4) })
            {
                var mi = new MenuFlyoutItem { Text = text };
                mi.Click += (_, _) => _engine.MuteConversation(conv.Id, mode);
                muteSub.Items.Add(mi);
            }
            menu.Items.Add(muteSub);
        }

        if (!flags.HasFlag(ConversationActionFlags.CannotDelete))
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var del = new MenuFlyoutItem { Text = "Xóa hội thoại", Icon = new FontIcon { Glyph = "\uE74D" } };
            del.Click += async (_, _) => await ConfirmAndDeleteConversationAsync(conv);
            menu.Items.Add(del);
        }
        return menu;
    }

    private async Task ConfirmAndDeleteConversationAsync(ConversationSummary conv)
    {
        if (_engine is null || XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            Title = "Xóa hội thoại?",
            Content = $"Toàn bộ lịch sử trò chuyện với “{conv.DisplayName}” trên máy này sẽ bị xóa.",
            PrimaryButtonText = "Xóa hội thoại",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await _engine.DeleteConversationAsync(conv.Id);
    }

    // ---- Telegram Chat Folder Manager & Editor Dialogs ----

    private async Task ShowFolderManagerDialogAsync()
    {
        if (_engine is null || XamlRoot is null) return;

        var body = new StackPanel { Spacing = 12, Width = 440 };
        body.Children.Add(new TextBlock
        {
            Text = "Tạo các thư mục trò chuyện theo phong cách Telegram để phân loại công việc, gia đình, nhóm dự án hoặc lọc theo nhãn Zalo.",
            FontSize = 12.5,
            Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        var listStack = new StackPanel { Spacing = 6 };
        ContentDialog? dialog = null;

        void Populate()
        {
            listStack.Children.Clear();
            if (_engine.Folders.CustomFolders.Count == 0)
            {
                listStack.Children.Add(new Border
                {
                    Padding = new Thickness(14),
                    CornerRadius = new CornerRadius(10),
                    Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                    Child = new TextBlock
                    {
                        Text = "Chưa có thư mục tùy chỉnh nào. Nhấn \"Tạo thư mục mới\" bên dưới để bắt đầu.",
                        FontSize = 12.5,
                        Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                return;
            }

            foreach (var f in _engine.Folders.CustomFolders.ToList())
            {
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 8, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(new FontIcon { Glyph = f.IconGlyph, FontSize = 16, Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush") });

                var metaParts = new List<string>();
                if (f.IncludeDirect) metaParts.Add("Cá nhân");
                if (f.IncludeGroups) metaParts.Add("Nhóm");
                if (f.UnreadOnly) metaParts.Add("Chưa đọc");
                if (f.LabelIds.Count > 0) metaParts.Add($"{f.LabelIds.Count} nhãn Zalo");
                if (f.IncludedConvIds.Count > 0) metaParts.Add($"+{f.IncludedConvIds.Count} hội thoại");

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = f.Name, FontWeight = FontWeights.SemiBold, FontSize = 13.5 });
                info.Children.Add(new TextBlock
                {
                    Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : "Thủ công",
                    FontSize = 11.5,
                    Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush")
                });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                var editBtn = new Button { Content = "Sửa", FontSize = 12, Padding = new Thickness(10, 4, 10, 4) };
                var captured = f;
                editBtn.Click += async (_, _) =>
                {
                    dialog?.Hide();
                    await ShowFolderEditorDialogAsync(captured, isNew: false);
                };
                var delBtn = new Button { Content = "Xóa", FontSize = 12, Padding = new Thickness(10, 4, 10, 4) };
                delBtn.Click += (_, _) =>
                {
                    _engine.Folders.RemoveCustomFolder(captured.Id);
                    Populate();
                };
                btns.Children.Add(editBtn);
                btns.Children.Add(delBtn);
                Grid.SetColumn(btns, 2);
                row.Children.Add(btns);

                listStack.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                    Child = row
                });
            }
        }

        Populate();
        body.Children.Add(new ScrollViewer { MaxHeight = 320, Content = listStack });

        dialog = new ContentDialog
        {
            Title = "Thư mục trò chuyện",
            PrimaryButtonText = "Tạo thư mục mới",
            CloseButtonText = "Đóng",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = body
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ShowFolderEditorDialogAsync(new CustomChatFolder(), isNew: true);
    }

    private async Task ShowFolderEditorDialogAsync(CustomChatFolder folder, bool isNew = false)
    {
        if (_engine is null || XamlRoot is null) return;

        var nameBox = new TextBox
        {
            Header = "Tên thư mục",
            PlaceholderText = "Vd: Công việc, VIP, Dự án, Gia đình…",
            Text = folder.Name
        };

        var selectedGlyph = folder.IconGlyph;
        var iconPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var iconButtons = new List<(Button Btn, string Glyph)>();
        void RefreshIcons()
        {
            foreach (var (b, g) in iconButtons)
            {
                var on = g == selectedGlyph;
                b.Background = on
                    ? AvatarPalette.ThemeBrush(this, "TgAccentBrush")
                    : AvatarPalette.ThemeBrush(this, "TgSearchBgBrush");
                b.Foreground = on
                    ? new SolidColorBrush(Colors.White)
                    : AvatarPalette.ThemeBrush(this, "TgPrimaryTextBrush");
            }
        }
        foreach (var (glyph, tip) in FolderIcons)
        {
            var btn = new Button
            {
                Width = 38,
                Height = 36,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = glyph, FontSize = 16 }
            };
            ToolTipService.SetToolTip(btn, tip);
            var g = glyph;
            btn.Click += (_, _) => { selectedGlyph = g; RefreshIcons(); };
            iconButtons.Add((btn, g));
            iconPanel.Children.Add(btn);
        }
        RefreshIcons();

        var cbDirect = new CheckBox { Content = "Bao gồm trò chuyện cá nhân (1-1)", IsChecked = folder.IncludeDirect };
        var cbGroups = new CheckBox { Content = "Bao gồm nhóm chat", IsChecked = folder.IncludeGroups };
        var cbUnread = new CheckBox { Content = "Chỉ hiển thị hội thoại chưa đọc", IsChecked = folder.UnreadOnly };
        var cbNoMuted = new CheckBox { Content = "Loại trừ hội thoại đã tắt thông báo", IsChecked = folder.ExcludeMuted };

        var labelChecks = new List<(string LabelId, CheckBox Box)>();
        var labelPanel = new StackPanel { Spacing = 4 };
        if (_engine.ConversationExtras.Labels.Count > 0)
        {
            labelPanel.Children.Add(new TextBlock { Text = "Lọc theo nhãn Zalo (tùy chọn)", FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 4, 0, 2) });
            foreach (var lbl in _engine.ConversationExtras.Labels)
            {
                var cb = new CheckBox { Content = lbl.Name, IsChecked = folder.LabelIds.Contains(lbl.Id) };
                labelChecks.Add((lbl.Id, cb));
                labelPanel.Children.Add(cb);
            }
        }

        var selectedIds = folder.IncludedConvIds.ToHashSet(StringComparer.Ordinal);
        var convSearch = new TextBox { PlaceholderText = "Tìm hội thoại để thêm riêng vào thư mục…" };
        var convStack = new StackPanel { Spacing = 2 };
        void PopulateConvs(string q)
        {
            convStack.Children.Clear();
            var needle = ContactsState.FoldVietnamese(q.Trim());
            foreach (var c in _engine.Conversations
                         .Where(c => string.IsNullOrEmpty(needle) || ContactsState.FoldVietnamese(c.DisplayName).Contains(needle))
                         .Take(30))
            {
                var cb = new CheckBox { Content = c.DisplayName, IsChecked = selectedIds.Contains(c.Id), FontSize = 12.5 };
                var cid = c.Id;
                cb.Checked += (_, _) => selectedIds.Add(cid);
                cb.Unchecked += (_, _) => selectedIds.Remove(cid);
                convStack.Children.Add(cb);
            }
        }
        convSearch.TextChanged += (_, _) => PopulateConvs(convSearch.Text ?? "");
        PopulateConvs("");

        var content = new ScrollViewer
        {
            MaxHeight = 470,
            Width = 440,
            Content = new StackPanel
            {
                Spacing = 10,
                Padding = new Thickness(0, 0, 8, 4),
                Children =
                {
                    nameBox,
                    new TextBlock { Text = "Biểu tượng", FontWeight = FontWeights.SemiBold, FontSize = 12.5 },
                    iconPanel,
                    new TextBlock { Text = "Quy tắc lọc tự động", FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 4, 0, 0) },
                    cbDirect, cbGroups, cbUnread, cbNoMuted,
                    labelPanel,
                    new TextBlock { Text = "Hội thoại thêm thủ công", FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 4, 0, 0) },
                    convSearch,
                    new Border
                    {
                        Height = 140,
                        Padding = new Thickness(8, 4, 8, 4),
                        CornerRadius = new CornerRadius(8),
                        Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
                        Child = new ScrollViewer { Content = convStack }
                    }
                }
            }
        };

        var dialog = new ContentDialog
        {
            Title = isNew ? "Tạo thư mục trò chuyện mới" : $"Sửa thư mục “{folder.Name}”",
            PrimaryButtonText = "Lưu thư mục",
            CloseButtonText = "Hủy",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = content
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var finalName = (nameBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(finalName))
            {
                _engine.ShowToast("Vui lòng nhập tên cho thư mục.");
                return;
            }
            var updated = new CustomChatFolder
            {
                Id = folder.Id,
                Name = finalName,
                IconGlyph = selectedGlyph,
                IncludeDirect = cbDirect.IsChecked == true,
                IncludeGroups = cbGroups.IsChecked == true,
                UnreadOnly = cbUnread.IsChecked == true,
                ExcludeMuted = cbNoMuted.IsChecked == true,
                LabelIds = labelChecks.Where(x => x.Box.IsChecked == true).Select(x => x.LabelId).ToList(),
                IncludedConvIds = selectedIds.ToList(),
                ExcludedConvIds = folder.ExcludedConvIds.Where(id => !selectedIds.Contains(id)).ToList()
            };
            _engine.Folders.UpsertCustomFolder(updated);
            _activeFolderId = "custom:" + updated.Id;
            RebuildFolderRail();
            RebuildSubChips();
            SyncVisibleConversations(animate: true);
        }
    }

    // ---- Transfer Banner ----

    private void RefreshTransferBanner()
    {
        var t = _engine?.Transfer;
        if (t is null)
        {
            TransferBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var wasHidden = TransferBanner.Visibility != Visibility.Visible;
        TransferBanner.Visibility = Visibility.Visible;
        TransferProgressBar.Visibility = Visibility.Collapsed;
        TransferAcceptBtn.Visibility = Visibility.Visible;
        TransferDeclineBtn.Visibility = Visibility.Visible;

        switch (t.Phase)
        {
            case TransferPhase.Offer:
                TransferTitle.Text = t.Message ?? "Đồng bộ tin nhắn từ điện thoại";
                TransferDetail.Text = "Xác nhận trên Zalo điện thoại để tải lịch sử tin nhắn về máy.";
                TransferAcceptBtn.Content = "Đồng bộ ngay";
                TransferDeclineBtn.Content = "Để sau";
                break;
            case TransferPhase.WaitingForPhone:
                TransferTitle.Text = "Đang chờ xác nhận trên điện thoại…";
                TransferDetail.Text = "Mở Zalo điện thoại và nhấn Đồng ý.";
                TransferProgressBar.Visibility = Visibility.Visible;
                TransferProgressBar.IsIndeterminate = true;
                TransferAcceptBtn.Visibility = Visibility.Collapsed;
                TransferDeclineBtn.Content = "Hủy";
                break;
            case TransferPhase.Transferring:
                TransferTitle.Text = "Đang đồng bộ tin nhắn…";
                TransferDetail.Text = t.TotalConversations is > 0
                    ? $"{t.SyncedConversations}/{t.TotalConversations} cuộc trò chuyện" + (t.ReceivedMessages is > 0 ? $" · {t.ReceivedMessages} tin nhắn" : "")
                    : (t.Stage ?? "Đang nhận dữ liệu từ điện thoại…");
                TransferProgressBar.Visibility = Visibility.Visible;
                TransferProgressBar.IsIndeterminate = !t.Progress.HasValue;
                if (t.Progress.HasValue) TransferProgressBar.Value = t.Progress.Value * 100.0;
                TransferAcceptBtn.Visibility = Visibility.Collapsed;
                TransferDeclineBtn.Content = "Hủy";
                break;
            case TransferPhase.Finished:
                TransferTitle.Text = "Đã đồng bộ tin nhắn hoàn tất";
                TransferDetail.Text = t.SyncedConversations > 0 ? $"Đã tải {t.SyncedConversations} cuộc trò chuyện." : "Lịch sử tin nhắn đã sẵn sàng.";
                TransferAcceptBtn.Visibility = Visibility.Collapsed;
                TransferDeclineBtn.Content = "Đóng";
                break;
            case TransferPhase.Failed:
                TransferTitle.Text = "Đồng bộ chưa hoàn tất";
                TransferDetail.Text = t.ErrorText ?? "Vui lòng thử lại.";
                TransferAcceptBtn.Content = "Thử lại";
                TransferAcceptBtn.Visibility = t.CanRetry ? Visibility.Visible : Visibility.Collapsed;
                TransferDeclineBtn.Content = "Đóng";
                break;
        }

        if (wasHidden) TelegramMotion.FadeSlideIn(TransferBanner, offsetX: 0f, offsetY: -8f, durationMs: 165);
    }

    // ---- Section Navigation ----

    private void ShowMessagesSection()
    {
        if (_showingMessages && ChatView.Visibility == Visibility.Visible) return;
        _showingMessages = true;
        ConvListPane.Visibility = Visibility.Visible;
        ListColumn.Width = new GridLength(ComputeListColumnWidth(ActualWidth));
        ChatView.Visibility = Visibility.Visible;
        ContactsView.Visibility = Visibility.Collapsed;
        CloudView.Visibility = Visibility.Collapsed;
        TelegramMotion.FadeSlideIn(ChatView, offsetX: 8f, offsetY: 0f, durationMs: 145);
        RebuildFolderRail();
    }

    private void OnNavContacts(object sender, RoutedEventArgs e)
    {
        _showingMessages = false;
        ConvListPane.Visibility = Visibility.Collapsed;
        ListColumn.Width = new GridLength(0);
        ChatView.Visibility = Visibility.Collapsed;
        ContactsView.Visibility = Visibility.Visible;
        CloudView.Visibility = Visibility.Collapsed;
        TelegramMotion.FadeSlideIn(ContactsView, offsetX: 12f, offsetY: 0f, durationMs: 155);
        _engine?.RefreshContacts();
        RebuildFolderRail();
    }

    private void OnNavCloud(object sender, RoutedEventArgs e)
    {
        _showingMessages = false;
        ConvListPane.Visibility = Visibility.Collapsed;
        ListColumn.Width = new GridLength(0);
        ChatView.Visibility = Visibility.Collapsed;
        ContactsView.Visibility = Visibility.Collapsed;
        CloudView.Visibility = Visibility.Visible;
        TelegramMotion.FadeSlideIn(CloudView, offsetX: 12f, offsetY: 0f, durationMs: 155);
        CloudView.Activate();
        RebuildFolderRail();
    }

    private void OnOpenMyCloud(object sender, RoutedEventArgs e)
    {
        var id = _engine?.SelfConversationId ?? _engine?.Cloud.SelfId;
        if (!string.IsNullOrEmpty(id))
        {
            ShowMessagesSection();
            _engine?.OpenConversation(id);
        }
        else
        {
            OnNavCloud(sender, e);
        }
    }

    // ---- Events ----

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchInput.Text ?? "";
        ClearSearchBtn.Visibility = string.IsNullOrEmpty(_searchQuery) ? Visibility.Collapsed : Visibility.Visible;
        if (_searchDebouncer is not null) _searchDebouncer.Debounce();
        else SyncVisibleConversations(animate: false);
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchInput.Text = "";
        SearchInput.Focus(FocusState.Programmatic);
    }

    private void OnToggleStrangerFolder(object sender, TappedRoutedEventArgs e)
    {
        _viewingStrangers = !_viewingStrangers;
        RebuildFolderRail();
        RebuildSubChips();
        SyncVisibleConversations(animate: true);
    }

    private void OnQuickFilterUnread(object sender, RoutedEventArgs e) { _subFilter = "unread"; RebuildSubChips(); SyncVisibleConversations(animate: true); }
    private void OnQuickFilterPinned(object sender, RoutedEventArgs e) { _subFilter = "pinned"; RebuildSubChips(); SyncVisibleConversations(animate: true); }
    private void OnQuickFilterClear(object sender, RoutedEventArgs e) { _subFilter = "all"; RebuildSubChips(); SyncVisibleConversations(animate: true); }

    private async void OnManageFoldersClick(object sender, RoutedEventArgs e) => await ShowFolderManagerDialogAsync();
    private async void OnCreateFolderQuickClick(object sender, RoutedEventArgs e) => await ShowFolderEditorDialogAsync(new CustomChatFolder(), isNew: true);
    private async void OnEditActiveFolderClick(object sender, RoutedEventArgs e)
    {
        var tab = _railTabs.FirstOrDefault(t => t.Id == _activeFolderId);
        if (tab?.Custom is { } custom) await ShowFolderEditorDialogAsync(custom, isNew: false);
    }

    private void OnTransferAccept(object sender, RoutedEventArgs e) => _engine?.RespondToTransfer(accept: true);
    private void OnTransferDecline(object sender, RoutedEventArgs e)
    {
        if (_engine?.Transfer?.Phase is TransferPhase.Finished or TransferPhase.Failed)
            _engine.DismissTransfer();
        else
            _engine?.RespondToTransfer(accept: false);
    }

    private void OnSyncPhoneClick(object sender, RoutedEventArgs e) => _engine?.StartPhoneSync();
    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();
    private void OnQuickSwitchClick(object sender, RoutedEventArgs e) => OpenQuickSwitcherRequested?.Invoke();
    private void OnToggleThemeClick(object sender, RoutedEventArgs e) => ToggleThemeRequested?.Invoke();
}
