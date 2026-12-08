using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Theme;
using Temno.Core.Ui;

namespace Temno.App.Controls.Shared;

/// <summary>The marks a menu, dropdown or popover row can carry.</summary>
public enum MenuGlyphKind
{
    /// <summary>A checked command, or the chosen row of a pick list.</summary>
    Check,
    /// <summary>The chosen item of a radio group.</summary>
    Dot,
    /// <summary>A row that opens a submenu.</summary>
    ChevronRight,
    /// <summary>A trigger that opens a list or a popover.</summary>
    ChevronDown,
}

/// <summary>
/// One mark from the Fluent catalog in a fixed 16-DIP slot, for the row templates in
/// <c>AppTheme.xaml</c> and the builders in <see cref="TemnoMenu"/>. The slot keeps its width whether
/// or not the mark shows, so the labels of a menu line up. A template names it and sets
/// <see cref="Foreground"/> and <c>Opacity</c> from its visual states.
/// </summary>
public sealed class MenuGlyph : Grid
{
    private readonly FluentIcon _icon = new();
    private readonly Ellipse _dot = new()
    {
        Width = AppTheme.Menu.BulletSize,
        Height = AppTheme.Menu.BulletSize,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };

    public MenuGlyph()
    {
        Width = AppTheme.Menu.GlyphSlot;
        Height = AppTheme.Menu.GlyphSlot;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        // The row's own name and state say what the mark says; a screen reader has no use for it.
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.Add(_icon);
        Children.Add(_dot);
        SyncKind();
    }

    public MenuGlyphKind Kind
    {
        get => (MenuGlyphKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(MenuGlyphKind), typeof(MenuGlyph),
        new PropertyMetadata(MenuGlyphKind.Check, (d, _) => ((MenuGlyph)d).SyncKind()));

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(MenuGlyph),
        new PropertyMetadata(null, (d, e) =>
        {
            var glyph = (MenuGlyph)d;
            glyph._icon.Fill = e.NewValue as Brush;
            glyph._dot.Fill = e.NewValue as Brush;
        }));

    private void SyncKind()
    {
        var dot = Kind == MenuGlyphKind.Dot;
        _dot.Visibility = dot ? Visibility.Visible : Visibility.Collapsed;
        _icon.Visibility = dot ? Visibility.Collapsed : Visibility.Visible;
        if (dot)
            return;
        // Chevrons match the 12-DIP chevron WinUI draws in a ComboBox; the check uses the icon floor.
        var size = Kind == MenuGlyphKind.Check ? AppTheme.IconSize.Xs : AppTheme.IconSize.Xxs;
        _icon.Width = size;
        _icon.Height = size;
        _icon.Icon = Kind switch
        {
            MenuGlyphKind.ChevronRight => Icons.ChevronRight,
            MenuGlyphKind.ChevronDown => Icons.ChevronDown,
            _ => Icons.Checkmark,
        };
    }
}

/// <summary>
/// The shared parts of Temno's menus, dropdown lists and popovers, so no control builds its
/// own presenter style, row hover or section label. The look lives in <c>Theme/AppTheme.xaml</c>
/// ("Menus, dropdowns and popovers"); this class hands out those styles and builds the pieces a
/// popover is made of. The rules are in <c>docs/DESIGN.md</c> §3.
/// </summary>
public static class TemnoMenu
{
    /// <summary>The surface of every <see cref="MenuFlyout"/> and submenu.</summary>
    public static Style MenuPresenterStyle => Find("TemnoMenuFlyoutPresenterStyle");

    /// <summary>The surface of a popover that holds controls: 8 DIP of padding round its content.</summary>
    public static Style PopoverPresenterStyle => Find("TemnoFlyoutPresenterStyle");

    /// <summary>The surface of a popover that is a list of rows: 4 DIP of padding, as a menu has.</summary>
    public static Style ListPopoverPresenterStyle => Find("TemnoListFlyoutPresenterStyle");

    /// <summary>A command row. Dense rows (24 DIP) are for long lists such as a model catalog.</summary>
    public static Style ItemStyle(bool dense = false) => Find(dense ? "TemnoMenuFlyoutItemDenseStyle" : "TemnoMenuFlyoutItemStyle");

    /// <summary>A dense command row carrying a 14-DIP brand mark and 4-DIP icon-to-text gap.</summary>
    public static Style BrandItemStyle() => Find("TemnoMenuFlyoutBrandItemDenseStyle");

