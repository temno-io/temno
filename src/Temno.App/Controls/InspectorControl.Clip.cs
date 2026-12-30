using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Theme;
using Temno.App.Controls.Shared;
using Temno.Core.Lottie;
using Temno.Core.Ui;
using Temno.App.ViewModels;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Mcp;
using Temno.Media.Lottie;
using Temno.Media.Text;
using Windows.Foundation;
using Windows.UI;
using ClipModel = Temno.Core.Models.Clip;
using TextAlign = Temno.Core.Models.TextAlignment;
using TransformModel = Temno.Core.Models.Transform;

namespace Temno.App.Controls;

public sealed partial class InspectorControl : UserControl
{
    private void FillClipFields(ClipModel clip, bool multi)
    {
        _suppress = true;
        EnsureClipFields();
        BindMatte(ClipMatteRows, !multi && clip.MediaType == ClipType.image ? clip.MediaRef : null, clip.Id);
        var clips = multi
            ? _clipIds.Select(FindClip).OfType<ClipModel>().ToList()
            : [clip];
        if (clips.Count == 0) clips = [clip];

        var enabledTargets = EnabledTargetClipIds()
            .Select(FindClip)
            .OfType<ClipModel>()
            .ToList();
        if (enabledTargets.Count == 0) enabledTargets = clips;
        var allEnabled = enabledTargets.All(c => c.Enabled);
        var anyEnabled = enabledTargets.Any(c => c.Enabled);
        var mixedEnabled = anyEnabled && !allEnabled;

        ClipTitle.Text = multi ? $"{_clipIds.Count} clips" : ClipPresentation.Title(clip, _session?.Manifest);
        var disabledSuffix = !anyEnabled ? " · disabled" : mixedEnabled ? " · partially disabled" : "";
        ClipTypeLabel.Text = (clip.IsAdjustmentLayer ? "Tracks below" : multi
            ? $"batch · focused {clip.MediaType}"
            : _pairAudioId is not null ? $"{clip.MediaType} · A/V linked" : clip.MediaType.ToString())
            + disabledSuffix;
        ToolTipService.SetToolTip(ClipTypeLabel, $"Clip id {clip.Id}"); // The id is for tools, not the header

        ClipEnabledSwitch.IsOn = clip.Enabled;
        ClipEnabledRow.CanReset = !allEnabled;
        ToolTipService.SetToolTip(ClipEnabledSwitch, mixedEnabled
            ? "Enabled state differs across the selection. Toggle to apply to all (Shift+E)."
            : "Enable or disable clip (Shift+E)");

        StartBox.IsEnabled = !multi;
        DurationBox.IsEnabled = !multi;
        foreach (var button in new[] { OpacityKfStampBtn, ScaleKfStampBtn, PositionKfStampBtn, RotationKfStampBtn, CropKfStampBtn })
            button.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
        OpacityKfRow.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
        var adjustment = clips.Any(c => c.IsAdjustmentLayer);
        var retimable = InspectorRetimingPolicy.FilterRetimable(clips);
        var canRetime = InspectorRetimingPolicy.CanShowSpeed(clips);
        TransformSection.Title = adjustment ? "Blend" : "Transform";
        var geometry = adjustment ? Visibility.Collapsed : Visibility.Visible;
        ScaleRow.Visibility = PosXRow.Visibility = PosYRow.Visibility = RotationRow.Visibility = geometry;
        FlipControls.Visibility = CropSection.Visibility = geometry;
        // Nested sequence carriers and adjustment layers do not support retiming (matching Mac's
        // supportsRetiming filter and update_clips). Legacy saved retimed nests keep their stored
        // Speed intact on load and across non-speed edits, while the Inspector hides new speed edits.
        PlaybackSection.Visibility = canRetime ? Visibility.Visible : Visibility.Collapsed;
        SpeedRow.Visibility = canRetime ? Visibility.Visible : Visibility.Collapsed;
        SpeedBox.IsEnabled = canRetime;
        var geometryKeys = multi ? Visibility.Collapsed : geometry;
        ScaleKfRow.Visibility = PositionKfRow.Visibility = RotationKfRow.Visibility = CropKfRow.Visibility = geometryKeys;
        KeyframeLaneHost.Visibility = geometryKeys;
        KeyframeLanesTitle.Visibility = KeyframeLanesHint.Visibility = KeyframeGraph.Visibility = geometry;

        var canvasW = Math.Max(1, _session?.ActiveTimeline.Width ?? 1920);
        var canvasH = Math.Max(1, _session?.ActiveTimeline.Height ?? 1080);
        PosXBox.Spec = CenterSpec with { Default = Math.Round(canvasW / 2.0) };
        PosYBox.Spec = CenterSpec with { Default = Math.Round(canvasH / 2.0) };
        BindNumeric(StartBox, clip.StartFrame, clips, c => c.StartFrame);
        BindNumeric(DurationBox, clip.DurationFrames, clips, c => c.DurationFrames);
        RefreshAnimatableFields(clip, clips, multi);
        if (canRetime)
            BindNumeric(SpeedBox, clip.SupportsRetiming ? clip.Speed : retimable[0].Speed, retimable, c => c.Speed);
        FlipHBtn.IsChecked = clip.Transform.FlipHorizontal;
        FlipVBtn.IsChecked = clip.Transform.FlipVertical;
        var blendTags = clips.Select(c => string.IsNullOrEmpty(c.BlendMode) ? "normal" : c.BlendMode).ToList();
        if (clips.Count > 1 && !MixedValue.TryShared(blendTags, StringComparer.OrdinalIgnoreCase, out _))
            BlendModeBox.SelectedIndex = -1;
        else
            SelectBlend(clip.BlendMode);

        var timeline = _session?.ActiveTimeline;
        var rate = timeline?.Rate ?? new FrameRate(30);
        var dropFrame = timeline?.UsesDropFrame == true;
        TimingTimecodeText.Text = multi ? "" :
            $"{TimelineGeometry.FormatTimecodeFull(clip.StartFrame, rate.Nominal, dropFrame)} → {TimelineGeometry.FormatTimecodeFull(clip.EndFrame, rate.Nominal, dropFrame)}";

        // For a linked pair the Levels rows read and edit the audio partner.
        var levels = _pairAudioId is { } partnerId && FindClip(partnerId) is { } partner ? partner : clip;
        var volumeClips = multi ? clips : [levels];
        BindNumeric(FadeInBox, rate.SecondsForFrames(levels.FadeInFrames), volumeClips, c => rate.SecondsForFrames(c.FadeInFrames));
        BindNumeric(FadeOutBox, rate.SecondsForFrames(levels.FadeOutFrames), volumeClips, c => rate.SecondsForFrames(c.FadeOutFrames));
        var visual = clips.Where(c => InspectorClipTabs.HasVideoTab(c.MediaType)).ToList();
        if (visual.Count == 0) visual = [clip];
        BindNumeric(VideoFadeInBox, rate.SecondsForFrames(clip.FadeInFrames), visual, c => rate.SecondsForFrames(c.FadeInFrames));
        BindNumeric(VideoFadeOutBox, rate.SecondsForFrames(clip.FadeOutFrames), visual, c => rate.SecondsForFrames(c.FadeOutFrames));
        DenoiseSwitch.IsOn = levels.Effects?.Any(e => e.Type == ClipModel.DenoiseEffectType && e.Enabled) == true;

        LoadTextFields(clip, clips);
        LoadLottieFields(clip, multi);
        LoadGradeFields(clip, clips);
        PopulateEffects(clip, multi);
        PopulateMasks(clip, multi);
        LoadMulticamFields(clip);
        RebuildAvailableTabs(clip);
        ApplyTabVisibility();
        RefreshKeyframeStatus(clip);
        if (!multi)
            KeyframeGraph?.Bind(_session, clip.Id, PlayheadFrame, _pairAudioId);
        else
            KeyframeGraph?.Bind(null, null, PlayheadFrame);
        _suppress = false;
    }

