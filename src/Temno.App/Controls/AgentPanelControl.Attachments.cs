using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Controls.Shared;
using Temno.App.Theme;
using Temno.Core.Agent;
using Temno.Core.Ui;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace Temno.App.Controls;

/// <summary>
/// Reference images the user attaches to a chat message: paste (Ctrl+V), drop on the chat or the composer, or the
/// image button. Each is decoded, fitted to <see cref="ChatImageLimits"/> (long edge 1,568 px, 1.2 MP) and re-encoded as
/// PNG when that fits the size cap, else JPEG, so every attachment is one the hosted service and Claude accept as is.
/// </summary>
public sealed partial class AgentPanelControl
{
    private readonly List<AgentImageAttachment> _attachments = [];
    private readonly List<LargeDraftPolicy.PastedTextDraft> _textAttachments = [];
    private bool _promotingLargeDraft;
    // Images still being decoded: they count toward the limit, and a send waits for them.
    private int _pendingIntakes;
    private const double AttachmentChipSize = 56;
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic"];

    /// <summary>Takes the composer's images for a send, leaving the strip empty.</summary>
    private List<AgentImageAttachment> TakeAttachments()
    {
        var taken = _attachments.ToList();
        _attachments.Clear();
        RenderAttachments();
        return taken;
    }

    /// <summary>Takes the composer's long-paste text chips for a send.</summary>
    private List<LargeDraftPolicy.PastedTextDraft> TakeTextAttachments()
    {
        var taken = _textAttachments.ToList();
        _textAttachments.Clear();
        RenderAttachments();
        return taken;
    }

    /// <summary>Puts images back ahead of any added since, up to the limit.</summary>
    private void RestoreAttachments(IReadOnlyList<AgentImageAttachment>? images)
    {
        if (images is not { Count: > 0 }) return;
        var merged = images.Concat(_attachments.Where(a => !images.Contains(a))).Take(ChatImageLimits.MaxPerMessage).ToList();
        _attachments.Clear();
        _attachments.AddRange(merged);
        RenderAttachments();
    }

    /// <summary>Puts long-paste text chips back ahead of any added since.</summary>
    private void RestoreTextAttachments(IReadOnlyList<LargeDraftPolicy.PastedTextDraft>? drafts)
    {
        if (drafts is not { Count: > 0 }) return;
        var merged = drafts.Concat(_textAttachments.Where(existing => !drafts.Any(d => d.Id == existing.Id))).ToList();
        _textAttachments.Clear();
        _textAttachments.AddRange(merged);
        RenderAttachments();
    }

    private void AttachLargeTextDraft(string text)
    {
        var draft = LargeDraftPolicy.CreateAttachment(text);
        if (_textAttachments.Any(existing => string.Equals(existing.Text, draft.Text, StringComparison.Ordinal)))
            return;
        _textAttachments.Add(draft);
        ChatErrorBar.IsOpen = false;
        RenderAttachments();
    }

    private void PromoteLargeInlineDraftIfNeeded()
    {
        if (_promotingLargeDraft || !_chatTab)
            return;
        var current = InputBox.Text ?? "";
        if (!LargeDraftPolicy.ShouldAttachAsChip(current))
            return;
        _promotingLargeDraft = true;
        try
        {
            InputBox.Text = "";
            AttachLargeTextDraft(current);
        }
        finally
        {
            _promotingLargeDraft = false;
        }
    }

