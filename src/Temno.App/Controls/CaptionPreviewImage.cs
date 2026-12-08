using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.Core.Models;
using Temno.Media.Text;

namespace Temno.App.Controls;

/// <summary>
/// Shows a looping caption preview, rendered by <see cref="CaptionPreview"/> — which is the real
/// timeline renderer — so what this shows is what an export produces. Mac: `CaptionAnimatedPreview`
/// and the per-cell preview in `CaptionPresetGallery`.
/// <para>
/// At rest it holds a single **poster frame** and subscribes to nothing. Only while
/// <see cref="Animate"/> is true does it join the shared 30 fps ticker, so a grid of resting cells
/// costs one bitmap each.
/// </para>
/// </summary>
public sealed partial class CaptionPreviewImage : UserControl
{
    private const int Fps = 30;

    private readonly Image _image = new()
    {
        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private TextStyle _style = new();
    private Transform _transform = CaptionPreview.GalleryTransform();
    private TextAnimation? _animation;
    private string _content = CaptionPreview.GallerySample;

    private WriteableBitmap? _bitmap;
    private byte[]? _scratch;
    private int _frame;
    private bool _rendering;
    private bool _dirty;
    private bool _suppressInvalidate;
    private bool _joined;

    private XamlRoot? _hookedRoot;

    public event EventHandler? RasterizationScaleChanged;

    public CaptionPreviewImage()
    {
        var host = new Grid
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
        };
        host.Children.Add(_image);
        Content = host;
        IsHitTestVisible = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// Device pixels after <see cref="XamlRoot.RasterizationScale"/>, uniformly fitted within
    /// <see cref="CaptionPreview.MaxRenderDimension"/> so aspect ratio is always preserved.
    /// Callers pass CSS / logical pixels in <see cref="RenderPixelWidth"/>; this is what actually
    /// gets rasterized.
    /// </summary>
    public int EffectiveRenderWidth => ComputeEffectiveRenderSize().Width;

    public int EffectiveRenderHeight => ComputeEffectiveRenderSize().Height;

    public double CurrentRasterizationScale => XamlRoot?.RasterizationScale ?? 1.0;

    /// <summary>Runs the loop. False shows the settled poster frame and does no per-frame work.</summary>
    public static readonly DependencyProperty AnimateProperty = DependencyProperty.Register(
        nameof(Animate), typeof(bool), typeof(CaptionPreviewImage),
        new PropertyMetadata(false, (d, _) => ((CaptionPreviewImage)d).Sync()));

    public bool Animate
    {
        get => (bool)GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    /// <summary>Pixel size to rasterize at, in CSS / logical pixels. Device pixels are scaled uniformly by <see cref="XamlRoot.RasterizationScale"/>.</summary>
    public static readonly DependencyProperty RenderPixelWidthProperty = DependencyProperty.Register(
        nameof(RenderPixelWidth), typeof(int), typeof(CaptionPreviewImage),
        new PropertyMetadata(168, (d, _) => ((CaptionPreviewImage)d).OnRenderPixelSizePropertyChanged()));

    public int RenderPixelWidth
    {
        get => (int)GetValue(RenderPixelWidthProperty);
        set => SetValue(RenderPixelWidthProperty, value);
    }

    public static readonly DependencyProperty RenderPixelHeightProperty = DependencyProperty.Register(
        nameof(RenderPixelHeight), typeof(int), typeof(CaptionPreviewImage),
        new PropertyMetadata(96, (d, _) => ((CaptionPreviewImage)d).OnRenderPixelSizePropertyChanged()));

    public int RenderPixelHeight
    {
        get => (int)GetValue(RenderPixelHeightProperty);
        set => SetValue(RenderPixelHeightProperty, value);
    }

    /// <summary>
    /// Updates <see cref="RenderPixelWidth"/> and <see cref="RenderPixelHeight"/> together so a
    /// size change never triggers an intermediate render with mismatched dimensions.
    /// </summary>
    public void SetRenderPixelSize(int width, int height, bool invalidate = true)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        if (RenderPixelWidth == w && RenderPixelHeight == h)
            return;

        _suppressInvalidate = true;
        try
        {
            RenderPixelWidth = w;
            RenderPixelHeight = h;
        }
        finally
        {
            _suppressInvalidate = false;
        }

        if (invalidate)
            Invalidate();
    }

    /// <summary>Replaces what the preview shows and restarts its loop from frame 0.</summary>
    public void Configure(string content, TextStyle style, Transform transform, TextAnimation? animation)
    {
        _content = content ?? "";
        _style = style ?? new TextStyle();
        _transform = transform ?? CaptionPreview.GalleryTransform();
        _animation = animation;
        _frame = 0;
        Invalidate();
    }

    /// <summary>
    /// Re-rasterize the current clip without restarting the loop. Overlay drag mutates
    /// <see cref="Transform.CenterX"/> / <c>CenterY</c> in place.
    /// </summary>
    public void Refresh() => Invalidate();

    private int LoopFrames => Math.Max(1, CaptionPreview.LoopFrames(_animation?.Preset));

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        HookXamlRoot();
        Sync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnhookXamlRoot();
        Leave();
    }