    private void RefreshAnimatableFields(ClipModel clip, IReadOnlyList<ClipModel> clips, bool multi)
    {
        var frame = PlayheadFrame;
        var canvasW = Math.Max(1, _session?.ActiveTimeline.Width ?? 1920);
        var canvasH = Math.Max(1, _session?.ActiveTimeline.Height ?? 1080);

        // Every value carries the unit a user thinks in — percent, degrees, canvas pixels.
        // Sample at PlayheadFrame so keyframed clips always display their live value at the playhead.
        BindNumeric(OpacityBox, clip.RawOpacityAt(frame) * 100, clips, c => c.RawOpacityAt(frame) * 100);
        BindNumeric(ScaleBox, ScalePercentAt(clip, frame), clips, c => ScalePercentAt(c, frame));
        var sampledTransform = clip.TransformAt(frame);
        BindNumeric(PosXBox, sampledTransform.CenterX * canvasW, clips, c => c.TransformAt(frame).CenterX * canvasW);
        BindNumeric(PosYBox, sampledTransform.CenterY * canvasH, clips, c => c.TransformAt(frame).CenterY * canvasH);
        BindNumeric(RotBox, clip.RotationAt(frame), clips, c => c.RotationAt(frame));

        var sampledCrop = clip.CropAt(frame);
        BindNumeric(CropLBox, sampledCrop.Left * 100, clips, c => c.CropAt(frame).Left * 100);
        BindNumeric(CropTBox, sampledCrop.Top * 100, clips, c => c.CropAt(frame).Top * 100);
        BindNumeric(CropRBox, sampledCrop.Right * 100, clips, c => c.CropAt(frame).Right * 100);
        BindNumeric(CropBBox, sampledCrop.Bottom * 100, clips, c => c.CropAt(frame).Bottom * 100);

        var levels = _pairAudioId is { } partnerId && FindClip(partnerId) is { } partner ? partner : clip;
        var volumeClips = multi ? clips : [levels];
        double VolumeDisplayDb(ClipModel c)
            => KeyframeCommands.LiveVolumeKfDb(c, frame) ?? VolumeScale.DbFromLinear(c.Volume);
        BindNumeric(VolumeDbBox, VolumeDisplayDb(levels), volumeClips, VolumeDisplayDb);
        UpdateVolumeLinearLabel(levels, VolumeDbBox.IsMixed, frame);
    }

