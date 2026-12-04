using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Olaz.Core.Runtime;
using Windows.UI;

namespace Olaz.App.Helpers;

/// <summary>
/// Deterministic Telegram Desktop peer color palette, initials generator, and Zalo hex color parser.
/// Gives every contact/group without an avatar photo a vibrant, balanced Telegram circle avatar,
/// and colors group sender names cleanly.
/// </summary>
public static class AvatarPalette
{
    // Authentic Telegram Desktop 7-color peer accent palette (crisp on both Light & Night themes)
    private static readonly (Color Bg, Color NameLight, Color NameDark)[] Peers =
    [
        (Color.FromArgb(255, 225, 112, 118), Color.FromArgb(255, 204, 68, 75),  Color.FromArgb(255, 239, 136, 141)), // Red
        (Color.FromArgb(255, 240, 152, 85),  Color.FromArgb(255, 198, 107, 36), Color.FromArgb(255, 250, 174, 116)), // Orange
        (Color.FromArgb(255, 149, 130, 226), Color.FromArgb(255, 123, 97, 212), Color.FromArgb(255, 176, 161, 240)), // Violet
        (Color.FromArgb(255, 108, 194, 96),  Color.FromArgb(255, 62, 148, 52),  Color.FromArgb(255, 127, 212, 112)), // Green
        (Color.FromArgb(255, 76, 185, 191),  Color.FromArgb(255, 36, 138, 145), Color.FromArgb(255, 110, 209, 214)), // Cyan
        (Color.FromArgb(255, 86, 162, 226),  Color.FromArgb(255, 38, 120, 196), Color.FromArgb(255, 112, 184, 244)), // Blue
        (Color.FromArgb(255, 234, 118, 168), Color.FromArgb(255, 196, 62, 124), Color.FromArgb(255, 244, 142, 186)), // Pink
    ];

    public static int BucketFor(string? key)
    {
        if (string.IsNullOrEmpty(key)) return 5;
        unchecked
        {
            uint hash = 2166136261;
            foreach (var ch in key)
            {
                hash ^= ch;
                hash *= 16777619;
            }
            return (int)(hash % (uint)Peers.Length);
        }
    }

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = new();
    private static readonly SolidColorBrush WhiteCachedBrush = new(Colors.White);
    private static readonly SolidColorBrush TransparentCachedBrush = new(Colors.Transparent);

    public static SolidColorBrush CachedBrush(Color color)
    {
        if (BrushCache.TryGetValue(color, out var hit)) return hit;
        var created = new SolidColorBrush(color);
        if (BrushCache.Count < 256) BrushCache[color] = created;
        return created;
    }

    public static SolidColorBrush AvatarBrush(string? key) => CachedBrush(Peers[BucketFor(key)].Bg);

    public static SolidColorBrush SenderNameBrush(string? key, bool isDark)
    {
        var p = Peers[BucketFor(key)];
        return CachedBrush(isDark ? p.NameDark : p.NameLight);
    }

    public static string Initials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
            return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    public static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var s = hex.Trim().TrimStart('#');
        try
        {
            if (s.Length == 6)
            {
                return Color.FromArgb(
                    255,
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16));
            }
            if (s.Length == 8)
            {
                return Color.FromArgb(
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16),
                    Convert.ToByte(s[6..8], 16));
            }
        }
        catch { }
        return fallback;
    }

    public static SolidColorBrush BrushFromHex(string? hex, Color fallback) => CachedBrush(ParseHexColor(hex, fallback));

    /// <summary>
    /// Creates a crisp Telegram-style circular avatar with a deterministic vibrant peer color
    /// and centered initials, seamlessly overlaid with the loaded photo when available.
    /// </summary>
    public static Grid BuildCircleAvatar(
        string? colorKey,
        string displayName,
        double size,
        string? avatarUrl,
        MediaLoader? mediaLoader,
        bool isSelfCloud = false,
        bool showOnlineDot = false)
    {
        var root = new Grid { Width = size, Height = size };

        var circle = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2.0),
            Background = isSelfCloud
                ? new SolidColorBrush(Color.FromArgb(255, 51, 144, 236))
                : AvatarBrush(colorKey)
        };

        if (isSelfCloud)
        {
            circle.Child = new FontIcon
            {
                Glyph = "\uE8A4", // Saved bookmark/cloud
                FontSize = size * 0.44,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            circle.Child = new TextBlock
            {
                Text = Initials(displayName),
                FontSize = Math.Max(11, size * 0.36),
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        root.Children.Add(circle);

        if (!isSelfCloud && !string.IsNullOrEmpty(avatarUrl))
        {
            var decodePx = (int)Math.Ceiling(size * 1.5);
            var cached = ImageCacheHelper.TryGetCached(avatarUrl, decodePx);
            if (cached is not null)
            {
                root.Children.Add(new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = new ImageBrush { ImageSource = cached, Stretch = Stretch.UniformToFill }
                });
            }
            else
            {
                var photoEllipse = new Ellipse { Width = size, Height = size, Visibility = Visibility.Collapsed };
                root.Children.Add(photoEllipse);
                _ = LoadPhotoIntoEllipseAsync(photoEllipse, avatarUrl, mediaLoader, decodePx);
            }
        }

        if (showOnlineDot)
        {
            var dotSize = Math.Max(10, size * 0.26);
            root.Children.Add(new Border
            {
                Width = dotSize,
                Height = dotSize,
                CornerRadius = new CornerRadius(dotSize / 2.0),
                Background = new SolidColorBrush(Color.FromArgb(255, 77, 205, 94)),
                BorderBrush = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(1.8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            });
        }

        return root;
    }

    private static async Task LoadPhotoIntoEllipseAsync(Ellipse target, string url, MediaLoader? loader, int decodePx)
    {
        var src = await ImageCacheHelper.LoadUrlAsync(url, loader, decodePx);
        if (src is null) return;
        target.Fill = new ImageBrush { ImageSource = src, Stretch = Stretch.UniformToFill };
        target.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Resolves a theme-aware <see cref="Brush"/> from <c>App.xaml</c>'s <c>ThemeDictionaries</c>
    /// respecting the element's live <see cref="FrameworkElement.ActualTheme"/> (even when toggled in-app).
    /// </summary>
    public static Brush ThemeBrush(FrameworkElement? context, string key)
    {
        var isDark = context?.ActualTheme == ElementTheme.Dark;
        var themeKey = isDark ? "Dark" : "Light";
        var appRes = Application.Current.Resources;

        if (appRes.ThemeDictionaries.TryGetValue(themeKey, out var dictObj) &&
            dictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(key, out var themedVal) &&
            themedVal is Brush themedBrush)
        {
            return themedBrush;
        }

        if (appRes.TryGetValue(key, out var val) && val is Brush b)
            return b;

        return new SolidColorBrush(Colors.Transparent);
    }
}