    private void HookXamlRoot()
    {
        if (XamlRoot is null || ReferenceEquals(XamlRoot, _hookedRoot)) return;
        UnhookXamlRoot();
        _hookedRoot = XamlRoot;
        _hookedRoot.Changed += OnXamlRootChanged;
    }

    private void UnhookXamlRoot()
    {
        if (_hookedRoot is null) return;
        _hookedRoot.Changed -= OnXamlRootChanged;
        _hookedRoot = null;
    }

    private void OnRenderPixelSizePropertyChanged()
    {
        if (!_suppressInvalidate)
            Invalidate();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        RasterizationScaleChanged?.Invoke(this, EventArgs.Empty);
        Invalidate();
    }

    private (int Width, int Height) ComputeEffectiveRenderSize()
        => CaptionPreview.ComputeRenderPixels(
            RenderPixelWidth, RenderPixelHeight, CurrentRasterizationScale, CaptionPreview.MaxRenderDimension);

    private void Sync()
    {
        if (Animate && IsLoaded && Visibility == Visibility.Visible) Join();
        else Leave();
        Invalidate();
    }

    private void Join()
    {
        if (_joined) return;
        _joined = true;
        PreviewTicker.Add(this);
    }

    private void Leave()
    {
        if (!_joined) return;
        _joined = false;
        PreviewTicker.Remove(this);
        // Settle on the poster frame so a cell that stops animating does not freeze mid-word.
        _frame = LoopFrames - 1;
        Invalidate();
    }

    internal void Tick()
    {
        _frame = (_frame + 1) % LoopFrames;
        Invalidate();
    }

    private async void Invalidate()
    {
        if (!IsLoaded || Visibility != Visibility.Visible) return;
        if (_rendering)
        {
            _dirty = true;
            return;
        }

        HookXamlRoot();
        var (width, height) = ComputeEffectiveRenderSize();
        var frame = Animate ? _frame : LoopFrames - 1;
        var content = _content;
        var style = _style;
        var animation = _animation;
        var transform = new Transform
        {
            CenterX = _transform.CenterX,
            CenterY = _transform.CenterY,
            Width = _transform.Width,
            Height = _transform.Height,
            Rotation = _transform.Rotation,
            FlipHorizontal = _transform.FlipHorizontal,
            FlipVertical = _transform.FlipVertical,
        };

        _rendering = true;
        try
        {
            var clip = CaptionPreview.BuildClip(content, style, transform, animation);
            using var rendered = await Task.Run(() => CaptionPreview.RenderAsync(clip, frame, width, height));
            if (!IsLoaded || Visibility != Visibility.Visible)
                return;
            if (rendered is null)
            {
                _image.Source = null;
                return;
            }
            _image.Source = ToBitmap(rendered);
        }
        catch (Exception)
        {
            // A preview must never take the editor down. Showing nothing is the honest failure.
            if (IsLoaded)
                _image.Source = null;
        }
        finally
        {
            _rendering = false;
            if (_dirty && IsLoaded && Visibility == Visibility.Visible)
            {
                _dirty = false;
                Invalidate();
            }
        }
    }

    private WriteableBitmap ToBitmap(Temno.Media.VideoFrame frame)
    {
        var length = checked(frame.Width * frame.Height * 4);
        if (length > frame.Data.Length) length = frame.Data.Length;

        var bgra = _scratch;
        if (bgra is null || bgra.Length != length)
        {
            bgra = new byte[length];
            _scratch = bgra;
        }

        var written = CaptionPreview.ToPremultipliedBgra(frame, bgra);

        var bitmap = _bitmap;
        if (bitmap is null || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
        {
            bitmap = new WriteableBitmap(frame.Width, frame.Height);
            _bitmap = bitmap;
        }
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(bgra, 0, Math.Min(written, (int)bitmap.PixelBuffer.Capacity));
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>
    /// One rendering subscription for every animating preview in the app, rather than a timer each.
    /// A gallery of cells with one hovered must cost one hovered cell, not N timers.
    /// </summary>
    private static class PreviewTicker
    {
        private static readonly List<CaptionPreviewImage> Active = [];
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1.0 / Fps);
        private static bool _hooked;
        private static DateTime _last = DateTime.MinValue;

        public static void Add(CaptionPreviewImage image)
        {
            if (Active.Contains(image)) return;
            Active.Add(image);
            if (_hooked) return;
            _hooked = true;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRendering;
        }

        public static void Remove(CaptionPreviewImage image)
        {
            Active.Remove(image);
            if (Active.Count > 0 || !_hooked) return;
            _hooked = false;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering;
        }

        private static void OnRendering(object? sender, object e)
        {
            // CompositionTarget.Rendering fires at display refresh, which is usually faster than the
            // 30 fps the previews are authored at; throttle rather than render every vsync.
            var now = DateTime.UtcNow;
            if (now - _last < Interval) return;
            _last = now;
            for (var i = Active.Count - 1; i >= 0; i--) Active[i].Tick();
        }
    }
}