    /// <summary>
    /// Refreshes Pos X / Pos Y / Scale / Rotation (and transform keyframe state)
    /// live during a direct preview drag, handle resize, or rotation without rebuilding the Inspector
    /// or opening a competing live edit.
    /// </summary>
    public void RefreshLiveTransformReadout(string clipId)
    {
        if (_suppress || _session is null || string.IsNullOrEmpty(_clipId) || _clipIds.Count == 0)
            return;
        if (!string.Equals(_clipId, clipId, StringComparison.Ordinal) && !_clipIds.Contains(clipId))
            return;
        if (FindClip(_clipId) is not { } focused)
            return;

        var multi = _clipIds.Count > 1;
        var clips = multi
            ? _clipIds.Select(FindClip).OfType<ClipModel>().ToList()
            : [focused];
        if (clips.Count == 0) clips = [focused];

        var frame = PlayheadFrame;
        var canvasW = Math.Max(1, _session.ActiveTimeline.Width);
        var canvasH = Math.Max(1, _session.ActiveTimeline.Height);
        var sampledTransform = focused.TransformAt(frame);

        _suppress = true;
        try
        {
            BindNumeric(ScaleBox, ScalePercentAt(focused, frame), clips, c => ScalePercentAt(c, frame));
            BindNumeric(PosXBox, sampledTransform.CenterX * canvasW, clips, c => c.TransformAt(frame).CenterX * canvasW);
            BindNumeric(PosYBox, sampledTransform.CenterY * canvasH, clips, c => c.TransformAt(frame).CenterY * canvasH);
            BindNumeric(RotBox, focused.RotationAt(frame), clips, c => c.RotationAt(frame));
        }
        finally
        {
            _suppress = false;
        }

        if (!multi && (focused.PositionTrack is { IsActive: true }
            || focused.ScaleTrack is { IsActive: true }
            || focused.RotationTrack is { IsActive: true }))
        {
            RefreshKeyframeStatus(focused);
            KeyframeGraph?.Refresh();
        }
    }