    private void RenderAttachments()
    {
        AttachmentStrip.Children.Clear();
        for (var i = 0; i < _textAttachments.Count; i++)
            AttachmentStrip.Children.Add(TextAttachmentChip(_textAttachments[i], i + 1));
        for (var i = 0; i < _attachments.Count; i++)
            AttachmentStrip.Children.Add(AttachmentChip(_attachments[i], i + 1));
        var showStrip = _chatTab && _chat.IsConfigured && (_attachments.Count > 0 || _textAttachments.Count > 0);
        AttachmentStripScroll.Visibility = showStrip ? Visibility.Visible : Visibility.Collapsed;
        AttachmentStrip.Visibility = showStrip ? Visibility.Visible : Visibility.Collapsed;
        AttachButton.Visibility = _chatTab ? Visibility.Visible : Visibility.Collapsed;
        SetActionEnabled(AttachButton, _chatTab && !Busy && _chat.IsConfigured && _attachments.Count + _pendingIntakes < ChatImageLimits.MaxPerMessage);
        UpdateHostedEstimate();
    }

    private FrameworkElement TextAttachmentChip(LargeDraftPolicy.PastedTextDraft draft, int number)
    {
        var summary = LargeDraftPolicy.FormatSizeSummary(draft.Utf8ByteCount, draft.LineCount);
        var title = _textAttachments.Count > 1 ? $"Pasted text {number}" : "Pasted text";
        var remove = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            Padding = AppTheme.Padding.Xxs,
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = AppTheme.CornerRadius.Capsule,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FluentIcon
            {
                Icon = Icons.Dismiss,
                Width = AppTheme.IconSize.Xs,
                Height = AppTheme.IconSize.Xs,
                Fill = AppTheme.Text.SecondaryBrush,
            },
        };
        AutomationProperties.SetAutomationId(remove, number == 1 ? "AgentPastedTextChipRemove" : $"AgentPastedTextChipRemove{number}");
        AutomationProperties.SetName(remove, $"Remove {title} ({summary})");
        ToolTipService.SetToolTip(remove, "Remove pasted text");
        remove.Click += (_, _) =>
        {
            _textAttachments.Remove(draft);
            RenderAttachments();
            InputBox.Focus(FocusState.Programmatic);
        };