    /// <summary>A row that opens a submenu.</summary>
    public static Style SubItemStyle(bool dense = false) => Find(dense ? "TemnoMenuFlyoutSubItemDenseStyle" : "TemnoMenuFlyoutSubItemStyle");

    /// <summary>A dense submenu row carrying a 14-DIP brand mark and 4-DIP icon-to-text gap.</summary>
    public static Style BrandSubItemStyle() => Find("TemnoMenuFlyoutBrandSubItemDenseStyle");

    /// <summary>A dense ComboBox row (24 DIP) for long grouped model lists.</summary>
    public static Style ComboItemStyle(bool dense = false) => Find(dense ? "TemnoComboBoxItemDenseStyle" : "TemnoComboBoxItemStyle");

    /// <summary>One choice of a radio group, marked by a dot.</summary>
    public static Style RadioItemStyle(bool dense = false) => Find(dense ? "TemnoRadioMenuFlyoutItemDenseStyle" : "TemnoRadioMenuFlyoutItemStyle");

    /// <summary>A section label inside a <see cref="MenuFlyout"/>: set it on a disabled <see cref="MenuFlyoutItem"/>.</summary>
    public static Style HeadingItemStyle => Find("TemnoMenuHeadingItemStyle");

    private static Style Find(string key) => (Style)Application.Current.Resources[key];

