using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Theme;

namespace Temno.App.Controls.Shared;

/// <summary>
/// Data payload for a model picker row rendered through a <see cref="DataTemplate"/> (such as
/// <see cref="ComboBox"/> items, where WinUI instantiates separate visuals for the closed face
/// and dropdown list).
/// </summary>
public sealed class ProviderMarkOption
{
    public ProviderMarkOption(string label, string? markKey)
    {
        Label = label;
        MarkKey = ProviderMarks.NormalizeKey(markKey);
        IconSource = ProviderMarks.TryGetBitmap(MarkKey);
    }

    public string Label { get; }
    public string MarkKey { get; }
    public ImageSource? IconSource { get; }
    public Visibility ImageVisibility => IconSource is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackVisibility => IconSource is null ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// Third-party creator and model-family brand marks for hosted chat, Settings, and generation pickers.
/// Kept strictly separate from MIT Microsoft Fluent UI icons in <see cref="Icons"/>; brand assets under
/// <c>Assets/providers/</c> are third-party trademarks displayed solely for nominative identification
/// of their respective models.
/// </summary>
public static class ProviderMarks
{
    private static readonly HashSet<string> KnownKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "anthropic", "openai", "google", "meta", "moonshotai", "x-ai", "z-ai",
        "bytedance", "wan", "happyhorse", "kling", "flux", "microsoft",
        "krea", "ideogram", "recraft", "ltx", "luma", "veed",
        "elevenlabs", "minimax", "sonilo", "mirelo", "topaz", "flashvsr",
    };

    private static readonly Dictionary<string, BitmapImage> BitmapCache = new(StringComparer.Ordinal);

    public static string NormalizeKey(string? markKey)
    {
        if (string.IsNullOrWhiteSpace(markKey))
            return "";
        var normalized = markKey.Trim().ToLowerInvariant();
        return KnownKeys.Contains(normalized) ? normalized : "";
    }

    public static bool HasPackagedMark(string? markKey) => NormalizeKey(markKey).Length > 0;

    /// <summary>
    /// Cached full-resolution (4x, 56x56 px) <see cref="BitmapImage"/> for a packaged provider PNG, or
    /// <c>null</c> when no mark exists for <paramref name="markKey"/> (callers show the neutral monochrome
    /// fallback). Keeping the 4x texture un-clamped prevents 100%-DPI decode blur when a control builds
    /// its menu or button before attaching to a 150%/200% display, and stays sharp across monitor DPI moves.
    /// </summary>
    public static BitmapImage? TryGetBitmap(string? markKey)
    {
        var key = NormalizeKey(markKey);
        if (key.Length == 0)
            return null;
        if (BitmapCache.TryGetValue(key, out var cached))
            return cached;
        var bitmap = new BitmapImage(new Uri($"ms-appx:///Assets/providers/{key}.png"));
        BitmapCache[key] = bitmap;
        return bitmap;
    }

    /// <summary>
    /// Inline 14-DIP mark for triggers and popover rows. Known keys render full-color PNGs untouched
    /// by hover/selection foreground changes; unknown keys render a neutral monochrome sparkle glyph.
    /// </summary>
    public static FrameworkElement CreateInlineMark(string? markKey)
    {
        if (TryGetBitmap(markKey) is { } bitmap)
        {
            var image = new Image
            {
                Source = bitmap,
                Width = AppTheme.IconSize.Xs,
                Height = AppTheme.IconSize.Xs,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            AutomationProperties.SetAccessibilityView(image, AccessibilityView.Raw);
            return image;
        }

        var fallback = new FluentIcon
        {
            Icon = Icons.Sparkle,
            Width = AppTheme.IconSize.Xs,
            Height = AppTheme.IconSize.Xs,
            Fill = AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(fallback, AccessibilityView.Raw);
        return fallback;
    }

    /// <summary>
    /// Horizontal <c>[14-DIP mark · 4-DIP gap · label]</c> row content for pick lists and dropdown buttons.
    /// The label omits an explicit <see cref="TextBlock.Foreground"/> so it inherits hover and selection tints.
    /// </summary>
    public static FrameworkElement CreateLabelContent(string label, string? markKey, double? fontSize = null)
    {
        var text = new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (fontSize is { } size)
            text.FontSize = size;

        var panel = new Grid { ColumnSpacing = AppTheme.Spacing.Xs };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.Children.Add(CreateInlineMark(markKey));
        Grid.SetColumn(text, 1);
        panel.Children.Add(text);
        return panel;
    }

    /// <summary>
    /// <see cref="IconElement"/> adapter for <see cref="MenuFlyoutItem.Icon"/> and
    /// <see cref="MenuFlyoutSubItem.Icon"/>. Uses <see cref="ImageIcon"/> so brand colors are preserved.
    /// </summary>
    public static IconElement CreateMenuIcon(string? markKey)
    {
        if (TryGetBitmap(markKey) is { } bitmap)
        {
            var icon = new ImageIcon
            {
                Source = bitmap,
                Width = AppTheme.IconSize.Xs,
                Height = AppTheme.IconSize.Xs,
            };
            AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
            // ImageIcon wraps an internal Image child that still surfaces in UIA Control View unless marked Raw.
            icon.Loaded += static (s, _) =>
            {
                if (s is DependencyObject dep)
                    HideVisualTreeFromAutomation(dep);
            };
            return icon;
        }

        var fallback = new PathIcon
        {
            Data = Icons.Sparkle.CreateGeometry(AppTheme.IconSize.Xs),
            Foreground = AppTheme.Text.SecondaryBrush,
        };
        AutomationProperties.SetAccessibilityView(fallback, AccessibilityView.Raw);
        return fallback;
    }

    private static void HideVisualTreeFromAutomation(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            AutomationProperties.SetAccessibilityView(child, AccessibilityView.Raw);
            HideVisualTreeFromAutomation(child);
        }
    }
}
