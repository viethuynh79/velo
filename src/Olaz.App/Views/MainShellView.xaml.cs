using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private readonly Dictionary<string, Border> _rowBorders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationSummary> _rowModels = new(StringComparer.Ordinal);
    private string? _renderedSelectedId;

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
        ActualThemeChanged += (_, _) =>
        {
            RebuildFolderRail();
            RebuildSubChips();
            RebuildConversationList();
        };
    }

    public void Bind(ZaloEngine engine, Window hostWindow)
    {
        _engine = engine;
        ChatView.Bind(engine, hostWindow);
        ContactsView.Bind(engine);
        CloudView.Bind(engine);

        engine.Conversations.CollectionChanged += (_, _) =>
        {
            RebuildFolderRail();
            RebuildConversationList();
        };
        engine.ConversationExtrasChanged += () =>
        {
            RebuildFolderRail();
            RebuildSubChips();
            RebuildConversationList();
        };
        engine.FoldersChanged += () =>
        {
            RebuildFolderRail();
            RebuildSubChips();
            RebuildConversationList();
        };
        engine.NotificationsChanged += () =>
        {
            RebuildFolderRail();
            RebuildConversationList();
        };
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
                    RebuildFolderRail();
                    break;
            }
        };

        if (engine.Profile is { } prof) MenuProfileItem.Text = prof.DisplayName;
        RefreshTransferBanner();
        RebuildFolderRail();
        RebuildSubChips();
        RebuildConversationList();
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

        FolderRailPanel.Children.Clear();
        var activeBg = AvatarPalette.ThemeBrush(this, "TgRailActiveBgBrush");
        var hoverBg = AvatarPalette.ThemeBrush(this, "TgRailHoverBrush");
        var normalFg = AvatarPalette.ThemeBrush(this, "TgRailFgBrush");
        var activeFg = AvatarPalette.ThemeBrush(this, "TgRailActiveFgBrush");
        var badgeBlue = AvatarPalette.ThemeBrush(this, "TgUnreadBadgeBrush");
        var badgeMuted = new SolidColorBrush(Color.FromArgb(255, 86, 108, 128));

        foreach (var tab in _railTabs)
        {
            var isSelected = _showingMessages && !_viewingStrangers && tab.Id == _activeFolderId;
            var (unreadTotal, unreadUnmuted) = ChatFolderStore.CountUnreadForTab(
                tab, _engine.Conversations, _engine.SelfConversationId,
                _engine.ConversationExtras, _engine.ConversationActions, _engine.NotificationSettings);

            var rootGrid = new Grid { Width = 60, Height = 54 };

            // Left pill active indicator bar (signature Telegram accent)
            if (isSelected)
            {
                rootGrid.Children.Add(new Border
                {
                    Width = 3,
                    Height = 28,
                    CornerRadius = new CornerRadius(2),
                    Background = activeFg,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                });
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
                        Foreground = new SolidColorBrush(Colors.White),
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
                Background = isSelected ? activeBg : new SolidColorBrush(Colors.Transparent),
                Child = rootGrid
            };
            ToolTipService.SetToolTip(tile, tab.Name + (unreadTotal > 0 ? $" ({unreadTotal} chưa đọc)" : ""));

            var captured = tab;
            tile.PointerEntered += (_, _) => { if (!isSelected) tile.Background = hoverBg; };
            tile.PointerExited += (_, _) => { if (!isSelected) tile.Background = new SolidColorBrush(Colors.Transparent); };
            tile.Tapped += (_, _) => SelectFolder(captured);

            if (tab.Kind == ChatFolderKind.Custom && tab.Custom is { } custom)
            {
                var ctx = new MenuFlyout();
                var editItem = new MenuFlyoutItem { Text = "Chỉnh sửa thư mục" };
                editItem.Click += async (_, _) => await ShowFolderEditorDialogAsync(custom);
                var delItem = new MenuFlyoutItem { Text = "Xóa thư mục" };
                delItem.Click += (_, _) => _engine.Folders.RemoveCustomFolder(custom.Id);
                ctx.Items.Add(editItem);
                ctx.Items.Add(delItem);
                tile.ContextFlyout = ctx;
            }

            FolderRailPanel.Children.Add(tile);
        }

        // Update Contacts icon active state
        var contactsActive = !_showingMessages && ContactsView.Visibility == Visibility.Visible;
        RailContactsIcon.Foreground = contactsActive ? activeFg : normalFg;
        RailContactsLabel.Foreground = contactsActive ? activeFg : normalFg;
    }

    private void SelectFolder(ChatFolderTab tab)
    {
        _activeFolderId = tab.Id;
        _viewingStrangers = false;
        _subFilter = "all";
        ShowMessagesSection();

        // Inform Zalo renderer when switching server-backed filters (Archived / Label / Unread)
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
        RebuildConversationList();
    }

    // ---- Sub-filter & Smart Categorization Chips ----

    private void RebuildSubChips()
    {
        if (_engine is null) return;
        SubChipsPanel.Children.Clear();

        var activeTab = _railTabs.FirstOrDefault(t => t.Id == _activeFolderId)
                        ?? new ChatFolderTab("all", "Tất cả", "\uE8BD", ChatFolderKind.All);
        ActiveFolderTitle.Text = _viewingStrangers ? "Tin nhắn từ người lạ" : activeTab.Name;
        EditCurrentFolderBtn.Visibility = !_viewingStrangers && activeTab.Kind == ChatFolderKind.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;

        AddSubChip("all", "Tất cả");
        if (activeTab.Kind != ChatFolderKind.Unread)
            AddSubChip("unread", "Chưa đọc");
        AddSubChip("pinned", "Đã ghim");

        // When inside All / Personal / Groups, offer 1-click chips for Zalo Labels too
        if (!_viewingStrangers && activeTab.Kind == ChatFolderKind.All && _engine.ConversationExtras.Labels.Count > 0)
        {
            foreach (var lbl in _engine.ConversationExtras.Labels.Take(6))
            {
                var chipKey = "lbl:" + lbl.Id;
                var chip = MakeChip(lbl.Name, _subFilter == chipKey, lbl.ColorHex);
                chip.Click += (_, _) =>
                {
                    _subFilter = _subFilter == chipKey ? "all" : chipKey;
                    RebuildSubChips();
                    RebuildConversationList();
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
            _subFilter = key;
            RebuildSubChips();
            RebuildConversationList();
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

    // ---- Conversation List ----

    private void RebuildConversationList()
    {
        if (_engine is null) return;
        var extras = _engine.ConversationExtras;
        var actions = _engine.ConversationActions;
        var noti = _engine.NotificationSettings;

        // Telegram-style Stranger Box collapsible row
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

        var list = source.ToList();
        ActiveFolderCount.Text = list.Count > 0 ? $"· {list.Count}" : "";

        _rowBorders.Clear();
        _rowModels.Clear();
        ConversationsStack.Children.Clear();

        if (list.Count == 0)
        {
            var empty = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(16, 48, 16, 16)
            };
            empty.Children.Add(new FontIcon
            {
                Glyph = "\uE8BD",
                FontSize = 28,
                Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
                Opacity = 0.5
            });
            empty.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(needle) ? "Chưa có hội thoại nào trong mục này" : "Không tìm thấy hội thoại phù hợp",
                FontSize = 13,
                Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            ConversationsStack.Children.Add(empty);
            return;
        }

        var selectedId = _engine.OpenConversationId;
        _renderedSelectedId = selectedId;
        foreach (var conv in list)
        {
            var isSelected = conv.Id == selectedId;
            var rowBorder = BuildConversationRow(conv, isSelected);
            _rowBorders[conv.Id] = rowBorder;
            _rowModels[conv.Id] = conv;
            ConversationsStack.Children.Add(rowBorder);
        }
    }

    private Border BuildConversationRow(ConversationSummary conv, bool isSelected)
    {
        var isPinned = conv.Pinned || (_engine?.ConversationActions.IsPinned(conv.Id) == true);
        var isMuted = _engine?.NotificationSettings.IsMuted(conv.Id) == true;
        var isSelf = !string.IsNullOrEmpty(_engine?.SelfConversationId) && conv.Id == _engine.SelfConversationId;
        var isMarkedUnread = _engine?.ConversationActions.GetFlags(conv.Id).HasFlag(ConversationActionFlags.UnreadMark) == true;
        var label = _engine?.ConversationExtras.LabelOf(conv.Id);

        var row = new Grid { ColumnSpacing = 11, Padding = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 46px Crisp Telegram Circle Avatar
        var avatar = AvatarPalette.BuildCircleAvatar(
            conv.Id,
            isSelf ? "Cloud của tôi" : conv.DisplayName,
            size: 46,
            avatarUrl: conv.AvatarUrl,
            mediaLoader: _engine?.MediaLoader,
            isSelfCloud: isSelf);
        row.Children.Add(avatar);

        var right = new Grid { RowSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var whiteBrush = new SolidColorBrush(Colors.White);
        var whiteSubBrush = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255));
        var primaryBrush = isSelected ? whiteBrush : AvatarPalette.ThemeBrush(this, "TgPrimaryTextBrush");
        var secondaryBrush = isSelected ? whiteSubBrush : AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush");
        var accentBrush = isSelected ? whiteBrush : AvatarPalette.ThemeBrush(this, "TgAccentBrush");

        // Row 0: [Group icon] DisplayName [Mute icon] ---- [Checkmarks] Time
        var topRow = new Grid { ColumnSpacing = 5 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (conv.IsGroup)
        {
            titleStack.Children.Add(new FontIcon
            {
                Glyph = "\uE902",
                FontSize = 12,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        titleStack.Children.Add(new TextBlock
        {
            Text = isSelf ? "Cloud của tôi" : conv.DisplayName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        if (isMuted)
        {
            titleStack.Children.Add(new FontIcon
            {
                Glyph = "\uE74F",
                FontSize = 11,
                Foreground = secondaryBrush,
                Opacity = 0.75,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        topRow.Children.Add(titleStack);

        var timeStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        if (conv.Preview?.FromMe == true)
        {
            timeStack.Children.Add(new TextBlock
            {
                Text = "✓✓",
                FontSize = 10.5,
                Foreground = isSelected ? whiteBrush : AvatarPalette.ThemeBrush(this, "TgOutMetaBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        timeStack.Children.Add(new TextBlock
        {
            Text = conv.TimeLabel,
            FontSize = 11.5,
            Foreground = secondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(timeStack, 1);
        topRow.Children.Add(timeStack);
        right.Children.Add(topRow);

        // Row 1: [Label dot] [Bạn:] Preview ---- [Pin / Unread pill]
        var bottomRow = new Grid { ColumnSpacing = 6 };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var previewStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (label is not null)
        {
            var tagColor = AvatarPalette.ParseHexColor(label.ColorHex, Color.FromArgb(255, 51, 144, 236));
            previewStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 0.5, 5, 1),
                Background = isSelected
                    ? new SolidColorBrush(Color.FromArgb(55, 255, 255, 255))
                    : new SolidColorBrush(Color.FromArgb(36, tagColor.R, tagColor.G, tagColor.B)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = label.Name,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isSelected ? whiteBrush : new SolidColorBrush(tagColor)
                }
            });
        }

        if (conv.Preview?.FromMe == true)
        {
            previewStack.Children.Add(new TextBlock
            {
                Text = "Bạn:",
                FontSize = 12.5,
                Foreground = accentBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        previewStack.Children.Add(new TextBlock
        {
            Text = conv.Preview?.Text ?? "",
            FontSize = 12.5,
            Foreground = secondaryBrush,
            FontWeight = (conv.Unread > 0 || isMarkedUnread) && !isSelected ? FontWeights.Medium : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        });
        bottomRow.Children.Add(previewStack);

        var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (isPinned && conv.Unread == 0 && !isMarkedUnread)
        {
            rightMeta.Children.Add(new FontIcon
            {
                Glyph = "\uE718",
                FontSize = 12,
                Foreground = secondaryBrush,
                Opacity = 0.75,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (conv.Unread > 0 || isMarkedUnread)
        {
            var badgeBg = isSelected
                ? whiteBrush
                : AvatarPalette.ThemeBrush(this, isMuted ? "TgMutedBadgeBrush" : "TgUnreadBadgeBrush");
            var badgeFg = isSelected
                ? AvatarPalette.ThemeBrush(this, "TgRowSelectedBrush")
                : whiteBrush;
            rightMeta.Children.Add(new Border
            {
                Background = badgeBg,
                CornerRadius = new CornerRadius(10),
                MinWidth = 20,
                Height = 20,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = conv.Unread > 0 ? conv.UnreadBadge : " ",
                    Foreground = badgeFg,
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        Grid.SetColumn(rightMeta, 1);
        bottomRow.Children.Add(rightMeta);

        Grid.SetRow(bottomRow, 1);
        right.Children.Add(bottomRow);
        Grid.SetColumn(right, 1);
        row.Children.Add(right);

        Brush DefaultBg() => isSelected
            ? AvatarPalette.ThemeBrush(this, "TgRowSelectedBrush")
            : (isPinned ? AvatarPalette.ThemeBrush(this, "TgRowPinnedBgBrush") : new SolidColorBrush(Colors.Transparent));

        var border = new Border
        {
            Tag = conv.Id,
            CornerRadius = new CornerRadius(10),
            Background = DefaultBg(),
            Child = row,
            ContextFlyout = BuildConversationContextMenu(conv)
        };

        border.PointerEntered += (_, _) =>
        {
            if (_engine?.OpenConversationId != conv.Id)
                border.Background = AvatarPalette.ThemeBrush(this, "TgRowHoverBrush");
        };
        border.PointerExited += (_, _) =>
        {
            if (_engine?.OpenConversationId != conv.Id)
                border.Background = isPinned
                    ? AvatarPalette.ThemeBrush(this, "TgRowPinnedBgBrush")
                    : new SolidColorBrush(Colors.Transparent);
        };
        border.Tapped += (_, _) =>
        {
            ShowMessagesSection();
            _engine?.OpenConversation(conv.Id);
        };

        return border;
    }

    private void UpdateSelectionVisuals(string? newSelectedId)
    {
        // Re-render only the rows whose selected state flipped (zero full-list flicker!)
        if (_engine is null || _renderedSelectedId == newSelectedId) return;
        var prevId = _renderedSelectedId;
        _renderedSelectedId = newSelectedId;

        foreach (var id in new[] { prevId, newSelectedId })
        {
            if (string.IsNullOrEmpty(id)) continue;
            if (!_rowBorders.TryGetValue(id, out var oldBorder) || !_rowModels.TryGetValue(id, out var conv)) continue;
            var idx = ConversationsStack.Children.IndexOf(oldBorder);
            if (idx < 0) continue;
            var replacement = BuildConversationRow(conv, isSelected: id == newSelectedId);
            _rowBorders[id] = replacement;
            ConversationsStack.Children[idx] = replacement;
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

        // Custom Telegram Folders submenu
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

        // Zalo Native Labels submenu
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
            del.Click += async (_, _) => await _engine.DeleteConversationAsync(conv.Id);
            menu.Items.Add(del);
        }
        return menu;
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

        // Optional Zalo Labels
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

        // Manual conversations picker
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
            RebuildConversationList();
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
    }

    // ---- Section Navigation ----

    private void ShowMessagesSection()
    {
        _showingMessages = true;
        ConvListPane.Visibility = Visibility.Visible;
        ListColumn.Width = new GridLength(338);
        ChatView.Visibility = Visibility.Visible;
        ContactsView.Visibility = Visibility.Collapsed;
        CloudView.Visibility = Visibility.Collapsed;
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
        RebuildConversationList();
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
        RebuildConversationList();
    }

    private void OnQuickFilterUnread(object sender, RoutedEventArgs e) { _subFilter = "unread"; RebuildSubChips(); RebuildConversationList(); }
    private void OnQuickFilterPinned(object sender, RoutedEventArgs e) { _subFilter = "pinned"; RebuildSubChips(); RebuildConversationList(); }
    private void OnQuickFilterClear(object sender, RoutedEventArgs e) { _subFilter = "all"; RebuildSubChips(); RebuildConversationList(); }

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
