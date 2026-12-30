using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Temno.App.Controls.Shared;
using Temno.App.Theme;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;

namespace Temno.App.Controls;

/// <summary>
/// The Mask section: masks on the clip, or on one of its effects. Geometry is drawn and
/// dragged in the Program monitor; every value is also a field here, so masks work from the
/// keyboard. Numeric fields are one live gesture each, like the effect rows.
/// </summary>
public sealed partial class InspectorControl
{
    /// <summary>The user asked the Program monitor to edit, draw, or stop editing a mask.</summary>
    public event EventHandler<MaskEditTarget?>? MaskEditRequested;

    private MaskEditTarget? _armedMask;
    private string? _maskTargetEffectId;

    private static readonly UnitFieldSpec MaskPercentSpec = new() { Unit = "%", Minimum = -100, Maximum = 200, Step = 0.5, Decimals = 1, UnitsPerPixel = 0.25, Default = 50 };
    private static readonly UnitFieldSpec MaskSizeSpec = new() { Unit = "%", Minimum = 0.5, Maximum = 400, Step = 0.5, Decimals = 1, UnitsPerPixel = 0.25, Default = 40 };
    private static readonly UnitFieldSpec MaskRotationSpec = new() { Unit = "°", Minimum = -180, Maximum = 180, Step = 1, Decimals = 1, UnitsPerPixel = 0.5, Default = 0 };
    private static readonly UnitFieldSpec MaskFeatherSpec = new() { Unit = "%", Minimum = 0, Maximum = Mask.MaxFeather * 100, Step = 0.1, Decimals = 1, UnitsPerPixel = 0.1, Default = 0 };
    private static readonly UnitFieldSpec MaskExpansionSpec = new() { Unit = "%", Minimum = -Mask.MaxExpansion * 100, Maximum = Mask.MaxExpansion * 100, Step = 0.1, Decimals = 1, UnitsPerPixel = 0.1, Default = 0 };
    private static readonly UnitFieldSpec MaskOpacitySpec = new() { Unit = "%", Minimum = 0, Maximum = 100, Step = 1, Decimals = 0, UnitsPerPixel = 0.5, Default = 100 };

    /// <summary>The monitor's armed mask changed; the Edit toggles follow it.</summary>
    public void SetArmedMask(MaskEditTarget? target)
    {
        _armedMask = target;
        if (target is not null && target.ClipId == _clipId)
            _maskTargetEffectId = target.EffectId;
        if (!string.IsNullOrEmpty(_clipId) && _clipIds.Count <= 1 && FindClip(_clipId) is { } clip)
        {
            var wasSuppressed = _suppress;
            _suppress = true;
            PopulateMasks(clip, multi: false);
            _suppress = wasSuppressed;
        }
    }

    private int MaskRelativeFrame(Clip clip)
        => Math.Clamp(PlayheadFrame - clip.StartFrame, 0, Math.Max(0, clip.DurationFrames - 1));