    /// <summary>Legacy alias retained for callers expecting the position-only name.</summary>
    public void RefreshLivePositionReadout(string clipId) => RefreshLiveTransformReadout(clipId);

    private void UpdateVolumeLinearLabel(ClipModel levels, bool isMixed, int frame)
    {
        if (isMixed)
        {
            VolumeLinearLabel.Text = "Linear: " + MixedValue.Marker;
            return;
        }
        if (KeyframeCommands.LiveVolumeKfDb(levels, frame) is { } kfDb)
        {
            var effective = levels.Volume * VolumeScale.LinearFromDb(kfDb);
            VolumeLinearLabel.Text = VolumeScale.IsMuted(effective)
                ? "Linear: 0 (−∞ dB · keyframed)"
                : $"Linear: {effective:0.###} (keyframed)";
            return;
        }
        VolumeLinearLabel.Text = VolumeScale.IsMuted(levels.Volume)
            ? "Linear: 0 (−∞ dB)"
            : $"Linear: {levels.Volume:0.###}";
    }

    private void KeyframeGraph_Edited(object? sender, EventArgs e)
    {
        ClipEdited?.Invoke(this, EventArgs.Empty);
        if (!string.IsNullOrEmpty(_clipId) && FindClip(_clipId) is { } c)
        {
            _suppress = true;
            try
            {
                RefreshAnimatableFields(c, [c], multi: false);
            }
            finally
            {
                _suppress = false;
            }
            RefreshKeyframeStatus(c);
        }
    }

    private void KeyframeGraph_Seek(object? sender, int frame)
        => SeekPlayheadRequested?.Invoke(this, frame);

