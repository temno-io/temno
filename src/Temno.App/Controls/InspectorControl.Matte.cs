using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Controls.Shared;
using Temno.App.Theme;
using Temno.Core.Session;
using Temno.Media.Playback;
using Windows.Graphics.Imaging;

namespace Temno.App.Controls;

public sealed partial class InspectorControl
{
    private sealed record MatteTarget(string Path, string MediaRef, string? ClipId, int Uses);
    private MatteTarget? _matte;
    private readonly SemaphoreSlim _matteDecoder = new(1, 1);
    private bool _previewingMatte;
    public event EventHandler<MattePreview?>? MattePreviewChanged;

    private void EndMattePreview()
    {
        if (!_previewingMatte) return;
        _previewingMatte = false;
        MattePreviewChanged?.Invoke(this, null);
    }

    private void ClearMatte()
    {
        if (_matte is not { } old) return;
        _matte = null;
        EndMattePreview();
        var host = old.ClipId is null ? MediaMatteRows : ClipMatteRows;
        host.Visibility = Visibility.Collapsed;
        host.Children.Clear();
    }

    private static async Task<MatteColor?> ReadMatteAsync(string path)
    {
        try
        {
            // Decode a bounded local PNG with Windows Imaging. Never write, relink or
            // upgrade anything just because an older project was opened.
            using var file = File.OpenRead(path);
            if (file.Length is < 33 or > MatteColor.MaxFileBytes) return null;
            var png = new byte[(int)file.Length];
            file.ReadExactly(png);
            if (png[24] != 8 || png[25] is not (2 or 6)) return null;
            using var stream = new MemoryStream(png, writable: false).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream);
            int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
            if (!MatteColor.SupportedSize(width, height) || decoder.FrameCount != 1) return null;
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return MatteColor.FromPixels(width, height, pixels.DetachPixelData(), png);
        }
        catch (Exception)
        {
            // An offline or unreadable picture still gets the regular image inspector.
            return null;
        }
    }

    private async void BindMatte(StackPanel host, string? mediaRef, string? clipId)
    {
        if (_session is not { } session || mediaRef is null ||
            MediaLibraryCommands.MattePath(session, mediaRef) is not { } path)
        {
            ClearMatte();
            return;
        }
        var uses = MediaLibraryCommands.MatteUsageCount(session, mediaRef);
        var target = new MatteTarget(path, mediaRef, clipId, uses);
        if (_matte == target) return;
        ClearMatte();
        _matte = target;

        // Decode older package mattes off the UI thread. Rapid selection changes may
        // have replaced this inspector (even with another instance of the same fill).
        MatteColor? matte;
        await _matteDecoder.WaitAsync();
        try
        {
            if (!ReferenceEquals(_matte, target)) return;
            matte = await Task.Run(() => ReadMatteAsync(path));
        }
        finally { _matteDecoder.Release(); }
        if (!ReferenceEquals(_matte, target)) return;
        if (matte is null) { ClearMatte(); return; }

        var well = new ColorWell
        {
            Purpose = "Matte color", AllowAlpha = false, ShowValue = true,
            ColorValue = TextClipCommands.ParseHexColor(matte.Hex)
        };
        var all = new CheckBox { Content = uses == 2 ? "Apply to both clips" : $"Apply to all {uses} clips", IsChecked = false };
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.SecondaryBrush,
            Visibility = Visibility.Collapsed
        };
        if (uses > 1 && clipId is null)
        {
            message.Text = uses == 2 ? "Changes both clips using this matte." : $"Changes all {uses} clips using this matte.";
            message.Visibility = Visibility.Visible;
        }
        host.Children.Add(new EditorRow
        {
            Label = "Matte color", LabelHelp = "Change the fill while keeping masks and animation.",
            RowContent = well
        });
        if (clipId is not null && uses > 1) host.Children.Add(all);
        host.Children.Add(message);
        host.Visibility = Visibility.Visible;

        string? Scope() => all.IsChecked == true ? null : clipId;
        well.ColorChanged += (_, rgb) =>
        {
            if (!ReferenceEquals(target, _matte)) return;
            static byte Channel(double v) => (byte)Math.Round(v * 255);
            _previewingMatte = true;
            MattePreviewChanged?.Invoke(this, new MattePreview(mediaRef, Scope(), Channel(rgb.R), Channel(rgb.G), Channel(rgb.B), matte));
        };
        well.CommitRequested += (_, _) =>
        {
            if (!ReferenceEquals(target, _matte)) return;
            EndMattePreview();
            if (well.Hex == matte.Hex) return;
            if (MediaLibraryCommands.MattePath(session, mediaRef) != path ||
                MediaLibraryCommands.MatteUsageCount(session, mediaRef) != uses)
            {
                ClearMatte();
                MediaLibraryChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
            var result = MediaLibraryCommands.SetMatteColor(session, mediaRef, Scope(), matte, well.Hex);
            if (!result.Ok)
            {
                well.ColorValue = TextClipCommands.ParseHexColor(matte.Hex);
                message.Text = result.Error;
                message.Foreground = AppTheme.Status.WarningBrush;
                message.Visibility = Visibility.Visible;
                return;
            }
            ClearMatte();
            MediaLibraryChanged?.Invoke(this, EventArgs.Empty);
        };
    }
}
