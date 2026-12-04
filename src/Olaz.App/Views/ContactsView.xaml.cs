using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Olaz.App.Helpers;
using Olaz.App.Host;
using Olaz.Core.Models;

namespace Olaz.App.Views;

public sealed partial class ContactsView : UserControl
{
    private enum ContactEntryKind { Header, Empty, Peer, RequestReceived, RequestSent }

    private sealed record ContactEntry(
        ContactEntryKind Kind,
        string Id,
        string Title,
        string Subtitle,
        string? AvatarUrl,
        bool Online);

    private sealed class ContactElementFactory : IElementFactory
    {
        private readonly Stack<Grid> _pool = new();
        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new Grid();
        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is Grid g) { g.Children.Clear(); g.Tag = null; _pool.Push(g); }
        }
    }

    private ZaloEngine? _engine;
    private string _query = "";
    private string _activeTab = "friends"; // friends | groups | requests | find
    private readonly ObservableCollection<ContactEntry> _entries = [];
    private readonly ContactElementFactory _factory = new();
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

    public ContactsView()
    {
        InitializeComponent();
        ContactsRepeater.ItemTemplate = _factory;
        ContactsRepeater.ItemsSource = _entries;
        ActualThemeChanged += (_, _) => Rebuild();
    }

    public void Bind(ZaloEngine engine)
    {
        _engine = engine;
        engine.ContactsChanged += Rebuild;
        Rebuild();
    }

    private void RebuildTabs()
    {
        TabsPanel.Children.Clear();
        var c = _engine?.Contacts;
        var items = new (string Key, string Label)[]
        {
            ("friends", c is not null ? $"Bạn bè ({c.Friends.Count})" : "Bạn bè"),
            ("groups", c is not null ? $"Nhóm ({c.Groups.Count})" : "Nhóm"),
            ("requests", c is { PendingRequestCount: > 0 } ? $"Lời mời ({c.PendingRequestCount})" : "Lời mời"),
            ("find", "Thêm bạn (SĐT)")
        };

        foreach (var (key, label) in items)
        {
            var active = _activeTab == key;
            var btn = new Button
            {
                Style = (Style)Application.Current.Resources["TgChipButtonStyle"],
                Background = AvatarPalette.ThemeBrush(this, active ? "TgChipActiveBgBrush" : "TgChipBgBrush"),
                Foreground = AvatarPalette.ThemeBrush(this, active ? "TgChipActiveFgBrush" : "TgChipFgBrush"),
                Content = label
            };
            var k = key;
            btn.Click += (_, _) =>
            {
                _activeTab = k;
                Rebuild();
                TelegramMotion.FadeSlideIn(ListScroller, 0f, 6f, 130);
            };
            TabsPanel.Children.Add(btn);
        }
    }

    private void Rebuild()
    {
        RebuildTabs();
        if (_engine is null) return;
        var c = _engine.Contacts;

        var isFind = _activeTab == "find";
        FindPhonePanel.Visibility = isFind ? Visibility.Visible : Visibility.Collapsed;
        ListScroller.Visibility = isFind ? Visibility.Collapsed : Visibility.Visible;
        FilterBarHost.Visibility = isFind || _activeTab == "requests" ? Visibility.Collapsed : Visibility.Visible;

        if (isFind)
        {
            RenderPhoneSearch(c);
            return;
        }

        var next = new List<ContactEntry>();
        var needle = ContactsState.FoldVietnamese(_query.Trim());

        if (_activeTab == "friends")
        {
            var friends = c.Friends
                .Where(f => string.IsNullOrEmpty(needle) || f.SortKey.Contains(needle))
                .OrderBy(f => f.Section == "#" ? "ZZZ" : f.Section)
                .ThenBy(f => f.SortKey)
                .ToList();

            if (friends.Count == 0)
            {
                next.Add(new ContactEntry(ContactEntryKind.Empty, "", c.FriendsLoaded ? "Không tìm thấy bạn bè phù hợp." : "Đang tải danh sách bạn bè…", "", null, false));
            }
            else
            {
                string? lastSec = null;
                foreach (var f in friends)
                {
                    if (f.Section != lastSec)
                    {
                        lastSec = f.Section;
                        next.Add(new ContactEntry(ContactEntryKind.Header, lastSec, lastSec, "", null, false));
                    }
                    next.Add(new ContactEntry(ContactEntryKind.Peer, f.Id, f.Name, f.Online ? "Đang hoạt động" : f.ZaloName, f.AvatarUrl, f.Online));
                }
            }
        }
        else if (_activeTab == "groups")
        {
            var groups = c.Groups
                .Where(g => string.IsNullOrEmpty(needle) || g.SortKey.Contains(needle))
                .OrderBy(g => g.SortKey)
                .ToList();

            if (groups.Count == 0)
                next.Add(new ContactEntry(ContactEntryKind.Empty, "", c.GroupsLoaded ? "Chưa có nhóm nào." : "Đang tải danh sách nhóm…", "", null, false));
            else
                foreach (var g in groups)
                    next.Add(new ContactEntry(ContactEntryKind.Peer, g.Id, g.Name, $"{g.Members} thành viên", g.AvatarUrl, false));
        }
        else if (_activeTab == "requests")
        {
            next.Add(new ContactEntry(ContactEntryKind.Header, "rec", $"Lời mời đã nhận ({c.Received.Count})", "", null, false));
            if (c.Received.Count == 0)
                next.Add(new ContactEntry(ContactEntryKind.Empty, "", "Không có lời mời kết bạn nào.", "", null, false));
            else
                foreach (var req in c.Received)
                    next.Add(new ContactEntry(ContactEntryKind.RequestReceived, req.Id, req.Name, req.Message, req.AvatarUrl, false));

            next.Add(new ContactEntry(ContactEntryKind.Header, "sent", $"Lời mời đã gửi ({c.Sent.Count})", "", null, false));
            if (c.Sent.Count == 0)
                next.Add(new ContactEntry(ContactEntryKind.Empty, "", "Chưa gửi lời mời nào.", "", null, false));
            else
                foreach (var req in c.Sent)
                    next.Add(new ContactEntry(ContactEntryKind.RequestSent, req.Id, req.Name, req.Message, req.AvatarUrl, false));
        }

        // In-place diff for smooth virtualized updates
        for (var i = 0; i < next.Count; i++)
        {
            if (i < _entries.Count)
            {
                if (_entries[i] != next[i]) _entries[i] = next[i];
            }
            else
            {
                _entries.Add(next[i]);
            }
        }
        while (_entries.Count > next.Count)
            _entries.RemoveAt(_entries.Count - 1);
    }

    private void OnContactElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Grid slot) return;
        if (args.Index < 0 || args.Index >= _entries.Count) return;

        var entry = _entries[args.Index];
        if (ReferenceEquals(slot.Tag, entry) && slot.Children.Count > 0) return;

        slot.Tag = entry;
        slot.Children.Clear();

        FrameworkElement visual = entry.Kind switch
        {
            ContactEntryKind.Header => new TextBlock
            {
                Text = entry.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush"),
                Margin = new Thickness(12, 12, 0, 4)
            },
            ContactEntryKind.Empty => new TextBlock
            {
                Text = entry.Title,
                FontSize = 13,
                Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
                Margin = new Thickness(12, 8, 0, 8)
            },
            ContactEntryKind.Peer => BuildContactRow(entry),
            ContactEntryKind.RequestReceived => BuildRequestRow(entry, isReceived: true),
            ContactEntryKind.RequestSent => BuildRequestRow(entry, isReceived: false),
            _ => new Border()
        };
        slot.Children.Add(visual);
    }

    private FrameworkElement BuildContactRow(ContactEntry entry)
    {
        var grid = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(AvatarPalette.BuildCircleAvatar(entry.Id, entry.Title, 42, entry.AvatarUrl, _engine?.MediaLoader, showOnlineDot: entry.Online));

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = entry.Title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = AvatarPalette.ThemeBrush(this, "TgPrimaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrEmpty(entry.Subtitle))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = entry.Subtitle,
                FontSize = 12,
                Foreground = entry.Online
                    ? AvatarPalette.ThemeBrush(this, "TgAccentBrush")
                    : AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = TransparentBrush,
            Child = grid
        };
        var id = entry.Id;
        row.PointerEntered += (_, _) => row.Background = AvatarPalette.ThemeBrush(this, "TgRowHoverBrush");
        row.PointerExited += (_, _) => row.Background = TransparentBrush;
        row.Tapped += (_, _) => _engine?.OpenConversation(id);
        return row;
    }

    private FrameworkElement BuildRequestRow(ContactEntry entry, bool isReceived)
    {
        var grid = new Grid { Padding = new Thickness(12, 10, 12, 10), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(AvatarPalette.BuildCircleAvatar(entry.Id, entry.Title, 44, entry.AvatarUrl, _engine?.MediaLoader));

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        stack.Children.Add(new TextBlock { Text = entry.Title, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        if (!string.IsNullOrEmpty(entry.Subtitle))
            stack.Children.Add(new TextBlock { Text = entry.Subtitle, FontSize = 12, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var rid = entry.Id;
        if (isReceived)
        {
            var accept = new Button { Content = "Đồng ý", Style = (Style)Application.Current.Resources["AccentButtonStyle"], CornerRadius = new CornerRadius(8) };
            accept.Click += (_, _) => _engine?.AcceptFriendRequest(rid);
            var decline = new Button { Content = "Từ chối", CornerRadius = new CornerRadius(8) };
            decline.Click += (_, _) => _engine?.DeclineFriendRequest(rid);
            actions.Children.Add(accept);
            actions.Children.Add(decline);
        }
        else
        {
            var cancel = new Button { Content = "Thu hồi", CornerRadius = new CornerRadius(8) };
            cancel.Click += (_, _) => _engine?.CancelFriendRequest(rid);
            actions.Children.Add(cancel);
        }
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = AvatarPalette.ThemeBrush(this, "TgSearchBgBrush"),
            Margin = new Thickness(4, 2, 4, 2),
            Child = grid
        };
    }

    private void RenderPhoneSearch(ContactsState c)
    {
        PhoneSearchStatus.Text = c.SearchStatus switch
        {
            "searching" => "Đang tìm kiếm…",
            "error" => c.SearchError ?? "Không tìm thấy người dùng.",
            _ => ""
        };
        if (c.SearchStatus == "found" && c.FoundUser is { } u)
        {
            FoundUserCard.Visibility = Visibility.Visible;
            FoundName.Text = u.Name;
            FoundBio.Text = string.IsNullOrEmpty(u.Bio) ? u.ZaloName : u.Bio;
            FoundAvatarHost.Children.Clear();
            FoundAvatarHost.Children.Add(AvatarPalette.BuildCircleAvatar(u.Id, u.Name, 48, u.AvatarUrl, _engine?.MediaLoader));
            GreetingBox.Text = string.IsNullOrEmpty(u.DefaultMessage) ? "Xin chào, mình kết bạn nhé!" : u.DefaultMessage;
            SendReqBtn.Visibility = !u.IsFriend && !u.IsSelf && !u.Requested ? Visibility.Visible : Visibility.Collapsed;
            GreetingBox.Visibility = SendReqBtn.Visibility;
        }
        else
        {
            FoundUserCard.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _engine?.RefreshContacts();
    private void OnFilterChanged(object sender, TextChangedEventArgs e) { _query = FilterBox.Text ?? ""; Rebuild(); }
    private void OnSearchPhoneClick(object sender, RoutedEventArgs e) { if (!string.IsNullOrWhiteSpace(PhoneInput.Text)) _engine?.FindFriendByPhone(PhoneInput.Text); }
    private void OnSendRequestClick(object sender, RoutedEventArgs e) { if (_engine?.Contacts.FoundUser is { } u) _engine.SendFriendRequest(u.Id, GreetingBox.Text); }
    private void OnMessageFoundClick(object sender, RoutedEventArgs e) { if (_engine?.Contacts.FoundUser is { } u) _engine.OpenConversation(u.Id); }
}
