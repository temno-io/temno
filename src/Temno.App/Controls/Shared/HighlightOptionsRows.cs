using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Theme;
using Temno.Core.Models;

namespace Temno.App.Controls.Shared;

/// <summary>
/// Highlight Block options shared by the Captions style dialog and the Inspector: the spoken word's
/// text colour (first, beside the highlight colour it must read against), how the block moves (Fade
/// or Slide) and its look (style, roundness, padding).
/// </summary>
public sealed partial class HighlightOptionsRows : UserControl
{
    /// <summary>Roundness the default Highlight Block reads as.</summary>
    public const double DefaultRoundnessPercent = 30;

    /// <summary>Vertical padding of the default Highlight Block, % of font size.</summary>
    public const double DefaultPaddingPercent = 14;

    private static readonly TextStyle.RGBA DefaultCustomColor = new() { R = 0.07, G = 0.07, B = 0.09, A = 1 };

    /// <summary>
    /// Active text a new Highlight Block starts with. Auto contrast, because the caption colour
    /// (white) on the default yellow block is about 1.1:1 and unreadable. A block saved without
    /// the field keeps the caption colour it has always rendered with.
    /// </summary>
    private const int DefaultActiveIndex = 1;

    private readonly ComboBox _motionBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly EditorRow _motionRow;
    private readonly BoxLookRows _lookRows = new(
        "Highlight",
        DefaultRoundnessPercent,
        DefaultPaddingPercent,
        roundnessHelp: "Corner rounding: 0% is square, 100% is a full pill. Inside a caption background the block is never squarer than the background's own curve, so the two shapes nest.",
        paddingHelp: "Space between the word and the block edge, as a percentage of the font size. The block stops halfway to the next word, and inside a caption background it keeps a thin rim of background around it.");
    private readonly ComboBox _activeBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly EditorRow _activeRow;
    private readonly ColorWell _activeColorWell = new() { Purpose = "Active word color" };
    private readonly EditorRow _activeColorRow;
    private bool _syncing;

    public HighlightOptionsRows()
    {
        IsTabStop = false;

        _motionBox.Items.Add(new ComboBoxItem { Content = "Fade", Tag = TextAnimation.MotionFade });
        _motionBox.Items.Add(new ComboBoxItem { Content = "Slide", Tag = TextAnimation.MotionSlide });
        _motionBox.SelectedIndex = 0;
        AutomationProperties.SetName(_motionBox, "Highlight motion");
        _motionRow = new EditorRow
        {
            Label = "Motion",
            LabelHelp = "Fade shows a block on each word as it is spoken. Slide glides one block from word to word.",
            RowContent = _motionBox,
        };

        _activeBox.Items.Add(new ComboBoxItem { Content = "Caption color", Tag = TextAnimation.ActiveTextBase });
        _activeBox.Items.Add(new ComboBoxItem { Content = "Auto contrast", Tag = TextAnimation.ActiveTextAuto });
        _activeBox.Items.Add(new ComboBoxItem { Content = "Custom", Tag = TextAnimation.ActiveTextCustom });
        _activeBox.SelectedIndex = DefaultActiveIndex;
        AutomationProperties.SetName(_activeBox, "Active word text");
        _activeRow = new EditorRow
        {
            Label = "Active text",
            LabelHelp = "Text color of the spoken word inside the block. Auto contrast picks dark or white so the word stays readable on the highlight.",
            RowContent = _activeBox,
        };

        _activeColorWell.ColorValue = Clone(DefaultCustomColor);
        _activeColorWell.HorizontalAlignment = HorizontalAlignment.Left;
        _activeColorRow = new EditorRow
        {
            Label = "Active color",
            LabelHelp = "Custom text color of the spoken word.",
            RowContent = _activeColorWell,
            Visibility = Visibility.Collapsed,
        };

        Content = new StackPanel
        {
            Spacing = AppTheme.Spacing.Xxs,
            Children = { _activeRow, _activeColorRow, _motionRow, _lookRows },
        };

        _motionBox.SelectionChanged += (_, _) => OnDiscreteChanged();
        _motionRow.ResetRequested += (_, _) => _motionBox.SelectedIndex = 0;
        _activeBox.SelectionChanged += (_, _) => OnDiscreteChanged();
        _activeRow.ResetRequested += (_, _) => _activeBox.SelectedIndex = DefaultActiveIndex;
        _activeColorWell.ColorChanged += (_, _) =>
        {
            if (_syncing) return;
            SyncChrome();
            Changed?.Invoke(this, true);
        };
        _activeColorWell.CommitRequested += (_, _) => { if (!_syncing) CommitRequested?.Invoke(this, EventArgs.Empty); };
        _activeColorRow.ResetRequested += (_, _) =>
        {
            _activeColorWell.ColorValue = Clone(DefaultCustomColor);
            OnDiscreteChanged();
        };
        _lookRows.Changed += (_, live) => { if (!_syncing) Changed?.Invoke(this, live); };
        _lookRows.CommitRequested += (_, _) => { if (!_syncing) CommitRequested?.Invoke(this, EventArgs.Empty); };
        _lookRows.CancelRequested += (_, _) => { if (!_syncing) CancelRequested?.Invoke(this, EventArgs.Empty); };
        SyncChrome();
    }