    /// <summary>A section label in a <see cref="MenuFlyout"/>. The pointer and the keyboard pass over it.</summary>
    public static MenuFlyoutItem HeadingItem(string text)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = false, Style = HeadingItemStyle };
        AutomationProperties.SetName(item, text);
        AutomationProperties.SetHeadingLevel(item, AutomationHeadingLevel.Level2);
        return item;
    }

    /// <summary>
    /// A section label in a <see cref="ComboBox"/> list, with the hairline that opens every group but the
    /// first. It is a disabled item, so it cannot be chosen, and it keeps its own colours.
    /// </summary>
    public static ComboBoxItem ComboHeading(string text, bool first)
    {
        var label = new StackPanel();
        if (!first)
            label.Children.Add(Separator());
        var heading = Heading(text);
        heading.Margin = AppTheme.Menu.ComboHeadingMargin;
        label.Children.Add(heading);
        var item = new ComboBoxItem
        {
            IsEnabled = false,
            IsTabStop = false,
            Content = label,
            Style = Find("TemnoComboBoxHeadingItemStyle"),
        };
        AutomationProperties.SetName(item, text);
        AutomationProperties.SetHeadingLevel(item, AutomationHeadingLevel.Level2);
        return item;
    }

    /// <summary>A section label for a popover, lined up with the labels of the rows under it.</summary>
    public static TextBlock Heading(string text)
    {
        var heading = new TextBlock
        {
            Text = text,
            FontSize = AppTheme.FontSize.Sm,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = AppTheme.Text.TertiaryBrush,
            Margin = AppTheme.Menu.HeadingMargin,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    /// <summary>
    /// The title of a popover: what the list or the form under it is for. In a list popover it is inset to
    /// line up with the row labels; in a popover of controls (<paramref name="inset"/> false) it lines up
    /// with the controls.
    /// </summary>
    public static TextBlock Title(string text, bool inset = true) => new()
    {
        Text = text,
        FontSize = AppTheme.FontSize.Md,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = AppTheme.Text.PrimaryBrush,
        Margin = inset ? AppTheme.Menu.TitleMargin : AppTheme.Padding.BottomXs,
        TextWrapping = TextWrapping.WrapWholeWords,
    };

    /// <summary>The hairline between two groups of rows.</summary>
    public static Border Separator() => new()
    {
        Height = AppTheme.BorderWidth.Thin,
        Background = AppTheme.Border.DividerBrush,
        Margin = AppTheme.Menu.SeparatorMargin,
    };

    /// <summary>
    /// One row of a pick list in a popover, with the same height, hover and selection as a menu row and a
    /// dropdown row. The chosen row carries the tonal fill, the readable accent and a check.
    /// </summary>
    public static ToggleButton SelectRow(string label, bool selected, string automationName, bool dense = false)
    {
        var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        return SelectRow(text, selected, automationName, dense);
    }

    /// <summary>A pick-list row with its own content, such as a title over a date. Text without its own
    /// <c>Foreground</c> takes the row's colour in every state.</summary>
    public static ToggleButton SelectRow(FrameworkElement content, bool selected, string automationName, bool dense = false)
    {
        var row = new ToggleButton
        {
            Content = content,
            IsChecked = selected,
            Style = Find(dense ? "TemnoMenuSelectRowDenseStyle" : "TemnoMenuSelectRowStyle"),
        };
        // A click on a toggle flips it; a row's state is whether it is the choice, which the caller sets.
        row.Click += (_, _) => row.IsChecked = selected;
        AutomationProperties.SetName(row, automationName);
        return row;
    }

    /// <summary>A search field for the top of a long pick list.</summary>
    public static TextBox SearchBox(string placeholder, string automationName)
    {
        var box = new TextBox
        {
            PlaceholderText = placeholder,
            FontSize = AppTheme.FontSize.SmMd,
            Margin = AppTheme.Menu.SearchMargin,
        };
        AutomationProperties.SetName(box, automationName);
        return box;
    }

    /// <summary>
    /// Builds the popover every pick list and option sheet uses: the standard surface round a scrolling
    /// body at the app's one popover width. <paramref name="list"/> gives the tighter padding of a menu.
    /// Open it with <see cref="ShowPopover"/>.
    /// </summary>
    public static Flyout Popover(FrameworkElement body, out ScrollViewer scroll, bool list = false)
    {
        scroll = new ScrollViewer
        {
            Content = body,
            Width = AppTheme.Menu.PopoverWidth,
            MaxHeight = AppTheme.Menu.PopoverMaxHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        return new Flyout
        {
            Content = scroll,
            FlyoutPresenterStyle = list ? ListPopoverPresenterStyle : PopoverPresenterStyle,
        };
    }

    /// <summary>Opens a popover from <see cref="Popover"/> beside its trigger and inside the window.</summary>
    public static void ShowPopover(
        Flyout flyout,
        FrameworkElement anchor,
        ScrollViewer scroll,
        PopoutSide side = PopoutSide.Bottom,
        PopoutAlignment alignment = PopoutAlignment.Right)
        => WindowPopout.ShowFlyoutAt(
            flyout,
            anchor,
            scroll,
            side,
            alignment,
            maxHeightCap: AppTheme.Menu.PopoverMaxHeight,
            preferredWidth: AppTheme.Menu.PopoverWidth);

    private sealed record TriggerParts(TextBlock Label, ContentPresenter IconHost, UIElement Chevron);

    /// <summary>
    /// The face of a button that opens a popover: an optional leading icon, its label, and the chevron
    /// every dropdown trigger carries. Call it again to change the label or leading icon.
    /// <paramref name="chevron"/> false hides the chevron for a label that is its own affordance, such as "+ References".
    /// </summary>
    public static void SetTrigger(
        ContentControl trigger,
        string text,
        double fontSize,
        double maxLabelWidth,
        bool chevron = true,
        FrameworkElement? leadingIcon = null)
    {
        if (trigger.Content is Grid { Tag: TriggerParts existing })
        {
            if (existing.Label.Text != text)
                existing.Label.Text = text;
            existing.IconHost.Content = leadingIcon;
            existing.IconHost.Visibility = leadingIcon is not null ? Visibility.Visible : Visibility.Collapsed;
            existing.Chevron.Visibility = chevron ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var iconHost = new ContentPresenter
        {
            Content = leadingIcon,
            Margin = AppTheme.Padding.RightXs,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = leadingIcon is not null ? Visibility.Visible : Visibility.Collapsed,
        };
        var label = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = maxLabelWidth,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(iconHost);
        Grid.SetColumn(label, 1);
        content.Children.Add(label);

        var mark = new MenuGlyph
        {
            Kind = MenuGlyphKind.ChevronDown,
            Foreground = AppTheme.Text.SecondaryBrush,
            Width = AppTheme.IconSize.Xxs,
            Height = AppTheme.IconSize.Xxs,
            Visibility = chevron ? Visibility.Visible : Visibility.Collapsed,
        };
        var face = new Grid { ColumnSpacing = AppTheme.Spacing.Xs, Tag = new TriggerParts(label, iconHost, mark) };
        face.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        face.Children.Add(content);
        Grid.SetColumn(mark, 1);
        face.Children.Add(mark);
        trigger.Content = face;
    }

    /// <summary>Updates the label and optional leading icon of a trigger initialized by <see cref="SetTrigger"/>.</summary>
    public static bool TryUpdateTrigger(ContentControl trigger, string text, FrameworkElement? leadingIcon = null)
    {
        if (trigger.Content is not Grid { Tag: TriggerParts existing })
            return false;
        if (existing.Label.Text != text)
            existing.Label.Text = text;
        existing.IconHost.Content = leadingIcon;
        existing.IconHost.Visibility = leadingIcon is not null ? Visibility.Visible : Visibility.Collapsed;
        return true;
    }
}