    private void PopulateMasks(Clip clip, bool multi)
    {
        MasksPanel.Children.Clear();
        if (multi)
        {
            MasksPanel.Children.Add(MaskNote("Masks apply to one clip at a time."));
            return;
        }

        if (!MaskCommands.SupportsMasks(clip))
        {
            MasksSection.Visibility = Visibility.Collapsed;
            return;
        }
        MasksSection.Visibility = Visibility.Visible;

        if (_maskTargetEffectId is { } effectId && clip.Effects?.Any(e => e.Id == effectId) != true)
            _maskTargetEffectId = null;

        // Applies to: the clip picture, or one effect in the stack.
        var target = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(target, "Mask applies to");
        AutomationProperties.SetAutomationId(target, "Inspector.MaskTarget");
        ToolTipService.SetToolTip(target, "A clip mask limits where the clip shows. An effect mask limits one effect to a region.");
        target.Items.Add(new ComboBoxItem { Content = "Clip picture", Tag = "" });
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var effect in clip.Effects ?? [])
        {
            var name = EffectRegistry.GetDisplayName(effect.Type);
            counts[name] = counts.GetValueOrDefault(name) + 1;
            var label = counts[name] > 1 ? $"{name} {counts[name]}" : name;
            target.Items.Add(new ComboBoxItem { Content = $"Effect: {label}", Tag = effect.Id });
        }
        target.SelectedIndex = Math.Max(0, target.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string)i.Tag == (_maskTargetEffectId ?? "")));
        target.SelectionChanged += MaskTarget_SelectionChanged;
        MasksPanel.Children.Add(new EditorRow { Label = "Applies to", RowContent = target });

        var add = new StackPanel { Orientation = Orientation.Horizontal, Spacing = AppTheme.Spacing.Xs };
        add.Children.Add(MaskButton("Rectangle", "Add a rectangle mask and edit it in the monitor", (_, _) => AddMaskClicked(Mask.ShapeRectangle)));
        add.Children.Add(MaskButton("Ellipse", "Add an ellipse mask and edit it in the monitor", (_, _) => AddMaskClicked(Mask.ShapeEllipse)));
        add.Children.Add(MaskButton("Pen", "Draw a path mask: click points in the monitor, then click the first point", (_, _) => DrawPathClicked()));
        MasksPanel.Children.Add(add);

        var masks = MaskCommands.MasksOf(clip, _maskTargetEffectId) ?? [];
        if (masks.Count == 0)
        {
            MasksPanel.Children.Add(MaskNote(_maskTargetEffectId is null
                ? "No masks. Add a shape, then drag it in the monitor. Masks follow the picture when the clip moves, scales or is cropped."
                : "No masks on this effect, so it applies to the whole picture."));
        }
        var rel = MaskRelativeFrame(clip);
        for (var i = 0; i < masks.Count; i++)
            MasksPanel.Children.Add(CreateMaskCard(clip, masks[i], i, rel));

        if (MaskMath.ClipHasAnyMask(clip) || clip.Effects?.Any(e => e.Type == "blur.mosaic") == true)
        {
            var warning = MaskNote("Temno-only: the Mac app plays this clip without its masks and does not draw Mosaic, so a redaction shows there.");
            warning.Foreground = AppTheme.Status.WarningBrush;
            AutomationProperties.SetAutomationId(warning, "Inspector.MaskMacWarning");
            MasksPanel.Children.Add(warning);
        }

        MaskStatusLabel ??= MaskNote("");
        MaskStatusLabel.Text = "";
        MasksPanel.Children.Add(MaskStatusLabel);
    }

    private TextBlock? MaskStatusLabel;

    private static TextBlock MaskNote(string text) => new()
    {
        Text = text,
        FontSize = AppTheme.FontSize.Xs,
        Foreground = AppTheme.Text.TertiaryBrush,
        TextWrapping = TextWrapping.WrapWholeWords,
    };

    private static Button MaskButton(string text, string tip, RoutedEventHandler click)
    {
        var button = new Button { Content = text };
        AutomationProperties.SetName(button, text == "Pen" ? "Draw path mask" : $"Add {text.ToLowerInvariant()} mask");
        ToolTipService.SetToolTip(button, tip);
        button.Click += click;
        return button;
    }

    private Border CreateMaskCard(Clip clip, Mask mask, int index, int rel)
    {
        var content = new StackPanel { Spacing = AppTheme.Spacing.Xxs };
        var header = new Grid { ColumnSpacing = AppTheme.Spacing.Xs };
        for (var c = 0; c < 4; c++)
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = c == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        var shapeName = mask.Shape switch { Mask.ShapeRectangle => "Rectangle", Mask.ShapeEllipse => "Ellipse", Mask.ShapePath => "Path", _ => mask.Shape };
        var title = string.IsNullOrWhiteSpace(mask.Name) ? $"Mask {index + 1} · {shapeName}" : $"{mask.Name} · {shapeName}";
        var enabled = new CheckBox { Content = title, IsChecked = mask.Enabled, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(enabled, $"{title} enabled");
        enabled.Click += (_, _) => UpdateMaskDiscrete(mask.Id, m => m.Enabled = enabled.IsChecked == true, "Mask updated.");
        header.Children.Add(enabled);

        var armed = _armedMask is { MaskId: { } armedId } && armedId == mask.Id;
        var edit = new ToggleButton { Content = "Edit", IsChecked = armed };
        AutomationProperties.SetName(edit, $"Edit {title} in the monitor");
        ToolTipService.SetToolTip(edit, "Drag this mask in the Program monitor. Esc to finish.");
        edit.Click += (_, _) => RequestMaskEdit(edit.IsChecked == true ? new MaskEditTarget(clip.Id, _maskTargetEffectId, mask.Id) : null);
        Grid.SetColumn(edit, 1);
        header.Children.Add(edit);

        var animated = mask.GeometryTrack is { IsActive: true };
        var keyed = animated && mask.GeometryTrack!.Keyframes.Any(k => k.Frame == rel);
        var stamp = new Button
        {
            Content = new FluentIcon { Width = AppTheme.IconSize.Xs, Height = AppTheme.IconSize.Xs, Icon = Icons.Diamond },
            Width = AppTheme.ComponentSize.KeyframeButtonSize,
            Height = AppTheme.ComponentSize.KeyframeButtonSize,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(AppTheme.Spacing.Xxs),
            Opacity = keyed ? 1 : animated ? AppTheme.Opacity.Prominent : AppTheme.Opacity.Strong,
        };
        AutomationProperties.SetName(stamp, $"Stamp {title} shape keyframe at playhead");
        ToolTipService.SetToolTip(stamp, keyed ? "Remove the shape keyframe at the playhead" : "Stamp a shape keyframe at the playhead; with keys, monitor edits set keys");
        stamp.Click += (_, _) => UpdateMaskDiscrete(mask.Id, m => MaskCommands.ToggleGeometryKey(m, rel), keyed ? "Shape keyframe removed." : "Shape keyframe set.");
        Grid.SetColumn(stamp, 2);
        header.Children.Add(stamp);

        var remove = new Button { Content = "Remove" };
        AutomationProperties.SetName(remove, $"Remove {title}");
        remove.Click += (_, _) => RemoveMaskClicked(mask.Id);
        Grid.SetColumn(remove, 3);
        header.Children.Add(remove);
        content.Children.Add(header);

        var mode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (label, tag) in new[] { ("Add", Mask.ModeAdd), ("Subtract", Mask.ModeSubtract), ("Intersect", Mask.ModeIntersect) })
            mode.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        mode.SelectedIndex = mask.Mode switch { Mask.ModeSubtract => 1, Mask.ModeIntersect => 2, _ => 0 };
        AutomationProperties.SetName(mode, $"{title} mode");
        ToolTipService.SetToolTip(mode, "How this mask combines with the masks above it");
        mode.SelectionChanged += (_, _) =>
        {
            if (_suppress || mode.SelectedItem is not ComboBoxItem { Tag: string tag } || tag == mask.Mode) return;
            UpdateMaskDiscrete(mask.Id, m => m.Mode = tag, "Mask updated.");
        };
        content.Children.Add(new EditorRow { Label = "Mode", RowContent = mode });

        var invert = new ToggleSwitch { IsOn = mask.Inverted, OnContent = "", OffContent = "" };
        AutomationProperties.SetName(invert, $"{title} invert");
        ToolTipService.SetToolTip(invert, "Keep the outside of the shape instead of the inside");
        invert.Toggled += (_, _) =>
        {
            if (_suppress || invert.IsOn == mask.Inverted) return;
            UpdateMaskDiscrete(mask.Id, m => m.Inverted = invert.IsOn, "Mask updated.");
        };
        content.Children.Add(new EditorRow { Label = "Invert", RowContent = invert });

        var g = mask.GeometryAt(rel);
        if (mask.Shape != Mask.ShapePath)
        {
            content.Children.Add(MaskField(title, "Center X", MaskPercentSpec, g.CenterX * 100, mask.Id, (m, v) => EditGeometry(m, rel, x => x.CenterX = v / 100)));
            content.Children.Add(MaskField(title, "Center Y", MaskPercentSpec, g.CenterY * 100, mask.Id, (m, v) => EditGeometry(m, rel, x => x.CenterY = v / 100)));
            content.Children.Add(MaskField(title, "Width", MaskSizeSpec, g.Width * 100, mask.Id, (m, v) => EditGeometry(m, rel, x => x.Width = v / 100)));
            content.Children.Add(MaskField(title, "Height", MaskSizeSpec, g.Height * 100, mask.Id, (m, v) => EditGeometry(m, rel, x => x.Height = v / 100)));
            content.Children.Add(MaskField(title, "Rotation", MaskRotationSpec, g.Rotation, mask.Id, (m, v) => EditGeometry(m, rel, x => x.Rotation = v)));
        }
        content.Children.Add(MaskField(title, "Feather", MaskFeatherSpec, mask.Feather * 100, mask.Id, (m, v) => m.Feather = v / 100,
            "Soft edge width, as a percent of the picture's shorter side"));
        content.Children.Add(MaskField(title, "Expansion", MaskExpansionSpec, mask.Expansion * 100, mask.Id, (m, v) => m.Expansion = v / 100,
            "Grow or shrink the shape, as a percent of the picture's shorter side"));
        content.Children.Add(MaskField(title, "Opacity", MaskOpacitySpec, mask.Opacity * 100, mask.Id, (m, v) => m.Opacity = v / 100));

        return new Border
        {
            Background = AppTheme.Background.RaisedBrush,
            BorderBrush = armed ? AppTheme.Accent.BrandBrush : AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            CornerRadius = new CornerRadius(AppTheme.Radius.Sm),
            Padding = new Thickness(AppTheme.Spacing.SmMd),
            Child = content,
        };
    }

    private static void EditGeometry(Mask mask, int rel, Action<MaskGeometry> change)
    {
        var g = mask.GeometryAt(rel).Clone();
        change(g);
        MaskCommands.SetGeometryAt(mask, rel, g);
    }

    private EditorRow MaskField(string title, string label, UnitFieldSpec spec, double value, string maskId, Action<Mask, double> apply, string? help = null)
    {
        var field = new UnitNumberField();
        AutomationProperties.SetName(field, $"{title} {label.ToLowerInvariant()}");
        // The field copies its automation id onto its text box (what UI Automation reaches) when it syncs,
        // so the id goes on before Spec and Value.
        AutomationProperties.SetAutomationId(field, $"Inspector.MaskField.{title}.{label}");
        field.Spec = spec;
        field.Value = value;
        if (help is not null) ToolTipService.SetToolTip(field, help);
        field.ValueChanged += (_, v) =>
        {
            if (_suppress || !double.IsFinite(v)) return;
            ApplyLiveMaskEdit(maskId, m => apply(m, v));
        };
        field.CommitRequested += (_, _) => { if (!_suppress) EndLiveEdit(commit: true); };
        field.ScrubCompleted += (_, _) => { if (!_suppress) EndLiveEdit(commit: true); };
        field.LostFocus += (_, _) => { if (!_suppress) EndLiveEdit(commit: true); };
        field.EditCanceled += (_, _) => CancelLiveEdit();
        return new EditorRow { Label = label, RowContent = field };
    }

    private void ApplyLiveMaskEdit(string maskId, Action<Mask> change)
    {
        if (_session is null || string.IsNullOrEmpty(_clipId)) return;
        if (!_live.IsActive) _live.Begin(_session);
        try
        {
            _live.Mutate(() =>
            {
                var result = MaskCommands.UpdateMaskInPlace(_session, _clipId, _maskTargetEffectId, maskId, change);
                if (!result.Ok) throw new InvalidOperationException(result.Error ?? "Mask edit failed.");
            });
        }
        catch (InvalidOperationException ex)
        {
            ShowMaskStatus(ex.Message, isError: true);
            return;
        }
        ClipPreviewing?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateMaskDiscrete(string maskId, Action<Mask> change, string success)
    {
        if (_suppress || _session is null || string.IsNullOrEmpty(_clipId)) return;
        EndLiveEdit(commit: true);
        HandleMaskResult(MaskCommands.UpdateMask(_session, _clipId, _maskTargetEffectId, maskId, change), success);
    }

    private void AddMaskClicked(string shape)
    {
        if (_suppress || _session is null || string.IsNullOrEmpty(_clipId) || FindClip(_clipId) is not { } clip) return;
        EndLiveEdit(commit: true);
        var aspect = PictureAspect(clip);
        var result = MaskCommands.AddMask(_session, _clipId, _maskTargetEffectId, shape, aspect, out var maskId);
        HandleMaskResult(result, "Mask added. Drag it in the monitor.");
        if (result.Ok && maskId is not null)
            RequestMaskEdit(new MaskEditTarget(_clipId, _maskTargetEffectId, maskId));
    }

    private void DrawPathClicked()
    {
        if (_suppress || string.IsNullOrEmpty(_clipId)) return;
        EndLiveEdit(commit: true);
        RequestMaskEdit(new MaskEditTarget(_clipId, _maskTargetEffectId, null, Mask.ShapePath));
        ShowMaskStatus("Click points in the monitor; click the first point or double-click to close.", isError: false);
    }

    private void RemoveMaskClicked(string maskId)
    {
        if (_suppress || _session is null || string.IsNullOrEmpty(_clipId)) return;
        EndLiveEdit(commit: true);
        if (_armedMask?.MaskId == maskId) RequestMaskEdit(null);
        HandleMaskResult(MaskCommands.RemoveMask(_session, _clipId, _maskTargetEffectId, maskId), "Mask removed.");
    }

    private void MaskTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) return;
        _maskTargetEffectId = tag.Length == 0 ? null : tag;
        if (_armedMask is not null) RequestMaskEdit(null);
        if (!string.IsNullOrEmpty(_clipId) && FindClip(_clipId) is { } clip)
        {
            var wasSuppressed = _suppress;
            _suppress = true;
            PopulateMasks(clip, multi: false);
            _suppress = wasSuppressed;
        }
    }

    private void RequestMaskEdit(MaskEditTarget? target)
    {
        _armedMask = target;
        MaskEditRequested?.Invoke(this, target);
    }

    private double PictureAspect(Clip clip)
    {
        if (_session is null) return 16.0 / 9.0;
        if (clip.IsAdjustmentLayer)
            return _session.ActiveTimeline.Width / (double)Math.Max(1, _session.ActiveTimeline.Height);
        var size = Temno.Core.Preview.PreviewHitTester.CreateSourceSizeResolver(_session.Resolver, SessionTimelineLookup.For(_session))(clip);
        return size is { Width: > 0, Height: > 0 } s ? s.Width / (double)s.Height : 16.0 / 9.0;
    }

    private void HandleMaskResult(EditResult result, string success)
    {
        if (!result.Ok)
        {
            ShowMaskStatus(result.Error ?? "Mask edit failed.", isError: true);
            return;
        }
        ClipEdited?.Invoke(this, EventArgs.Empty);
        RefreshFieldsPreservingSelection();
        ShowMaskStatus(success, isError: false);
    }

    private void ShowMaskStatus(string text, bool isError)
    {
        if (MaskStatusLabel is null) return;
        MaskStatusLabel.Text = text;
        MaskStatusLabel.Foreground = isError ? AppTheme.Status.ErrorBrush : AppTheme.Status.SuccessBrush;
    }
}