        var labels = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = AppTheme.Spacing.None,
            Children =
            {
                new TextBlock
                {
                    Text = title,
                    FontSize = AppTheme.FontSize.Sm,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = AppTheme.Text.PrimaryBrush,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                new TextBlock
                {
                    Text = summary,
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Text.TertiaryBrush,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = AppTheme.Spacing.Sm,
            Children =
            {
                new FluentIcon
                {
                    Icon = Icons.DocumentText,
                    Width = AppTheme.IconSize.Xs,
                    Height = AppTheme.IconSize.Xs,
                    Fill = AppTheme.Accent.ReadableBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                labels,
                remove,
            },
        };

        var chip = new Border
        {
            VerticalAlignment = VerticalAlignment.Center,
            Padding = AppTheme.Padding.SmMdXs,
            CornerRadius = AppTheme.CornerRadius.Sm,
            BorderBrush = AppTheme.Border.PrimaryBrush,
            BorderThickness = new Thickness(1),
            Background = AppTheme.Background.RaisedBrush,
            Child = row,
        };
        AutomationProperties.SetAutomationId(chip, number == 1 ? "AgentPastedTextChip" : $"AgentPastedTextChip{number}");
        AutomationProperties.SetName(chip, $"{title}, {summary}");
        var preview = draft.Text.Length > 120 ? draft.Text[..120] + "…" : draft.Text;
        ToolTipService.SetToolTip(chip, $"{title} ({summary}) — sent verbatim\n{preview}");
        return chip;
    }

    private FrameworkElement AttachmentChip(AgentImageAttachment image, int number)
    {
        var name = string.IsNullOrWhiteSpace(image.Name) ? $"Image {number}" : image.Name;
        var thumb = new Image { Stretch = Stretch.UniformToFill, Width = AttachmentChipSize, Height = AttachmentChipSize };
        AutomationProperties.SetName(thumb, $"{name}, {image.Width} by {image.Height}");
        _ = LoadThumbnailAsync(thumb, image.Base64, (int)AttachmentChipSize);
        var remove = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = AppTheme.Padding.Xxs,
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = AppTheme.CornerRadius.Capsule,
            Background = AppTheme.Background.OverlayScrimBrush,
            BorderThickness = new Thickness(0),
            Content = new FluentIcon { Icon = Icons.Dismiss, Width = AppTheme.IconSize.Xs, Height = AppTheme.IconSize.Xs, Fill = AppTheme.Text.PrimaryBrush },
        };
        AutomationProperties.SetName(remove, $"Remove {name}");
        ToolTipService.SetToolTip(remove, "Remove this image");
        remove.Click += (_, _) =>
        {
            _attachments.Remove(image);
            RenderAttachments();
            InputBox.Focus(FocusState.Programmatic);
        };
        var chip = new Grid
        {
            Width = AttachmentChipSize,
            Height = AttachmentChipSize,
            Children =
            {
                new Border
                {
                    CornerRadius = AppTheme.CornerRadius.Sm,
                    BorderBrush = AppTheme.Border.PrimaryBrush,
                    BorderThickness = new Thickness(1),
                    Background = AppTheme.Background.RaisedBrush,
                    Child = thumb,
                },
                remove,
            },
        };
        ToolTipService.SetToolTip(chip, $"{name} · {image.Width}×{image.Height}");
        return chip;
    }

    private static async Task LoadThumbnailAsync(Image target, string base64, int decodeWidth)
    {
        try
        {
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = decodeWidth };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(Convert.FromBase64String(base64).AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            target.Source = bitmap;
        }
        catch (Exception ex) when (ex is FormatException or COMException or ArgumentException) { }
    }

    // Every intake runs here: the shell, the clipboard and the files are outside Temno, and anything they throw (a deleted
    // or online-only file, a clipboard another process holds, a delayed render that fails) must not reach the async void
    // handler, where it would end the app.
    private async Task IntakeAsync(Func<Task> intake)
    {
        try { await intake(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowAttachmentError("That image could not be read, so it was not attached.");
        }
    }

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAttach()) return;
        await IntakeAsync(async () =>
        {
            var picker = new FileOpenPicker { ViewMode = PickerViewMode.Thumbnail, SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var extension in ImageExtensions) picker.FileTypeFilter.Add(extension);
            if (App.MainAppWindow is { } window)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var files = await picker.PickMultipleFilesAsync();
            if (files is { Count: > 0 }) await AddFilesAsync(files);
        });
    }

    // A pasted bitmap (a screenshot, a copied image) or copied image files become image attachments.
    // Very long text pastes become a pasted-text attachment chip so WinUI's TextBox never hits its
    // wrapped-line paint limit while the full payload still sends verbatim.
    private async void InputBox_Paste(object sender, TextControlPasteEventArgs e)
    {
        if (!_chatTab) return;
        DataPackageView content;
        bool hasBitmap, hasFiles, hasText;
        try
        {
            content = Clipboard.GetContent();
            hasFiles = content.Contains(StandardDataFormats.StorageItems);
            hasText = content.Contains(StandardDataFormats.Text);
            hasBitmap = content.Contains(StandardDataFormats.Bitmap) && !hasText;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            return;   // the clipboard is busy or unreadable: let the text box paste what it can
        }
        if (hasBitmap || hasFiles)
        {
            e.Handled = true;
            await IntakeAsync(() => AddFromDataAsync(content, hasBitmap, hasFiles));
            return;
        }
        if (!hasText) return;
        // Handle synchronously so a 700 KB paste never enters InputBox before the async read finishes.
        e.Handled = true;
        await PasteTextFromClipboardAsync(content);
    }