    private void LoadLottieFields(ClipModel clip, bool multi)
    {
        LottieSlotsList.Children.Clear();
        if (multi || clip.MediaType != ClipType.lottie || _session is null)
        {
            LottieSection.Visibility = Visibility.Collapsed;
            return;
        }

        LottieSection.Visibility = Visibility.Visible;
        var entry = _session.Resolver.Entry(clip.MediaRef);
        var path = _session.Resolver.ResolvePath(clip.MediaRef);

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            LottieSizeText.Text = entry is { SourceWidth: > 0, SourceHeight: > 0 }
                ? $"{entry.SourceWidth} × {entry.SourceHeight}"
                : "—";
            LottieFpsText.Text = entry?.SourceFps is { } fps and > 0
                ? $"{fps:0.##} fps"
                : "—";
            LottieLengthText.Text = entry is { Duration: > 0 }
                ? $"{entry.Duration:0.##} s"
                : "—";
            LottieFontsStatusText.Text = "File offline";
            LottieMissingFontsCard.Visibility = Visibility.Collapsed;
            LottieSlotsHeader.Text = "Template slots";
            LottieSlotsList.Children.Add(new TextBlock
            {
                Text = "Relink the Lottie file to inspect fonts and slots.",
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            return;
        }

        LottieMetadata meta;
        try
        {
            meta = ThorVgLottieEngine.Shared.Inspect(path);
        }
        catch (Exception ex)
        {
            LottieSizeText.Text = "—";
            LottieFpsText.Text = "—";
            LottieLengthText.Text = "—";
            LottieFontsStatusText.Text = "Unreadable file";
            LottieMissingFontsCard.Visibility = Visibility.Visible;
            LottieMissingFontsText.Text = ex.Message;
            LottieSlotsHeader.Text = "Template slots";
            return;
        }

        var kindTag = meta.IsDotLottie ? " (.lottie)" : "";
        LottieSizeText.Text = $"{meta.Width} × {meta.Height}{kindTag}";
        LottieFpsText.Text = string.Create(CultureInfo.InvariantCulture, $"{meta.Fps:0.##} fps");
        LottieLengthText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{meta.DurationSeconds:0.##} s · {meta.FrameCount} frames");

        if (meta.MissingFonts.Count > 0)
        {
            LottieFontsStatusText.Text = $"{meta.MissingFonts.Count} missing";
            LottieMissingFontsCard.Visibility = Visibility.Visible;
            LottieMissingFontsText.Text = string.Join(", ", meta.MissingFonts);
        }
        else if (meta.Fonts.Count == 0)
        {
            LottieFontsStatusText.Text = "No text fonts";
            LottieMissingFontsCard.Visibility = Visibility.Collapsed;
        }
        else if (meta.Fonts.All(f => f.HasEmbeddedGlyphs))
        {
            LottieFontsStatusText.Text = $"{meta.Fonts.Count} embedded";
            LottieMissingFontsCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            LottieFontsStatusText.Text = $"{meta.Fonts.Count} resolved";
            LottieMissingFontsCard.Visibility = Visibility.Collapsed;
        }

        if (meta.Slots.Count == 0)
        {
            LottieSlotsHeader.Text = "Template slots (0)";
            LottieSlotsList.Children.Add(new TextBlock
            {
                Text = "No text layers or colour slots found.",
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            return;
        }

        LottieSlotsHeader.Text = $"Template slots ({meta.Slots.Count} · read-only)";
        foreach (var slot in meta.Slots.Take(12))
        {
            var row = new Grid
            {
                ColumnSpacing = AppTheme.Spacing.Sm,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

            if (slot.Kind == LottieSlotKind.Color && slot.ColorRgba is { Length: >= 3 } rgba)
            {
                var r = (byte)Math.Clamp(Math.Round(rgba[0] * 255.0), 0, 255);
                var g = (byte)Math.Clamp(Math.Round(rgba[1] * 255.0), 0, 255);
                var b = (byte)Math.Clamp(Math.Round(rgba[2] * 255.0), 0, 255);
                var a = rgba.Length >= 4 ? (byte)Math.Clamp(Math.Round(rgba[3] * 255.0), 0, 255) : (byte)255;
                var swatch = new Border
                {
                    Width = AppTheme.Spacing.MdLg,
                    Height = AppTheme.Spacing.MdLg,
                    CornerRadius = AppTheme.CornerRadius.Xs,
                    Background = new SolidColorBrush(Color.FromArgb(a, r, g, b)),
                    BorderBrush = AppTheme.Border.PrimaryBrush,
                    BorderThickness = new Thickness(AppTheme.BorderWidth.Hairline),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(swatch, 0);
                row.Children.Add(swatch);
            }
            else
            {
                var badge = new Border
                {
                    Padding = AppTheme.Padding.SmXxs,
                    CornerRadius = AppTheme.CornerRadius.Xs,
                    Background = AppTheme.Background.RaisedBrush,
                    BorderBrush = AppTheme.Border.SubtleBrush,
                    BorderThickness = new Thickness(AppTheme.BorderWidth.Hairline),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = slot.Kind == LottieSlotKind.Text ? "T" : "•",
                        FontSize = AppTheme.FontSize.Xs,
                        Foreground = AppTheme.Text.TertiaryBrush,
                    },
                };
                Grid.SetColumn(badge, 0);
                row.Children.Add(badge);
            }

            var nameText = new TextBlock
            {
                Text = slot.Id,
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.SecondaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(nameText, 1);
            row.Children.Add(nameText);

            var valueText = new TextBlock
            {
                Text = slot.DisplayValue ?? "—",
                FontSize = AppTheme.FontSize.Xs,
                FontFamily = slot.Kind == LottieSlotKind.Color ? AppTheme.FontFamily.Mono : AppTheme.FontFamily.Ui,
                Foreground = AppTheme.Text.TertiaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 120,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(valueText, 2);
            row.Children.Add(valueText);

            var tip = slot.LayerName is { Length: > 0 } ln && !string.Equals(ln, slot.Id, StringComparison.OrdinalIgnoreCase)
                ? $"{slot.Id} ({slot.Source} · {ln}): {slot.DisplayValue}"
                : $"{slot.Id} ({slot.Source}): {slot.DisplayValue}";
            ToolTipService.SetToolTip(row, tip);
            LottieSlotsList.Children.Add(row);
        }

        if (meta.Slots.Count > 12)
        {
            LottieSlotsList.Children.Add(new TextBlock
            {
                Text = $"+ {meta.Slots.Count - 12} more slots",
                FontSize = AppTheme.FontSize.Xs,
                Foreground = AppTheme.Text.TertiaryBrush,
            });
        }
    }

    private void LoadMulticamFields(ClipModel clip)
    {
        var group = string.IsNullOrEmpty(clip.MulticamGroupId) || _session is null
            ? null
            : MulticamCommands.FindGroup(_session, clip.MulticamGroupId);
        if (group is null)
        {
            MulticamGroupNameLabel.Text = "";
            MulticamCurrentAngleLabel.Text = "";
            MulticamMembersLabel.Text = "";
            MulticamAngleBox.Items.Clear();
            MulticamSwitchBtn.IsEnabled = false;
            return;
        }

        MulticamGroupNameLabel.Text = string.IsNullOrWhiteSpace(group.Name) ? group.Id : group.Name;
        var current = group.MemberByMediaRef(clip.MediaRef);
        MulticamCurrentAngleLabel.Text = current is null
            ? $"Media: {clip.MediaRef}"
            : $"Current angle: {current.AngleLabel} ({current.Kind})";

        var lines = group.Members.Select(m =>
        {
            var master = m.Id == group.MasterMemberId ? " · master" : "";
            var conf = m.Sync.Locked ? "locked" : $"conf {m.Sync.Confidence:0.###}";
            return $"• {m.AngleLabel} [{m.Kind}]  offset {m.Sync.OffsetSeconds:0.###}s ({conf}){master}";
        });
        MulticamMembersLabel.Text = string.Join("\n", lines);

        MulticamAngleBox.Items.Clear();
        foreach (var angle in group.Angles)
        {
            MulticamAngleBox.Items.Add(new ComboBoxItem
            {
                Content = angle.AngleLabel,
                Tag = angle.AngleLabel,
                IsEnabled = angle.MediaRef != clip.MediaRef,
            });
        }
        // Prefer first different angle
        var pick = -1;
        for (var i = 0; i < MulticamAngleBox.Items.Count; i++)
        {
            if (MulticamAngleBox.Items[i] is ComboBoxItem { IsEnabled: true })
            {
                pick = i;
                break;
            }
        }
        MulticamAngleBox.SelectedIndex = pick >= 0 ? pick : (MulticamAngleBox.Items.Count > 0 ? 0 : -1);
        MulticamSwitchBtn.IsEnabled = MulticamAngleBox.SelectedItem is ComboBoxItem { Tag: string t }
            && !string.Equals(t, current?.AngleLabel, StringComparison.OrdinalIgnoreCase);
    }

    private void LoadTextFields(ClipModel clip, IReadOnlyList<ClipModel> clips)
    {
        if (!clips.Any(c => c.MediaType == ClipType.text || !string.IsNullOrEmpty(c.TextContent))) return;
        EnsureTextRows();
        TextContentBox.Text = clip.TextContent ?? "";
        _lastContentText = TextContentBox.Text;
        // The style rows are the shared control; LoadTextFields only feeds it the clip's
        // style (or a fresh default) and the animate rows below keep their own widgets.
        var style = ReadTextStyle(clip) ?? new TextStyle();
        TextStyleRows.Defaults = new TextStyle();
        TextStyleRows.Value = style;

        static string AnimPreset(ClipModel c)
        {
            var preset = ReadTextAnimation(c)?.Preset ?? "off";
            if (string.IsNullOrEmpty(preset) || preset == "none") preset = "off";
            return preset;
        }

        var presets = clips.Select(AnimPreset).ToList();
        if (clips.Count > 1 && !MixedValue.TryShared(presets, StringComparer.OrdinalIgnoreCase, out _))
            TextAnimationBox.SelectedIndex = -1;
        else
            SelectAnimationPreset(AnimPreset(clip));
        var animation = ReadTextAnimation(clip);
        TextHighlightWell.ColorValue = CloneHighlight(animation?.Highlight ?? TextAnimation.DefaultHighlight);
        TextHighlightOptions.Load(animation);
        SyncTextHighlightRows();
        BindNumeric(
            TextAnimPerWordBox,
            ReadTextAnimation(clip)?.PerWordFrames > 0 ? ReadTextAnimation(clip)!.PerWordFrames : 6,
            clips,
            c => ReadTextAnimation(c)?.PerWordFrames > 0 ? ReadTextAnimation(c)!.PerWordFrames : 6);
    }

    private static TextAnimation? ReadTextAnimation(Clip clip)
    {
        if (clip.TextAnimation is not { } el) return null;
        try
        {
            return JsonSerializer.Deserialize<TextAnimation>(el.GetRawText(), JsonOptions.ForProject);
        }
        catch
        {
            return null;
        }
    }

    private void SelectAnimationPreset(string preset)
    {
        for (var i = 0; i < TextAnimationBox.Items.Count; i++)
        {
            if (TextAnimationBox.Items[i] is ComboBoxItem { Tag: string t }
                && string.Equals(t, preset, StringComparison.OrdinalIgnoreCase))
            {
                TextAnimationBox.SelectedIndex = i;
                return;
            }
        }
        TextAnimationBox.SelectedIndex = 0;
    }

    private void TextAnimation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncTextHighlightRows();
        if (_suppress) return;
        if (TextAnimationBox.SelectedIndex < 0) return;
        CommitTextPatch(includeContent: false, includeAnimation: true);
    }

    /// <summary>Highlight colour shows for per-word presets; block options only for Highlight Block.</summary>
    private void SyncTextHighlightRows()
    {
        if (TextHighlightRow is null || TextHighlightOptions is null) return;
        var preset = TextAnimationBox.SelectedItem is ComboBoxItem { Tag: string t } ? t : "off";
        TextHighlightRow.Visibility = TextAnimation.UsesHighlight(preset) ? Visibility.Visible : Visibility.Collapsed;
        TextHighlightOptions.Visibility = preset == "highlightBlock" ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextStyle.RGBA CloneHighlight(TextStyle.RGBA c) => new() { R = c.R, G = c.G, B = c.B, A = c.A };

    /// <summary>The pinned clip header takes the panel inset on three sides; the scroll below it owns the fourth.</summary>
    public Thickness ClipHeaderPadding => new(
        AppTheme.Padding.R3Panel.Left, AppTheme.Padding.R3Panel.Top, AppTheme.Padding.R3Panel.Right, AppTheme.Spacing.None);

    /// <summary>
    /// Under the pinned clip header the scroll starts where the header's tab bar ends, the same
    /// <c>Spacing.Xxs</c> the tab panes always sat below it; with no clip it keeps the full inset.
    /// </summary>
    public Thickness InspectorScrollPadding(Visibility clipFields) => clipFields == Visibility.Visible
        ? new Thickness(AppTheme.Padding.R3Panel.Left, AppTheme.Spacing.Xxs, AppTheme.Padding.R3Panel.Right, AppTheme.Padding.R3Panel.Bottom)
        : AppTheme.Padding.R3Panel;

    private IReadOnlyList<string> EnabledTargetClipIds()
        => _pairAudioId is { } pairId && !string.IsNullOrEmpty(_clipId)
            ? [_clipId, pairId]
            : _clipIds;

    private void ClipEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress || _session is null || _clipIds.Count == 0) return;
        ApplyClipEnabled(ClipEnabledSwitch.IsOn);
    }

    private void ClipEnabledRow_ResetRequested(object? sender, EventArgs e)
    {
        if (_suppress || _session is null || _clipIds.Count == 0) return;
        ApplyClipEnabled(true);
    }

    private void ApplyClipEnabled(bool enabled)
    {
        if (_session is null) return;
        var targets = EnabledTargetClipIds();
        if (targets.Count == 0) return;
        EndLiveEdit(commit: true);
        var result = EditCommands.SetClipsEnabled(_session, targets, enabled, expandLinks: false);
        if (result.Ok)
            ClipEdited?.Invoke(this, EventArgs.Empty);
        RefreshFieldsPreservingSelection();
    }
}