    /// <summary>Raised on every edit; the flag is true for live edits (typing, scrub, colour drag).</summary>
    public event EventHandler<bool>? Changed;

    /// <summary>Raised when a live gesture commits (focus loss, Enter, scrub end, or picker close).</summary>
    public event EventHandler? CommitRequested;

    /// <summary>Raised when Escape cancels a live typed edit.</summary>
    public event EventHandler? CancelRequested;

    /// <summary>Flushes any pending typed text in the Highlight look fields.</summary>
    public void CommitPendingEdits() => _lookRows.CommitPendingEdits();

    /// <summary>
    /// Shows the options stored on <paramref name="animation"/> (null shows the defaults). A saved
    /// Highlight Block without an active-text choice shows the caption colour it renders with; any
    /// other animation shows Auto contrast, which a switch to Highlight Block then writes.
    /// </summary>
    public void Load(TextAnimation? animation)
    {
        _syncing = true;
        try
        {
            _motionBox.SelectedIndex = TextAnimation.NormalizeMotion(animation?.HighlightMotion) == TextAnimation.MotionSlide ? 1 : 0;
            _lookRows.Look = animation?.HighlightLook;
            var legacyBlock = animation is { ActiveText: null }
                && string.Equals(TextAnimation.CanonicalPreset(animation.Preset), "highlightBlock", StringComparison.Ordinal);
            _activeBox.SelectedIndex = animation?.ActiveText is null
                ? (legacyBlock ? 0 : DefaultActiveIndex)
                : TextAnimation.NormalizeActiveText(animation.ActiveText) switch
                {
                    TextAnimation.ActiveTextAuto => 1,
                    TextAnimation.ActiveTextCustom => 2,
                    _ => 0,
                };
            _activeColorWell.ColorValue = Clone(animation?.ActiveTextColor ?? DefaultCustomColor);
            SyncChrome();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// Writes the options onto <paramref name="animation"/>. New captions get only non-default
    /// values; an Inspector patch gets explicit defaults ("fade", "base", an empty look) so a reset
    /// actually clears the stored value.
    /// </summary>
    public void WriteTo(TextAnimation animation, bool forPatch)
    {
        ArgumentNullException.ThrowIfNull(animation);
        var motion = SelectedTag(_motionBox, TextAnimation.MotionFade);
        var active = SelectedTag(_activeBox, TextAnimation.ActiveTextBase);
        var look = _lookRows.Look;
        if (forPatch)
        {
            animation.HighlightMotion = motion;
            animation.HighlightLook = look ?? new BoxLook();
            animation.ActiveText = active;
        }
        else
        {
            animation.HighlightMotion = motion == TextAnimation.MotionSlide ? motion : null;
            animation.HighlightLook = look;
            animation.ActiveText = active == TextAnimation.ActiveTextBase ? null : active;
        }
        animation.ActiveTextColor = active == TextAnimation.ActiveTextCustom
            ? Clone(_activeColorWell.ColorValue ?? DefaultCustomColor)
            : null;
    }

    private void OnDiscreteChanged()
    {
        if (_syncing) return;
        SyncChrome();
        Changed?.Invoke(this, false);
    }

    private void SyncChrome()
    {
        var custom = SelectedTag(_activeBox, TextAnimation.ActiveTextBase) == TextAnimation.ActiveTextCustom;
        _activeColorRow.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        _motionRow.CanReset = _motionBox.SelectedIndex > 0;
        _activeRow.CanReset = _activeBox.SelectedIndex != DefaultActiveIndex;
        _activeColorRow.CanReset = !SameColor(_activeColorWell.ColorValue, DefaultCustomColor);
    }

    private static string SelectedTag(ComboBox box, string fallback)
        => box.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : fallback;

    private static TextStyle.RGBA Clone(TextStyle.RGBA c) => new() { R = c.R, G = c.G, B = c.B, A = c.A };

    private static bool SameColor(TextStyle.RGBA? a, TextStyle.RGBA? b) =>
        string.Equals(
            Temno.Core.Session.TextClipCommands.ToHexColor(a),
            Temno.Core.Session.TextClipCommands.ToHexColor(b),
            StringComparison.Ordinal);
}