    private async Task PasteTextFromClipboardAsync(DataPackageView content)
    {
        string pasted;
        try
        {
            pasted = await content.GetTextAsync();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            return;
        }
        if (string.IsNullOrEmpty(pasted) || !_chatTab || !InputBox.IsEnabled)
            return;
        if (LargeDraftPolicy.ShouldAttachAsChip(pasted))
        {
            AttachLargeTextDraft(pasted);
            InputBox.Focus(FocusState.Programmatic);
            return;
        }
        var current = InputBox.Text ?? "";
        var start = Math.Clamp(InputBox.SelectionStart, 0, current.Length);
        var normalized = pasted.Replace("\r\n", "\r").Replace('\n', '\r');
        InputBox.SelectedText = normalized;
        InputBox.SelectionStart = start + normalized.Length;
        InputBox.SelectionLength = 0;
    }

    // Both handlers are added on PanelRoot with handledEventsToo (the constructor), so the message box and the
    // pickers, which handle a drag themselves, cannot turn the cursor to blocked over part of the panel. A drag the message
    // box has already taken as text (a dragged link or selection) stays its own: it inserts the text, nothing attaches.
    private bool TakesDrop(DragEventArgs e)
    {
        if (!_chatTab || Busy || !_chat.IsConfigured) return false;
        if (e.Handled && e.DataView.Contains(StandardDataFormats.Text)) return false;
        return e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Bitmap);
    }

    private void Panel_DragOver(object sender, DragEventArgs e)
    {
        if (!TakesDrop(e)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Attach to your message";
        e.DragUIOverride.IsGlyphVisible = true;
        e.Handled = true;
    }

    private async void Panel_Drop(object sender, DragEventArgs e)
    {
        if (!TakesDrop(e)) return;
        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            await IntakeAsync(() => AddFromDataAsync(e.DataView, e.DataView.Contains(StandardDataFormats.Bitmap), e.DataView.Contains(StandardDataFormats.StorageItems)));
        }
        finally { deferral.Complete(); }
    }

    private bool CanAttach()
    {
        if (!_chatTab || Busy || !_chat.IsConfigured) return false;
        if (_attachments.Count + _pendingIntakes >= ChatImageLimits.MaxPerMessage)
        {
            ShowAttachmentError($"A message can carry up to {ChatImageLimits.MaxPerMessage} images. Remove one to add another.");
            return false;
        }
        return true;
    }

    private async Task AddFromDataAsync(DataPackageView data, bool hasBitmap, bool hasFiles)
    {
        if (!CanAttach()) return;
        if (hasFiles)
        {
            var items = await data.GetStorageItemsAsync();
            var files = items.OfType<StorageFile>().ToList();
            if (files.Count > 0)
            {
                await AddFilesAsync(files);
                return;
            }
        }
        if (hasBitmap)
        {
            var reference = await data.GetBitmapAsync();
            using var stream = await reference.OpenReadAsync();
            await AddAsync(stream, "Pasted image");
        }
    }

    private async Task AddFilesAsync(IReadOnlyList<StorageFile> files)
    {
        var skipped = 0;
        foreach (var file in files)
        {
            if (_attachments.Count + _pendingIntakes >= ChatImageLimits.MaxPerMessage)
            {
                ShowAttachmentError($"Only the first {ChatImageLimits.MaxPerMessage} images were attached; a message can carry {ChatImageLimits.MaxPerMessage}.");
                break;
            }
            if (!ImageExtensions.Contains(file.FileType.ToLowerInvariant()))
            {
                skipped++;
                continue;
            }
            using var stream = await file.OpenReadAsync();
            await AddAsync(stream, file.Name);
        }
        if (skipped > 0)
            ShowAttachmentError(skipped == 1 ? "That file is not an image, so it was not attached." : $"{skipped} files are not images, so they were not attached.");
    }

    private async Task AddAsync(IRandomAccessStream stream, string name)
    {
        // The slot is held while the image decodes, so overlapping pastes, drops and picks never pass four between them.
        if (_attachments.Count + _pendingIntakes >= ChatImageLimits.MaxPerMessage) return;
        _pendingIntakes++;
        AgentImageAttachment? prepared = null;
        try
        {
            prepared = await PrepareAsync(stream, name);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            ShowAttachmentError($"{name} could not be read as an image, so it was not attached.");
        }
        finally
        {
            _pendingIntakes--;
        }
        if (prepared is not null)
        {
            _attachments.Add(prepared);
            ChatErrorBar.IsOpen = false;
        }
        RenderAttachments();
    }

    private void ShowAttachmentError(string text)
    {
        ChatErrorBar.Title = "Image not attached";
        ChatErrorBar.Message = text;
        ChatErrorBar.IsOpen = true;
    }

    /// <summary>
    /// Decodes any image WIC reads, applies its EXIF orientation and sRGB conversion, fits it to the chat limits and
    /// re-encodes it: PNG when that fits the size cap (screenshots, graphics, transparency), else JPEG over white, at falling
    /// quality and then a smaller size until it fits.
    /// </summary>
    internal static async Task<AgentImageAttachment> PrepareAsync(IRandomAccessStream source, string name)
    {
        var decoder = await BitmapDecoder.CreateAsync(source);
        var (width, height) = ChatImageLimits.Fit((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
        var sourcePng = decoder.DecoderInformation?.CodecId == BitmapDecoder.PngDecoderId;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            using var bitmap = await DecodeAsync(decoder, width, height);
            if (sourcePng || attempt == 0)
            {
                var png = await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId, null);
                if (png.Length <= ChatImageLimits.MaxEncodedBytes)
                    return Finish(png, "image/png", name);
            }
            using var flattened = OverWhite(bitmap);
            foreach (var quality in new[] { 0.9, 0.82, 0.72 })
            {
                var jpeg = await EncodeAsync(flattened, BitmapEncoder.JpegEncoderId, quality);
                if (jpeg.Length <= ChatImageLimits.MaxEncodedBytes)
                    return Finish(jpeg, "image/jpeg", name);
            }
            width = Math.Max(1, (int)(width * 0.8));
            height = Math.Max(1, (int)(height * 0.8));
        }
        throw new InvalidDataException("The image could not be made small enough.");
    }

    private static async Task<SoftwareBitmap> DecodeAsync(BitmapDecoder decoder, int width, int height)
    {
        // The transform scales the frame as stored, before the EXIF rotation, so a rotated photo swaps its axes here.
        var rotated = decoder.OrientedPixelWidth != decoder.PixelWidth;
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(rotated ? height : width),
            ScaledHeight = (uint)(rotated ? width : height),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    }

    private static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, Guid encoderId, double? quality)
    {
        using var output = new InMemoryRandomAccessStream();
        BitmapEncoder encoder;
        if (quality is { } q)
        {
            var options = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(q, Windows.Foundation.PropertyType.Single) } };
            encoder = await BitmapEncoder.CreateAsync(encoderId, output, options);
        }
        else
            encoder = await BitmapEncoder.CreateAsync(encoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        var bytes = new byte[output.Size];
        output.Seek(0);
        await output.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    // JPEG has no alpha: composite the premultiplied pixels over white, as a transparent image reads on a page.
    private static SoftwareBitmap OverWhite(SoftwareBitmap bitmap)
    {
        var pixels = new byte[4 * bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var transparent = 255 - pixels[i + 3];
            if (transparent == 0) continue;
            pixels[i] = (byte)Math.Min(255, pixels[i] + transparent);
            pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] + transparent);
            pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] + transparent);
            pixels[i + 3] = 255;
        }
        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, bitmap.PixelWidth, bitmap.PixelHeight,
            BitmapAlphaMode.Premultiplied);
    }

    private static AgentImageAttachment Finish(byte[] bytes, string mediaType, string name)
    {
        var base64 = Convert.ToBase64String(bytes);
        var size = ChatImageLimits.Validate(mediaType, base64)
            ?? throw new InvalidDataException("The encoded image did not pass the chat image check.");
        return new AgentImageAttachment { MediaType = mediaType, Base64 = base64, Width = size.Width, Height = size.Height, Name = name };
    }
}
