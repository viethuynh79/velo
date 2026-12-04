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
    private ZaloEngine? _engine;
    private string _query = "";
    private string _activeTab = "friends"; // friends | groups | requests | find

    public ContactsView()
    {
        InitializeComponent();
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
            btn.Click += (_, _) => { _activeTab = k; Rebuild(); };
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

        ItemsStack.Children.Clear();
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
                ItemsStack.Children.Add(EmptyText(c.FriendsLoaded ? "Không tìm thấy bạn bè phù hợp." : "Đang tải danh sách bạn bè…"));
                return;
            }

            string? lastSec = null;
            foreach (var f in friends)
            {
                if (f.Section != lastSec)
                {
                    lastSec = f.Section;
                    ItemsStack.Children.Add(new TextBlock
                    {
                        Text = lastSec,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush"),
                        Margin = new Thickness(12, 12, 0, 4)
                    });
                }
                ItemsStack.Children.Add(BuildContactRow(f.Id, f.Name, f.Online ? "Đang hoạt động" : f.ZaloName, f.AvatarUrl, f.Online, () => _engine.OpenConversation(f.Id)));
            }
        }
        else if (_activeTab == "groups")
        {
            var groups = c.Groups
                .Where(g => string.IsNullOrEmpty(needle) || g.SortKey.Contains(needle))
                .OrderBy(g => g.SortKey)
                .ToList();

            if (groups.Count == 0)
            {
                ItemsStack.Children.Add(EmptyText(c.GroupsLoaded ? "Chưa có nhóm nào." : "Đang tải danh sách nhóm…"));
                return;
            }

            foreach (var g in groups)
                ItemsStack.Children.Add(BuildContactRow(g.Id, g.Name, $"{g.Members} thành viên", g.AvatarUrl, false, () => _engine.OpenConversation(g.Id)));
        }
        else if (_activeTab == "requests")
        {
            ItemsStack.Children.Add(new TextBlock
            {
                Text = $"Lời mời đã nhận ({c.Received.Count})",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush"),
                Margin = new Thickness(8, 8, 0, 6)
            });
            if (c.Received.Count == 0) ItemsStack.Children.Add(EmptyText("Không có lời mời kết bạn nào."));
            foreach (var req in c.Received)
                ItemsStack.Children.Add(BuildRequestRow(req, isReceived: true));

            ItemsStack.Children.Add(new TextBlock
            {
                Text = $"Lời mời đã gửi ({c.Sent.Count})",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = AvatarPalette.ThemeBrush(this, "TgAccentBrush"),
                Margin = new Thickness(8, 16, 0, 6)
            });
            if (c.Sent.Count == 0) ItemsStack.Children.Add(EmptyText("Chưa gửi lời mời nào."));
            foreach (var req in c.Sent)
                ItemsStack.Children.Add(BuildRequestRow(req, isReceived: false));
        }
    }

    private FrameworkElement BuildContactRow(string id, string title, string subtitle, string? avatarUrl, bool online, Action onOpen)
    {
        var grid = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(AvatarPalette.BuildCircleAvatar(id, title, 42, avatarUrl, _engine?.MediaLoader, showOnlineDot: online));

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = AvatarPalette.ThemeBrush(this, "TgPrimaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrEmpty(subtitle))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                Foreground = online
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
            Background = new SolidColorBrush(Colors.Transparent),
            Child = grid
        };
        row.PointerEntered += (_, _) => row.Background = AvatarPalette.ThemeBrush(this, "TgRowHoverBrush");
        row.PointerExited += (_, _) => row.Background = new SolidColorBrush(Colors.Transparent);
        row.Tapped += (_, _) => onOpen();
        return row;
    }

    private FrameworkElement BuildRequestRow(FriendRequestItem req, bool isReceived)
    {
        var grid = new Grid { Padding = new Thickness(12, 10, 12, 10), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(AvatarPalette.BuildCircleAvatar(req.Id, req.Name, 44, req.AvatarUrl, _engine?.MediaLoader));

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        stack.Children.Add(new TextBlock { Text = req.Name, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        if (!string.IsNullOrEmpty(req.Message))
            stack.Children.Add(new TextBlock { Text = req.Message, FontSize = 12, Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (isReceived)
        {
            var accept = new Button { Content = "Đồng ý", Style = (Style)Application.Current.Resources["AccentButtonStyle"], CornerRadius = new CornerRadius(8) };
            accept.Click += (_, _) => _engine?.AcceptFriendRequest(req.Id);
            var decline = new Button { Content = "Từ chối", CornerRadius = new CornerRadius(8) };
            decline.Click += (_, _) => _engine?.DeclineFriendRequest(req.Id);
            actions.Children.Add(accept);
            actions.Children.Add(decline);
        }
        else
        {
            var cancel = new Button { Content = "Thu hồi", CornerRadius = new CornerRadius(8) };
            cancel.Click += (_, _) => _engine?.CancelFriendRequest(req.Id);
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

    private TextBlock EmptyText(string text) => new()
    {
        Text = text,
        FontSize = 13,
        Foreground = AvatarPalette.ThemeBrush(this, "TgSecondaryTextBrush"),
        Margin = new Thickness(12, 8, 0, 8)
    };

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _engine?.RefreshContacts();
    private void OnFilterChanged(object sender, TextChangedEventArgs e) { _query = FilterBox.Text ?? ""; Rebuild(); }
    private void OnSearchPhoneClick(object sender, RoutedEventArgs e) { if (!string.IsNullOrWhiteSpace(PhoneInput.Text)) _engine?.FindFriendByPhone(PhoneInput.Text); }
    private void OnSendRequestClick(object sender, RoutedEventArgs e) { if (_engine?.Contacts.FoundUser is { } u) _engine.SendFriendRequest(u.Id, GreetingBox.Text); }
    private void OnMessageFoundClick(object sender, RoutedEventArgs e) { if (_engine?.Contacts.FoundUser is { } u) _engine.OpenConversation(u.Id); }
}
