using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Editing;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Project;
using Temno.Core.Ui;
using Temno.Mcp;
using Temno.Media.Export;
using Windows.Storage.Pickers;

namespace Temno.App.Controls.Export;

public enum ExportDialogAction
{
    Dismissed,
    CancelPendingJobs,
    ExportVideo,
    ExportStillFrame,
    ExportFcpXml,
    ExportXmeml,
    ExportTemnoPackage,
    RetryAudio,
    DiscardRecovery,
}

public sealed record ExportDialogResult(
    ExportDialogAction Action,
    ExportPreset? Preset = null,
    string? OutputPath = null,
    bool PreferHardware = true,
    ExportRange? Range = null,
    StillImageFormat StillFormat = StillImageFormat.Png,
    int StillFrame = 0,
    int? StillWidth = null,
    int? StillHeight = null,
    string? RecoveryId = null,
    ExportAudioSettings? RetrySettings = null);

/// <summary>
/// Export modal sheet: video (full or In-to-Out range, queued), still frame (PNG / JPEG via export path),
/// plus FCPXML / XMEML / self-contained .temno package.
/// Preserves every <c>Export.*</c> AutomationId and AutomationName.
/// </summary>
public static class ExportDialog
{
    public static async Task<ExportDialogResult> ShowAsync(
        XamlRoot xamlRoot,
        DispatcherQueue dispatcherQueue,
        Timeline timeline,
        string projectName,
        int playheadFrame = 0,
        bool initialStillFrame = false,
        string? openPackagePath = null)
    {
        var stillFrame = TimelineGeometry.MonitorPictureFrame(playheadFrame, timeline.TotalFrames);
        var hasMarkedRange = ExportRange.TryFromMarks(timeline, out var markedRange, out _);

        var formatBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = initialStillFrame ? 1 : 0 };
        formatBox.Items.Add("Video");
        formatBox.Items.Add("Still Frame (PNG / JPEG)");
        formatBox.Items.Add("Final Cut Pro XML (FCPXML)");
        formatBox.Items.Add("Premiere / Resolve XML (XMEML)");
        formatBox.Items.Add("Self-contained .temno package");

        var rangeBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var fullDurationTc = TimelineGeometry.FormatTimecodeFull(timeline.TotalFrames, timeline.Fps, timeline.UsesDropFrame);
        rangeBox.Items.Add(new ComboBoxItem { Content = $"Entire timeline · {fullDurationTc}" });
        if (hasMarkedRange)
        {
            var inTc = TimelineGeometry.FormatTimecodeFull(markedRange.StartFrame, timeline.Fps, timeline.UsesDropFrame);
            var outTc = TimelineGeometry.FormatTimecodeFull(markedRange.EndFrame, timeline.Fps, timeline.UsesDropFrame);
            var spanTc = TimelineGeometry.FormatTimecodeFull(markedRange.FrameCount, timeline.Fps, timeline.UsesDropFrame);
            rangeBox.Items.Add(new ComboBoxItem { Content = $"In to Out · {inTc} – {outTc} ({spanTc})" });
            rangeBox.SelectedIndex = 1;
        }
        else
        {
            rangeBox.Items.Add(new ComboBoxItem { Content = "In to Out (set I / O on timeline)", IsEnabled = false });
            rangeBox.SelectedIndex = 0;
        }

        var stillFormatBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        stillFormatBox.Items.Add("PNG (lossless)");
        stillFormatBox.Items.Add("JPEG (high quality)");
        var stillSizeBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        stillSizeBox.Items.Add($"Match Timeline · {timeline.Width} × {timeline.Height}");
        stillSizeBox.Items.Add($"Thumbnail · {StillFrameExport.ThumbnailPresetWidth} × {StillFrameExport.ThumbnailPresetHeight}");
        stillSizeBox.Items.Add("Custom");
        var stillCustomWidthField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " px",
                Minimum = ExportOutputSize.MinDimension,
                Maximum = ExportOutputSize.MaxDimension,
                Step = 2,
                Decimals = 0,
                UnitsPerPixel = 4,
                Default = StillFrameExport.ThumbnailPresetWidth,
            },
            Value = StillFrameExport.ThumbnailPresetWidth,
        };
        var stillCustomHeightField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " px",
                Minimum = ExportOutputSize.MinDimension,
                Maximum = ExportOutputSize.MaxDimension,
                Step = 2,
                Decimals = 0,
                UnitsPerPixel = 4,
                Default = StillFrameExport.ThumbnailPresetHeight,
            },
            Value = StillFrameExport.ThumbnailPresetHeight,
        };
        var stillFrameTc = TimelineGeometry.FormatTimecodeFull(stillFrame, timeline.Fps, timeline.UsesDropFrame);
        var stillFrameReadout = new TextBlock
        {
            Text = $"Frame {stillFrame} · {stillFrameTc}",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = AppTheme.Text.PrimaryBrush,
            FontSize = AppTheme.FontSize.Md,
            FontFamily = AppTheme.FontFamily.Mono,
        };

        var codecBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        codecBox.Items.Add("H.264");
        codecBox.Items.Add("H.265");
        codecBox.Items.Add("ProRes");
        codecBox.Items.Add("HEVC 10-bit HDR");
        var qualityBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        qualityBox.Items.Add("Standard");
        qualityBox.Items.Add("High");
        qualityBox.Items.Add("Maximum");
        var proresProfileBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 3 };
        proresProfileBox.Items.Add("Proxy");
        proresProfileBox.Items.Add("LT");
        proresProfileBox.Items.Add("422");
        proresProfileBox.Items.Add("HQ");
        proresProfileBox.Items.Add("4444");
        var resBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        resBox.Items.Add(ExportOutputSize.ChoiceLabel(ExportResolution.MatchTimeline, timeline.Width, timeline.Height));
        resBox.Items.Add(ExportOutputSize.ChoiceLabel(ExportResolution.R720p, timeline.Width, timeline.Height));
        resBox.Items.Add(ExportOutputSize.ChoiceLabel(ExportResolution.R1080p, timeline.Width, timeline.Height));
        resBox.Items.Add(ExportOutputSize.ChoiceLabel(ExportResolution.R1440p, timeline.Width, timeline.Height));
        resBox.Items.Add(ExportOutputSize.ChoiceLabel(ExportResolution.R4k, timeline.Width, timeline.Height));
        resBox.Items.Add("Custom");
        var customWidthField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " px",
                Minimum = ExportOutputSize.MinDimension,
                Maximum = ExportOutputSize.MaxDimension,
                Step = 2,
                Decimals = 0,
                UnitsPerPixel = 4,
                Default = timeline.Width,
            },
            Value = timeline.Width,
        };
        var customHeightField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " px",
                Minimum = ExportOutputSize.MinDimension,
                Maximum = ExportOutputSize.MaxDimension,
                Step = 2,
                Decimals = 0,
                UnitsPerPixel = 4,
                Default = timeline.Height,
            },
            Value = timeline.Height,
        };
        var allowUpscaleBox = new CheckBox
        {
            Content = "Allow upscale",
            IsChecked = false,
            FontSize = AppTheme.FontSize.Md,
        };
        var fpsBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        fpsBox.Items.Add(ExportFrameRate.MatchTimelineLabel(timeline.Rate.FramesPerSecond));
        foreach (var fpsPreset in ExportFrameRate.Presets)
            fpsBox.Items.Add(fpsPreset.Label);
        var customFpsIndex = ExportFrameRate.Presets.Count + 1;
        fpsBox.Items.Add("Custom");
        var customFpsField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " fps",
                Minimum = ExportFrameRate.MinFps,
                Maximum = ExportFrameRate.MaxFps,
                Step = 1,
                Decimals = 0,
                UnitsPerPixel = 0.25,
                Default = Math.Clamp(timeline.Fps, (int)ExportFrameRate.MinFps, (int)ExportFrameRate.MaxFps),
            },
            Value = Math.Clamp(timeline.Fps, (int)ExportFrameRate.MinFps, (int)ExportFrameRate.MaxFps),
        };
        var prefs = UserPreferences.Load();
        var hardwareBox = new CheckBox
        {
            Content = "Prefer hardware",
            IsChecked = prefs.ResolvePreferHardwareEncode(),
            FontSize = AppTheme.FontSize.Md,
        };
        var defaultTargetMbps = Math.Clamp(
            Math.Round(ExportEncodeArguments.DefaultBitrateMbps(timeline.Width, timeline.Height, VideoCodec.H264), 1),
            ExportPreset.MinBitrateMbps, ExportPreset.MaxBitrateMbps);
        var useTargetBitrateBox = new CheckBox
        {
            Content = "Use target bitrate",
            IsChecked = false,
            FontSize = AppTheme.FontSize.Md,
        };
        var targetBitrateField = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " Mbps",
                Minimum = ExportPreset.MinBitrateMbps,
                Maximum = ExportPreset.MaxBitrateMbps,
                Step = 0.5,
                Decimals = 1,
                UnitsPerPixel = 0.25,
                Default = defaultTargetMbps,
            },
            Value = defaultTargetMbps,
            IsEnabled = false,
        };

        StillImageFormat CurrentStillFormat() => stillFormatBox.SelectedIndex == 1 ? StillImageFormat.Jpeg : StillImageFormat.Png;
        var videoFileName = projectName + ".mp4";
        var stillFileName = StillFrameExport.DefaultFileName(projectName, stillFrame, timeline.Fps, timeline.UsesDropFrame, StillImageFormat.Png);
        var activeFileNameMode = initialStillFrame ? 1 : 0;
        var fileNameBox = new TextBox { Text = initialStillFrame ? stillFileName : videoFileName };
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var folderBox = new TextBox { Text = folder };
        AutomationProperties.SetName(fileNameBox, "Export file name");
        AutomationProperties.SetName(folderBox, "Export folder");
        AutomationProperties.SetName(formatBox, "Export format");
        AutomationProperties.SetAutomationId(rangeBox, "Export.Range");
        AutomationProperties.SetName(rangeBox, "Export range");
        AutomationProperties.SetAutomationId(stillFormatBox, "Export.StillFormat");
        AutomationProperties.SetName(stillFormatBox, "Still image format");
        AutomationProperties.SetAutomationId(stillSizeBox, "Export.StillSize");
        AutomationProperties.SetName(stillSizeBox, "Still frame size");
        AutomationProperties.SetAutomationId(stillCustomWidthField, "Export.StillCustomWidth");
        AutomationProperties.SetName(stillCustomWidthField, "Still width");
        AutomationProperties.SetAutomationId(stillCustomHeightField, "Export.StillCustomHeight");
        AutomationProperties.SetName(stillCustomHeightField, "Still height");
        AutomationProperties.SetAutomationId(stillFrameReadout, "Export.StillFrameInfo");
        AutomationProperties.SetName(stillFrameReadout, "Playhead frame");
        AutomationProperties.SetName(codecBox, "Export codec");
        AutomationProperties.SetAutomationId(qualityBox, "Export.Quality");
        AutomationProperties.SetName(qualityBox, "Export quality");
        AutomationProperties.SetAutomationId(proresProfileBox, "Export.ProResProfile");
        AutomationProperties.SetName(proresProfileBox, "ProRes profile");
        AutomationProperties.SetName(resBox, "Export resolution");
        AutomationProperties.SetAutomationId(customWidthField, "Export.CustomWidth");
        AutomationProperties.SetName(customWidthField, "Export width");
        AutomationProperties.SetAutomationId(customHeightField, "Export.CustomHeight");
        AutomationProperties.SetName(customHeightField, "Export height");
        AutomationProperties.SetName(allowUpscaleBox, "Allow upscale");
        AutomationProperties.SetAutomationId(fpsBox, "Export.FrameRate");
        AutomationProperties.SetName(fpsBox, "Export frame rate");
        AutomationProperties.SetAutomationId(customFpsField, "Export.CustomFps");
        AutomationProperties.SetName(customFpsField, "Custom export frame rate");
        AutomationProperties.SetAutomationId(useTargetBitrateBox, "Export.UseTargetBitrate");
        AutomationProperties.SetName(useTargetBitrateBox, "Use target bitrate");
        AutomationProperties.SetAutomationId(targetBitrateField, "Export.TargetBitrate");
        AutomationProperties.SetName(targetBitrateField, "Target video bitrate");
        ToolTipService.SetToolTip(rangeBox, "Export the entire timeline or only the frames between the In and Out marks.");
        ToolTipService.SetToolTip(stillFormatBox, "PNG is lossless; JPEG creates a smaller high-quality image for thumbnails.");
        ToolTipService.SetToolTip(stillSizeBox, "Render the playhead frame at timeline resolution, 1280×720 thumbnail size, or a custom size.");
        ToolTipService.SetToolTip(stillCustomWidthField, "Custom still width in pixels (2–7680). A different aspect is fitted inside with black bars.");
        ToolTipService.SetToolTip(stillCustomHeightField, "Custom still height in pixels (2–7680). A different aspect is fitted inside with black bars.");
        ToolTipService.SetToolTip(qualityBox, "Target visual quality across both hardware and software encoders. High and Maximum raise detail and file size.");
        ToolTipService.SetToolTip(proresProfileBox, "ProRes profile (Proxy, LT, 422, HQ, or 4444). ProRes sets its data rate from the profile.");
        ToolTipService.SetToolTip(customWidthField, "Custom export width in pixels. Must be even. A different shape is fitted inside with black bars.");
        ToolTipService.SetToolTip(customHeightField, "Custom export height in pixels. Must be even. A different shape is fitted inside with black bars.");
        ToolTipService.SetToolTip(allowUpscaleBox, "Allow a custom size larger than the timeline.");
        ToolTipService.SetToolTip(fpsBox, "Output frame rate. Match Timeline keeps the timeline's native rate.");
        ToolTipService.SetToolTip(customFpsField, "Custom export frame rate (1–120 fps).");
        ToolTipService.SetToolTip(useTargetBitrateBox, "Override automatic quality mode with a specific average video bitrate.");
        ToolTipService.SetToolTip(targetBitrateField, "Target average video bitrate in Mbps (0.1–1000). Overrides Quality.");
        var validation = new InfoBar { Severity = InfoBarSeverity.Error, IsOpen = false, IsClosable = true };
        Grid Row(string label, FrameworkElement value)
        {
            var row = new Grid { ColumnSpacing = AppTheme.Spacing.Lg };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AppTheme.ComponentSize.ExportLabelWidth) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = AppTheme.Text.TertiaryBrush,
                FontSize = AppTheme.FontSize.SmMd,
            });
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            return row;
        }
        var body = new StackPanel
        {
            Spacing = AppTheme.Spacing.Md,
            Width = Math.Min(AppTheme.ComponentSize.ExportContentMaxWidth,
                Math.Max(AppTheme.ComponentSize.DialogMinContentWidth, xamlRoot.Size.Width - AppTheme.ComponentSize.DialogHorizontalInset)),
        };
        var panel = new StackPanel { Spacing = AppTheme.Spacing.Md };
        body.Children.Add(panel);
        var summaryText = new TextBlock
        {
            Foreground = AppTheme.Text.SecondaryBrush,
            Margin = AppTheme.Padding.BottomSmMd,
            FontSize = AppTheme.FontSize.SmMd,
        };
        panel.Children.Add(summaryText);
        panel.Children.Add(Row("Format", formatBox));
        var rangeRow = Row("Range", rangeBox);
        var stillFrameRow = Row("Playhead", stillFrameReadout);
        var stillFormatRow = Row("Image", stillFormatBox);
        var stillSizeRow = Row("Size", stillSizeBox);
        var stillCustomWidthRow = Row("Width", stillCustomWidthField);
        var stillCustomHeightRow = Row("Height", stillCustomHeightField);
        var codecRow = Row("Codec", codecBox);
        var qualityRow = Row("Quality", qualityBox);
        var proresProfileRow = Row("Profile", proresProfileBox);
        var resolutionRow = Row("Resolution", resBox);
        var customWidthRow = Row("Width", customWidthField);
        var customHeightRow = Row("Height", customHeightField);
        var upscaleRow = Row("Upscale", allowUpscaleBox);
        var fpsRow = Row("Frame Rate", fpsBox);
        var customFpsRow = Row("Custom FPS", customFpsField);
        proresProfileRow.Visibility = customWidthRow.Visibility = customHeightRow.Visibility = upscaleRow.Visibility = customFpsRow.Visibility = Visibility.Collapsed;
        stillFrameRow.Visibility = stillFormatRow.Visibility = stillSizeRow.Visibility = stillCustomWidthRow.Visibility = stillCustomHeightRow.Visibility = Visibility.Collapsed;
        var hardwareRow = Row("Hardware", hardwareBox);
        var targetBitrateRow = Row("Target bitrate", targetBitrateField);
        targetBitrateRow.Opacity = AppTheme.Opacity.Strong;
        var advancedPanel = new StackPanel { Spacing = AppTheme.Spacing.Md };
        advancedPanel.Children.Add(Row("Bitrate mode", useTargetBitrateBox));
        advancedPanel.Children.Add(targetBitrateRow);
        var advancedSection = new Expander
        {
            Header = "Advanced",
            Content = advancedPanel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(advancedSection, "Export.Advanced");
        AutomationProperties.SetName(advancedSection, "Advanced video settings");
        ToolTipService.SetToolTip(advancedSection, "Optional target video bitrate override.");
        panel.Children.Add(rangeRow);
        panel.Children.Add(stillFrameRow);
        panel.Children.Add(stillFormatRow);
        panel.Children.Add(stillSizeRow);
        panel.Children.Add(stillCustomWidthRow);
        panel.Children.Add(stillCustomHeightRow);
        panel.Children.Add(codecRow);
        panel.Children.Add(qualityRow);
        panel.Children.Add(proresProfileRow);
        panel.Children.Add(resolutionRow);
        panel.Children.Add(customWidthRow);
        panel.Children.Add(customHeightRow);
        panel.Children.Add(upscaleRow);
        panel.Children.Add(fpsRow);
        panel.Children.Add(customFpsRow);
        panel.Children.Add(hardwareRow);
        panel.Children.Add(advancedSection);
        ComboBox AudioChoice(string name, int selected, params string[] choices)
        {
            var box = new ComboBox { ItemsSource = choices, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(box, name);
            ToolTipService.SetToolTip(box, name);
            return box;
        }
        var audioCodec = AudioChoice("Audio codec", 0, "AAC", "24-bit PCM (MOV)");
        int[] bitrates = [128, 192, 256, 320];
        var audioBitrate = AudioChoice("AAC bitrate", 2, "128 kbps", "192 kbps", "256 kbps", "320 kbps");
        var audioRate = AudioChoice("Sample rate", 0, "48 kHz", "44.1 kHz");
        var audioChannels = AudioChoice("Channels", 0, "Stereo", "Mono");
        audioChannels.SelectionChanged += (_, _) =>
        {
            var selected = audioBitrate.SelectedIndex;
            string[] choices = audioChannels.SelectedIndex == 1 ? ["128 kbps", "192 kbps", "256 kbps"]
                : ["128 kbps", "192 kbps", "256 kbps", "320 kbps"];
            audioBitrate.ItemsSource = choices;
            audioBitrate.SelectedIndex = Math.Clamp(selected, 0, choices.Length - 1);
        };
        var target = AudioChoice("Loudness target", 0, "Off", "YouTube / Spotify (−14 LUFS)", "Podcast (−16 LUFS)", "EBU R128 (−23 LUFS)", "Custom");
        var customTarget = new UnitNumberField
        {
            Spec = new UnitFieldSpec
            {
                Unit = " LUFS",
                Minimum = ExportAudioSettings.MinTarget,
                Maximum = ExportAudioSettings.MaxTarget,
                Step = 0.1,
                Decimals = 1,
                UnitsPerPixel = 0.1,
                Default = -14,
            },
            Value = -14,
        };
        AutomationProperties.SetName(customTarget, "Custom loudness target");
        var limiter = new CheckBox { Content = "Limit to −1 dBTP", IsChecked = true };
        AutomationProperties.SetName(limiter, "Limit to −1 dBTP");
        ToolTipService.SetToolTip(limiter, "Hold the encoded audio at or below −1 dBTP.");
        ToolTipService.SetToolTip(customTarget, "Integrated loudness for the whole export, in LUFS.");
        var audioPanel = new StackPanel { Spacing = AppTheme.Spacing.Md };
        audioPanel.Children.Add(Row("Codec", audioCodec));
        var bitrateRow = Row("Bitrate", audioBitrate);
        audioPanel.Children.Add(bitrateRow);
        audioPanel.Children.Add(Row("Sample rate", audioRate));
        audioPanel.Children.Add(Row("Channels", audioChannels));
        audioPanel.Children.Add(Row("Loudness", target));
        var targetRow = Row("Target", customTarget);
        targetRow.Visibility = Visibility.Collapsed;
        audioPanel.Children.Add(targetRow);
        audioPanel.Children.Add(Row("True peak", limiter));
        target.SelectionChanged += (_, _) => targetRow.Visibility = target.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        var audioSection = new Expander
        {
            Header = "Audio settings",
            Content = audioPanel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(audioSection, "Audio settings");
        ToolTipService.SetToolTip(audioSection, "Choose the audio format, loudness target and true-peak limit.");
        ExportAudioSettings ReadAudio()
        {
            if (target.SelectedIndex == 4) customTarget.CommitPendingEdit();
            return new ExportAudioSettings
            {
                Codec = audioCodec.SelectedIndex == 1 ? "pcm_s24le" : "aac",
                BitrateKbps = bitrates[audioBitrate.SelectedIndex],
                SampleRate = audioRate.SelectedIndex == 0 ? 48000 : 44100,
                Channels = audioChannels.SelectedIndex == 0 ? 2 : 1,
                Limiter = limiter.IsChecked == true,
                TargetLufs = target.SelectedIndex switch { 1 => -14, 2 => -16, 3 => -23, 4 => customTarget.Value, _ => null },
            };
        }
        void SetAudio(ExportAudioSettings settings)
        {
            audioCodec.SelectedIndex = settings.Codec == "pcm_s24le" ? 1 : 0;
            audioChannels.SelectedIndex = settings.Channels == 1 ? 1 : 0;
            audioBitrate.SelectedIndex = Math.Clamp(Array.IndexOf(bitrates, settings.BitrateKbps), 0,
                settings.Channels == 1 ? bitrates.Length - 2 : bitrates.Length - 1);
            audioRate.SelectedIndex = settings.SampleRate == 48000 ? 0 : 1;
            limiter.IsChecked = settings.Limiter;
            target.SelectedIndex = settings.TargetLufs switch { null => 0, -14 => 1, -16 => 2, -23 => 3, _ => 4 };
            customTarget.Value = settings.TargetLufs ?? -14;
        }

        ExportJob? retryJob = null;
        var retrySummary = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = AppTheme.Text.SecondaryBrush,
            FontSize = AppTheme.FontSize.SmMd, Visibility = Visibility.Collapsed,
        };
        body.Children.Add(retrySummary);
        body.Children.Add(audioSection);
        string VideoExtension() => audioCodec.SelectedIndex == 1 || codecBox.SelectedIndex is 2 or 3 ? ".mov" : ".mp4";
        audioCodec.SelectionChanged += (_, _) =>
        {
            bitrateRow.Visibility = audioCodec.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (retryJob is null && formatBox.SelectedIndex == 0)
                fileNameBox.Text = Path.ChangeExtension(fileNameBox.Text, VideoExtension());
        };
        var destination = new StackPanel { Spacing = AppTheme.Spacing.Md, Margin = AppTheme.Padding.TopSmMd };
        destination.Children.Add(new TextBlock { Text = "Destination", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        destination.Children.Add(Row("File", fileNameBox));
        destination.Children.Add(Row("Folder", folderBox));
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindowHandle());
                var picked = await picker.PickSingleFolderAsync();
                if (picked is not null) folderBox.Text = picked.Path;
            }
            catch (Exception ex) { validation.Message = ex.Message; validation.IsOpen = true; }
        };
        destination.Children.Add(browse);
        body.Children.Add(destination);
        body.Children.Add(validation);
        var queueHeading = new TextBlock
        {
            Text = "Export queue",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = AppTheme.Padding.TopSmMd,
        };
        var queueList = new ExportQueueView();
        var queueScroller = new ScrollViewer { Content = queueList, MaxHeight = AppTheme.ComponentSize.ExportQueueMaxHeight };
        var queuePanel = new StackPanel { Spacing = AppTheme.Spacing.Md };
        queuePanel.Children.Add(queueHeading);
        queuePanel.Children.Add(queueScroller);
        body.Children.Add(queuePanel);
        var hasRecovery = false;
        void RefreshQueueText()
        {
            var jobs = ToolExecutor.ExportQueue.Jobs;
            queueList.Refresh(jobs, timeline.Id);
            hasRecovery = jobs.Any(j => j.Recovery is not null);
            queueScroller.MaxHeight = hasRecovery
                ? AppTheme.ComponentSize.DialogMinContentHeight : AppTheme.ComponentSize.ExportQueueMaxHeight;
            if (hasRecovery == (body.Children.IndexOf(queuePanel) == 0)) return;
            body.Children.Remove(queuePanel);
            if (hasRecovery) body.Children.Insert(0, queuePanel);
            else body.Children.Add(queuePanel);
        }
        RefreshQueueText();

        ExportResolution ResolutionAt(int index) => index switch
        {
            1 => ExportResolution.R720p,
            2 => ExportResolution.R1080p,
            3 => ExportResolution.R1440p,
            4 => ExportResolution.R4k,
            _ => ExportResolution.MatchTimeline,
        };
        void SyncSummaryText()
        {
            if (formatBox.SelectedIndex == 1)
            {
                summaryText.Text = $"{timeline.Name} · Frame {stillFrame} ({stillFrameTc}) · {timeline.Width} × {timeline.Height}";
            }
            else if (formatBox.SelectedIndex == 0 && hasMarkedRange && rangeBox.SelectedIndex == 1)
            {
                var inTc = TimelineGeometry.FormatTimecodeFull(markedRange.StartFrame, timeline.Fps, timeline.UsesDropFrame);
                var outTc = TimelineGeometry.FormatTimecodeFull(markedRange.EndFrame, timeline.Fps, timeline.UsesDropFrame);
                var spanTc = TimelineGeometry.FormatTimecodeFull(markedRange.FrameCount, timeline.Fps, timeline.UsesDropFrame);
                summaryText.Text = $"{timeline.Name} · In to Out ({inTc} – {outTc}, {spanTc}) · {timeline.Width} × {timeline.Height} · {timeline.Rate.Label} fps";
            }
            else
            {
                summaryText.Text = $"{timeline.Name} · {fullDurationTc} · {timeline.Width} × {timeline.Height} · {timeline.Rate.Label} fps";
            }
        }
        void SyncCustomSizeUi()
        {
            var custom = formatBox.SelectedIndex == 0 && resBox.SelectedIndex == 5;
            var vis = custom ? Visibility.Visible : Visibility.Collapsed;
            customWidthRow.Visibility = customHeightRow.Visibility = upscaleRow.Visibility = vis;
        }
        void SyncStillCustomSizeUi()
        {
            var custom = formatBox.SelectedIndex == 1 && stillSizeBox.SelectedIndex == 2;
            var vis = custom ? Visibility.Visible : Visibility.Collapsed;
            stillCustomWidthRow.Visibility = stillCustomHeightRow.Visibility = vis;
        }
        void SyncCustomFpsUi()
        {
            var custom = formatBox.SelectedIndex == 0 && fpsBox.SelectedIndex == customFpsIndex;
            customFpsRow.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        }
        void SyncQualityUi()
        {
            var video = formatBox.SelectedIndex == 0;
            var isProRes = codecBox.SelectedIndex == 2;
            qualityRow.Visibility = video && !isProRes ? Visibility.Visible : Visibility.Collapsed;
            proresProfileRow.Visibility = video && isProRes ? Visibility.Visible : Visibility.Collapsed;
            advancedSection.Visibility = video && !isProRes ? Visibility.Visible : Visibility.Collapsed;

            var overrideBitrate = useTargetBitrateBox.IsChecked == true;
            qualityBox.IsEnabled = !overrideBitrate;
            qualityRow.Opacity = overrideBitrate ? AppTheme.Opacity.Strong : AppTheme.Opacity.Opaque;
            targetBitrateField.IsEnabled = overrideBitrate;
            targetBitrateRow.Opacity = overrideBitrate ? AppTheme.Opacity.Opaque : AppTheme.Opacity.Strong;
        }
        void SyncFileNameForMode()
        {
            var nextMode = formatBox.SelectedIndex;
            if (nextMode == activeFileNameMode) return;
            if (activeFileNameMode == 0) videoFileName = fileNameBox.Text;
            else if (activeFileNameMode == 1) stillFileName = fileNameBox.Text;
            if (nextMode == 0)
                fileNameBox.Text = Path.ChangeExtension(videoFileName, VideoExtension());
            else if (nextMode == 1)
                fileNameBox.Text = StillFrameExport.EnsureExtension(stillFileName, CurrentStillFormat());
            activeFileNameMode = nextMode;
        }
        void SyncFormatUi()
        {
            SyncFileNameForMode();
            var isVideo = formatBox.SelectedIndex == 0;
            var isStill = formatBox.SelectedIndex == 1;
            var videoVis = isVideo ? Visibility.Visible : Visibility.Collapsed;
            var stillVis = isStill ? Visibility.Visible : Visibility.Collapsed;

            rangeRow.Visibility = codecRow.Visibility = resolutionRow.Visibility = fpsRow.Visibility = hardwareRow.Visibility = audioSection.Visibility = videoVis;
            stillFrameRow.Visibility = stillFormatRow.Visibility = stillSizeRow.Visibility = stillVis;
            destination.Visibility = (isVideo || isStill) ? Visibility.Visible : Visibility.Collapsed;
            queuePanel.Visibility = isStill ? Visibility.Collapsed : Visibility.Visible;

            if (!isVideo)
                qualityRow.Visibility = proresProfileRow.Visibility = advancedSection.Visibility = customWidthRow.Visibility = customHeightRow.Visibility = upscaleRow.Visibility = customFpsRow.Visibility = Visibility.Collapsed;
            else
            {
                SyncQualityUi();
                SyncCustomSizeUi();
                SyncCustomFpsUi();
            }

            SyncStillCustomSizeUi();
            SyncSummaryText();
        }
        formatBox.SelectionChanged += (_, _) => SyncFormatUi();
        rangeBox.SelectionChanged += (_, _) => SyncSummaryText();
        resBox.SelectionChanged += (_, _) => SyncCustomSizeUi();
        stillSizeBox.SelectionChanged += (_, _) => SyncStillCustomSizeUi();
        stillFormatBox.SelectionChanged += (_, _) =>
        {
            if (formatBox.SelectedIndex == 1)
                fileNameBox.Text = StillFrameExport.EnsureExtension(fileNameBox.Text, CurrentStillFormat());
        };
        fpsBox.SelectionChanged += (_, _) => SyncCustomFpsUi();
        useTargetBitrateBox.Checked += (_, _) => SyncQualityUi();
        useTargetBitrateBox.Unchecked += (_, _) => SyncQualityUi();
        codecBox.SelectionChanged += (_, _) =>
        {
            SyncQualityUi();
            if (formatBox.SelectedIndex == 0)
                fileNameBox.Text = Path.ChangeExtension(fileNameBox.Text, VideoExtension());
        };
        SyncFormatUi();

        var cta = initialStillFrame ? "Export Frame" : ToolExecutor.ExportQueue.HasActivity ? "Add to Queue" : "Export";
        // The cancel button names its scope ("Cancel export" / "Cancel all N exports") and
        // is disabled when nothing is pending. It used to read "Cancel active" on an empty queue and
        // cancel every Waiting job while promising the active one.
        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = initialStillFrame ? "Export Frame" : "Export";
        var viewer = new ScrollViewer
        {
            Content = body,
            MaxHeight = Math.Max(AppTheme.ComponentSize.DialogMinContentHeight, xamlRoot.Size.Height - AppTheme.ComponentSize.DialogVerticalInset),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        dialog.Content = viewer;
        string? outputPath = null;
        ExportDialogResult? recoveryAction = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (retryJob is not null)
            {
                try
                {
                    if (ExportQueueView.RetryUnavailable(retryJob, timeline.Id) is { } reason)
                        throw new InvalidOperationException(reason);
                    var audio = ReadAudio();
                    audio.Validate(retryJob.OutputPath);
                    recoveryAction = new ExportDialogResult(ExportDialogAction.RetryAudio, OutputPath: retryJob.OutputPath,
                        RecoveryId: retryJob.Id, RetrySettings: audio);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    validation.Message = ex.Message;
                    validation.IsOpen = true;
                    validation.StartBringIntoView();
                    args.Cancel = true;
                }
                return;
            }
            if (formatBox.SelectedIndex is not (0 or 1)) return;
            var name = fileNameBox.Text.Trim();
            var directory = folderBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.EndsWith('.') || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            {
                validation.Message = "Enter a valid file name and an existing folder.";
                validation.IsOpen = true;
                args.Cancel = true;
                return;
            }

            if (formatBox.SelectedIndex == 1)
            {
                var stillFmt = CurrentStillFormat();
                outputPath = Path.Combine(directory, StillFrameExport.EnsureExtension(name, stillFmt));
                if (StillFrameExport.ValidateFileDestination(outputPath, openPackagePath) is { } stillDestError)
                {
                    validation.Message = stillDestError;
                    validation.IsOpen = true;
                    args.Cancel = true;
                    return;
                }
                int? reqW = null, reqH = null;
                if (stillSizeBox.SelectedIndex == 1)
                {
                    reqW = StillFrameExport.ThumbnailPresetWidth;
                    reqH = StillFrameExport.ThumbnailPresetHeight;
                }
                else if (stillSizeBox.SelectedIndex == 2)
                {
                    stillCustomWidthField.CommitPendingEdit();
                    stillCustomHeightField.CommitPendingEdit();
                    reqW = (int)Math.Round(stillCustomWidthField.Value);
                    reqH = (int)Math.Round(stillCustomHeightField.Value);
                }
                if (!StillFrameExport.TryResolveSize(timeline, reqW, reqH, out var _, out var stillSizeError))
                {
                    validation.Message = stillSizeError ?? "Enter a valid still frame size.";
                    validation.IsOpen = true;
                    args.Cancel = true;
                    return;
                }
                if (ToolExecutor.ExportQueue.IsDestinationReserved(outputPath))
                {
                    validation.Message = "An export to that file is already queued. Choose another file name.";
                    validation.IsOpen = true;
                    args.Cancel = true;
                }
                return;
            }

            outputPath = Path.Combine(directory, Path.ChangeExtension(name, VideoExtension()));
            if (StillFrameExport.ValidateFileDestination(outputPath, openPackagePath) is { } videoDestError)
            {
                validation.Message = videoDestError;
                validation.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (resBox.SelectedIndex == 5)
            {
                var customW = (int)Math.Round(customWidthField.Value);
                var customH = (int)Math.Round(customHeightField.Value);
                if (!ExportOutputSize.TryValidateCustom(
                        customW, customH, timeline.Width, timeline.Height,
                        allowUpscaleBox.IsChecked == true, requireEven: true, out var sizeError))
                {
                    validation.Message = sizeError ?? "Enter a valid custom size.";
                    validation.IsOpen = true;
                    args.Cancel = true;
                    return;
                }
            }
            else if (resBox.SelectedIndex is >= 1 and <= 4
                && !ExportOutputSize.TryResolve(
                    timeline.Width, timeline.Height,
                    new ExportPreset("Export", resolution: ResolutionAt(resBox.SelectedIndex)),
                    out var namedWidth, out var namedHeight, out var namedError))
            {
                validation.Message = namedError ?? $"{namedWidth}×{namedHeight} is not available for this timeline.";
                validation.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (fpsBox.SelectedIndex == customFpsIndex)
            {
                var customFps = Math.Round(customFpsField.Value);
                if (!ExportFrameRate.TryValidate(customFps, out var fpsError))
                {
                    validation.Message = fpsError ?? "Enter a valid frame rate.";
                    validation.IsOpen = true;
                    args.Cancel = true;
                    return;
                }
            }
            if (codecBox.SelectedIndex != 2 && useTargetBitrateBox.IsChecked == true)
            {
                var targetMbps = targetBitrateField.Value;
                if (!double.IsFinite(targetMbps) || targetMbps < ExportPreset.MinBitrateMbps || targetMbps > ExportPreset.MaxBitrateMbps)
                {
                    validation.Message = $"Target bitrate must be between {ExportPreset.MinBitrateMbps:0.#} and {ExportPreset.MaxBitrateMbps:0.#} Mbps.";
                    validation.IsOpen = true;
                    args.Cancel = true;
                    return;
                }
            }
            if (ToolExecutor.ExportQueue.IsDestinationReserved(outputPath))
            {
                validation.Message = "An export to that file is already queued. Choose another file name.";
                validation.IsOpen = true;
                args.Cancel = true;
            }
        };
        dialog.PrimaryButtonText = cta;
        dialog.CloseButtonText = "Close";
        void RefreshCancelButton()
        {
            var freshVideo = hasRecovery && retryJob is null && formatBox.SelectedIndex == 0;
            dialog.DefaultButton = freshVideo ? ContentDialogButton.None : ContentDialogButton.Primary;
            if (retryJob is not null)
            {
                dialog.Title = "Retry audio";
                dialog.PrimaryButtonText = "Retry audio";
                dialog.IsPrimaryButtonEnabled = true;
                dialog.SecondaryButtonText = "Back";
                dialog.IsSecondaryButtonEnabled = true;
                return;
            }
            var pending = ToolExecutor.ExportQueue.Jobs.Count(j => j.State.IsPending());
            if (formatBox.SelectedIndex == 1)
            {
                dialog.Title = "Export Frame";
                dialog.PrimaryButtonText = "Export Frame";
                dialog.IsPrimaryButtonEnabled = timeline.Width > 0 && timeline.Height > 0;
            }
            else
            {
                dialog.Title = "Export";
                dialog.PrimaryButtonText = freshVideo ? "New video export" : pending > 0 ? "Add to queue"
                    : ToolExecutor.ExportQueue.Jobs.Count > 0 ? "Export again" : "Export";
                dialog.IsPrimaryButtonEnabled = formatBox.SelectedIndex != 0 || timeline.TotalFrames > 0;
            }
            dialog.SecondaryButtonText = ExportQueueChrome.CancelButtonLabel(pending);
            dialog.IsSecondaryButtonEnabled = ExportQueueChrome.CanCancel(pending);
        }
        // Keep the draft export intact while editing a failed job. In retry mode the
        // output path and picture are fixed, and no video preferences are written.
        (ExportAudioSettings Audio, int Target, double Custom, bool Expanded) draft = (new ExportAudioSettings(), 0, -14, false);
        queueList.RetryAudio += job =>
        {
            if (job.Recovery is not { } saved || ExportQueueView.RetryUnavailable(job, timeline.Id) is not null)
            {
                RefreshQueueText();
                return;
            }
            draft = (ReadAudio(), target.SelectedIndex, customTarget.Value, audioSection.IsExpanded);
            retryJob = job;
            SetAudio(saved.Audio);
            retrySummary.Text = $"Reuse the saved video for {saved.TimelineName}. Only audio will be processed.\n{job.OutputPath}";
            retrySummary.Visibility = Visibility.Visible;
            validation.IsOpen = false;
            panel.Visibility = destination.Visibility = queuePanel.Visibility = Visibility.Collapsed;
            audioSection.Visibility = Visibility.Visible;
            audioSection.IsExpanded = true;
            RefreshCancelButton();
            viewer.ChangeView(null, 0, null, true);
            audioCodec.Focus(FocusState.Programmatic);
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (retryJob is null) return;
            args.Cancel = true;
            SetAudio(draft.Audio);
            target.SelectedIndex = draft.Target;
            customTarget.Value = draft.Custom;
            audioSection.IsExpanded = draft.Expanded;
            var previousId = retryJob.Id;
            retryJob = null;
            retrySummary.Visibility = Visibility.Collapsed;
            validation.IsOpen = false;
            panel.Visibility = Visibility.Visible;
            SyncFormatUi();
            RefreshCancelButton();
            viewer.ChangeView(null, 0, null, true);
            if (!queueList.FocusRetry(previousId)) formatBox.Focus(FocusState.Programmatic);
        };
        queueList.DiscardRecovery += job =>
        {
            if (job.State.IsPending() || job.Recovery is null) return;
            recoveryAction = new ExportDialogResult(ExportDialogAction.DiscardRecovery, OutputPath: job.OutputPath, RecoveryId: job.Id);
            dialog.Hide();
        };
        RefreshCancelButton();
        formatBox.SelectionChanged += (_, _) => RefreshCancelButton();
        void OnQueueJobChanged(ExportJob _) => dispatcherQueue.TryEnqueue(() =>
        {
            RefreshQueueText();
            RefreshCancelButton();
        });
        ToolExecutor.ExportQueue.JobChanged += OnQueueJobChanged;

        try
        {
            var result = await dialog.ShowAsync();
            if (recoveryAction is not null) return recoveryAction;
            if (result == ContentDialogResult.Secondary)
                return new ExportDialogResult(ExportDialogAction.CancelPendingJobs);
            if (result != ContentDialogResult.Primary)
                return new ExportDialogResult(ExportDialogAction.Dismissed);

            if (formatBox.SelectedIndex == 1)
            {
                int? stillW = null, stillH = null;
                if (stillSizeBox.SelectedIndex == 1)
                {
                    stillW = StillFrameExport.ThumbnailPresetWidth;
                    stillH = StillFrameExport.ThumbnailPresetHeight;
                }
                else if (stillSizeBox.SelectedIndex == 2)
                {
                    stillW = (int)Math.Round(stillCustomWidthField.Value);
                    stillH = (int)Math.Round(stillCustomHeightField.Value);
                }
                return new ExportDialogResult(
                    ExportDialogAction.ExportStillFrame,
                    OutputPath: outputPath,
                    StillFormat: CurrentStillFormat(),
                    StillFrame: stillFrame,
                    StillWidth: stillW,
                    StillHeight: stillH);
            }
            if (formatBox.SelectedIndex == 2)
                return new ExportDialogResult(ExportDialogAction.ExportFcpXml);
            if (formatBox.SelectedIndex == 3)
                return new ExportDialogResult(ExportDialogAction.ExportXmeml);
            if (formatBox.SelectedIndex == 4)
                return new ExportDialogResult(ExportDialogAction.ExportTemnoPackage);

            var preferHardware = hardwareBox.IsChecked == true;
            if (preferHardware != prefs.Export.PreferHardwareEncode)
            {
                prefs.Export.PreferHardwareEncode = preferHardware;
                UserPreferences.Save(prefs);
            }

            var codec = codecBox.SelectedIndex switch
            {
                1 => VideoCodec.H265,
                2 => VideoCodec.ProRes,
                3 => VideoCodec.HevcHdr,
                _ => VideoCodec.H264,
            };
            var resolution = ResolutionAt(resBox.SelectedIndex);
            var quality = qualityBox.SelectedIndex switch
            {
                1 => ExportQuality.High,
                2 => ExportQuality.Maximum,
                _ => ExportQuality.Standard,
            };
            var proresProfile = proresProfileBox.SelectedIndex switch
            {
                0 => ProResProfile.Proxy,
                1 => ProResProfile.Lt,
                2 => ProResProfile.Standard,
                4 => ProResProfile.Profile4444,
                _ => ProResProfile.Hq,
            };
            double? targetBitrateMbps = codec != VideoCodec.ProRes && useTargetBitrateBox.IsChecked == true
                ? Math.Round(targetBitrateField.Value, 2)
                : null;
            var preset = new ExportPreset("Export", codec, resolution, bitrateMbps: targetBitrateMbps,
                quality: quality, proresProfile: proresProfile)
            {
                Audio = ReadAudio(),
            };
            if (resBox.SelectedIndex == 5)
            {
                preset.CustomWidth = (int)Math.Round(customWidthField.Value);
                preset.CustomHeight = (int)Math.Round(customHeightField.Value);
            }
            if (fpsBox.SelectedIndex >= 1 && fpsBox.SelectedIndex <= ExportFrameRate.Presets.Count)
                preset.CustomFps = ExportFrameRate.Presets[fpsBox.SelectedIndex - 1].Fps;
            else if (fpsBox.SelectedIndex == customFpsIndex)
                preset.CustomFps = Math.Round(customFpsField.Value);

            ExportRange? selectedRange = hasMarkedRange && rangeBox.SelectedIndex == 1 ? markedRange : null;
            return new ExportDialogResult(ExportDialogAction.ExportVideo, preset, outputPath, preferHardware, selectedRange);
        }
        finally
        {
            ToolExecutor.ExportQueue.JobChanged -= OnQueueJobChanged;
        }
    }

    private static nint MainWindowHandle()
        => WinRT.Interop.WindowNative.GetWindowHandle(
            App.MainAppWindow ?? throw new InvalidOperationException("No main window is available."));
}
