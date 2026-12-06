using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Temno.App.Theme;
using Temno.Core.IO;
using Temno.Core.Ui;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace Temno.App.Controls.Shared;

public enum GeneratingOverlayDensity
{
    GridTile,
    CompactListThumb,
    TimelineClip,
    Preview,
}

/// <summary>
/// WP-473: Token-driven R3 animated generating overlay shared across Media Library (Grid and List),
/// Preview Monitor (Source and Timeline), and Timeline clips. Uses GPU-independent animations
/// (<see cref="CompositeTransform.TranslateX"/>, <see cref="CompositeTransform.ScaleX"/>,
/// <see cref="UIElement.Opacity"/>), honors <see cref="Motion.ReduceMotion"/>, and stops all
/// storyboards unconditionally on <see cref="FrameworkElement.Unloaded"/>, collapse, or <see cref="Stop"/>.
/// </summary>
public sealed class GeneratingOverlayControl : Grid
{
    private const int MaxBackdropCacheEntries = 24;
    private const int MaxFirstSeenEntries = 256;
    private const int BlurMaxDimension = 80;
    private const int BlurRadius = 3;

    // Optional verification seams (unset in normal use -> zero overhead).
    private static readonly bool ForceReduceMotionEnv =
        string.Equals(EnvCompat.Get("TEMNO_REDUCE_MOTION"), "1", StringComparison.Ordinal);
    private static readonly string? TracePath = EnvCompat.Get("TEMNO_GEN_OVERLAY_TRACE");
    private static readonly object TraceGate = new();

    private static readonly ConcurrentDictionary<string, DateTimeOffset> FirstSeenAnchors = new(StringComparer.Ordinal);
    private static readonly Dictionary<(string Path, long LastWriteTicks), ImageSource> BackdropCache = new();
    private static readonly Queue<(string Path, long LastWriteTicks)> BackdropCacheOrder = new();

    private static int _activeAnimationCount;
    private static int _totalStartedCount;
    private static int _totalStoppedCount;

    public static int ActiveAnimationCount => Volatile.Read(ref _activeAnimationCount);
    public static int TotalStartedCount => Volatile.Read(ref _totalStartedCount);
    public static int TotalStoppedCount => Volatile.Read(ref _totalStoppedCount);

    private readonly Border _rootBorder;
    private readonly Grid _layerHost;
    private readonly RectangleGeometry _hostClip = new();
    private readonly Image _backdropImage;
    private readonly Border _scrimBorder;
    private readonly Canvas _shimmerHost;
    private readonly Border _shimmerBand;
    private readonly CompositeTransform _shimmerTransform = new() { Rotation = AppTheme.Generating.ShimmerAngleDegrees };
    private readonly StackPanel _contentPanel;
    private readonly TextBlock _labelText;
    private readonly Border _progressTrack;
    private readonly Border _progressFill;
    private readonly CompositeTransform _progressTransform = new() { ScaleX = 0 };

    private GeneratingOverlayDensity _density = GeneratingOverlayDensity.GridTile;
    private string _label = "Generating…";
    private DateTimeOffset? _startedAt;
    private DateTimeOffset _fallbackAnchor = DateTimeOffset.UtcNow;
    private bool _isActive = true;
    private bool? _reduceMotionOverride;
    private CornerRadius _overlayCornerRadius = AppTheme.CornerRadius.None;

    private Storyboard? _shimmerStoryboard;
    private Storyboard? _progressStoryboard;
    private Storyboard? _labelPulseStoryboard;
    private bool _isAnimating;
    private double _animatedWidth;
    private double _animatedHeight;
    private long _visibilityCallbackToken;
    private bool _hasVisibilityCallback;

    public GeneratingOverlayControl()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _backdropImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = AppTheme.Opacity.High,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        _scrimBorder = new Border
        {
            Background = AppTheme.Background.OverlayScrimBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        _shimmerBand = new Border
        {
            Background = AppTheme.Generating.ShimmerBrush,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _shimmerTransform,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        _shimmerHost = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
        };
        _shimmerHost.Children.Add(_shimmerBand);

        _labelText = new TextBlock
        {
            Text = _label,
            FontWeight = FontWeights.SemiBold,
            Foreground = AppTheme.Ai.GradientBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            IsHitTestVisible = false,
        };

        _progressFill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = AppTheme.Generating.ProgressBrush,
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = _progressTransform,
            IsHitTestVisible = false,
        };

        _progressTrack = new Border
        {
            Background = AppTheme.Generating.TrackBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
            Child = _progressFill,
        };

        _contentPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _contentPanel.Children.Add(_labelText);
        _contentPanel.Children.Add(_progressTrack);

        _layerHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Clip = _hostClip,
            IsHitTestVisible = false,
        };
        _layerHost.Children.Add(_backdropImage);
        _layerHost.Children.Add(_scrimBorder);
        _layerHost.Children.Add(_shimmerHost);
        _layerHost.Children.Add(_contentPanel);

        _rootBorder = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = AppTheme.Generating.SurfaceWashBrush,
            CornerRadius = _overlayCornerRadius,
            IsHitTestVisible = false,
            Child = _layerHost,
        };

        Children.Add(_rootBorder);
        ApplyDensityStyle();
        UpdateAutomation();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    public GeneratingOverlayDensity Density
    {
        get => _density;
        set
        {
            if (_density == value) return;
            _density = value;
            ApplyDensityStyle();
            UpdateAdaptiveLayout(ActualWidth, ActualHeight);
        }
    }

    public string Label
    {
        get => _label;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "Generating…" : value;
            if (string.Equals(_label, next, StringComparison.Ordinal)) return;
            _label = next;
            _labelText.Text = next;
            UpdateAutomation();
        }
    }

    public DateTimeOffset? StartedAt
    {
        get => _startedAt;
        set
        {
            if (_startedAt == value) return;
            _startedAt = value;
            if (IsLoaded && Visibility == Visibility.Visible && _isActive)
                RestartProgressAnimation();
            else
                ApplyStaticProgress();
        }
    }

    public ImageSource? ReferenceBackdrop
    {
        get => _backdropImage.Source;
        set
        {
            if (ReferenceEquals(_backdropImage.Source, value)) return;
            _backdropImage.Source = value;
            var hasBackdrop = value is not null;
            _backdropImage.Visibility = hasBackdrop ? Visibility.Visible : Visibility.Collapsed;
            _scrimBorder.Visibility = hasBackdrop ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (!_isActive)
                Stop();
            else
                SyncAnimationState();
        }
    }

    public bool? ReduceMotionOverride
    {
        get => _reduceMotionOverride;
        set
        {
            if (_reduceMotionOverride == value) return;
            _reduceMotionOverride = value;
            SyncAnimationState();
        }
    }

    public CornerRadius OverlayCornerRadius
    {
        get => _overlayCornerRadius;
        set
        {
            if (_overlayCornerRadius == value) return;
            _overlayCornerRadius = value;
            _rootBorder.CornerRadius = value;
        }
    }

    public bool EffectiveReduceMotion => _reduceMotionOverride ?? (Motion.ReduceMotion || ForceReduceMotionEnv);

    public double CurrentProgress => _progressTransform.ScaleX;

    public bool IsAnimating => _isAnimating;

    /// <summary>Stops and releases every storyboard owned by this overlay. Safe to call repeatedly.</summary>
    public void Stop()
    {
        StopStoryboards("stop");
        _shimmerBand.Visibility = Visibility.Collapsed;
        _labelText.Opacity = 1.0;
    }

    /// <summary>
    /// Returns a monotonic anchor timestamp for <paramref name="assetId"/> so progress never resets
    /// to 0 across workspace or timeline rebuilds even when <c>GenerationInput.CreatedAt</c> is null.
    /// </summary>
    public static DateTimeOffset ResolveAnchor(string assetId, DateTimeOffset? explicitStartedAt)
    {
        if (explicitStartedAt is { } ts)
        {
            FirstSeenAnchors.TryRemove(assetId, out _);
            return ts;
        }

        if (string.IsNullOrEmpty(assetId))
            return DateTimeOffset.UtcNow;

        if (FirstSeenAnchors.Count >= MaxFirstSeenEntries && !FirstSeenAnchors.ContainsKey(assetId))
            FirstSeenAnchors.Clear();

        return FirstSeenAnchors.GetOrAdd(assetId, static _ => DateTimeOffset.UtcNow);
    }

    public static void ForgetAnchor(string assetId)
    {
        if (!string.IsNullOrEmpty(assetId))
            FirstSeenAnchors.TryRemove(assetId, out _);
    }

    public static void PruneAnchors(IReadOnlySet<string> activeAssetIds)
    {
        if (FirstSeenAnchors.IsEmpty) return;
        foreach (var key in FirstSeenAnchors.Keys)
        {
            if (!activeAssetIds.Contains(key))
                FirstSeenAnchors.TryRemove(key, out _);
        }
    }

    public static ImageSource? TryGetCachedBlurredBackdrop(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        try
        {
            if (!File.Exists(filePath)) return null;
            var full = Path.GetFullPath(filePath);
            var ticks = File.GetLastWriteTimeUtc(full).Ticks;
            return BackdropCache.TryGetValue((full, ticks), out var cached) ? cached : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Decodes a reference image off-thread to a small buffer, applies a 3-pass separable box blur
    /// (smooth Gaussian approximation), and returns a UI-thread <see cref="WriteableBitmap"/> cached by mtime.
    /// </summary>
    public static async Task<ImageSource?> LoadBlurredBackdropAsync(string? filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        string full;
        long ticks;
        try
        {
            if (!File.Exists(filePath)) return null;
            full = Path.GetFullPath(filePath);
            ticks = File.GetLastWriteTimeUtc(full).Ticks;
        }
        catch
        {
            return null;
        }

        var key = (full, ticks);
        if (BackdropCache.TryGetValue(key, out var cached))
            return cached;

        var blurred = await Task.Run(() => DecodeAndBlurAsync(full, ct), ct).ConfigureAwait(true);
        if (ct.IsCancellationRequested || blurred is null)
            return null;

        var (pixels, width, height) = blurred.Value;
        var bitmap = new WriteableBitmap(width, height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(pixels, 0, pixels.Length);
        }
        bitmap.Invalidate();

        if (!BackdropCache.ContainsKey(key))
        {
            while (BackdropCache.Count >= MaxBackdropCacheEntries && BackdropCacheOrder.Count > 0)
                BackdropCache.Remove(BackdropCacheOrder.Dequeue());
            BackdropCache[key] = bitmap;
            BackdropCacheOrder.Enqueue(key);
        }

        return bitmap;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hasVisibilityCallback)
        {
            _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
            _hasVisibilityCallback = true;
        }
        UpdateAdaptiveLayout(ActualWidth, ActualHeight);
        SyncAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hasVisibilityCallback)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _hasVisibilityCallback = false;
        }
        StopStoryboards("unloaded");
        _shimmerBand.Visibility = Visibility.Collapsed;
        _labelText.Opacity = 1.0;
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (Visibility != Visibility.Visible)
        {
            StopStoryboards("collapsed");
            _shimmerBand.Visibility = Visibility.Collapsed;
            _labelText.Opacity = 1.0;
            return;
        }

        UpdateAdaptiveLayout(ActualWidth, ActualHeight);
        SyncAnimationState();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var h = e.NewSize.Height;
        _hostClip.Rect = new Rect(0, 0, Math.Max(0, w), Math.Max(0, h));
        UpdateAdaptiveLayout(w, h);

        if (!IsLoaded || Visibility != Visibility.Visible || !_isActive)
            return;

        if (!_isAnimating)
        {
            SyncAnimationState();
            return;
        }

        if (Math.Abs(w - _animatedWidth) >= 2.0 || Math.Abs(h - _animatedHeight) >= 2.0)
            RestartShimmerAnimation(w, h);
    }

    private void ApplyDensityStyle()
    {
        _rootBorder.Background = _density == GeneratingOverlayDensity.TimelineClip
            ? AppTheme.Generating.TimelineWashBrush
            : AppTheme.Generating.SurfaceWashBrush;

        switch (_density)
        {
            case GeneratingOverlayDensity.CompactListThumb:
                _contentPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
                _contentPanel.VerticalAlignment = VerticalAlignment.Bottom;
                _contentPanel.Padding = AppTheme.Padding.Xs;
                _contentPanel.Margin = AppTheme.Padding.None;
                _contentPanel.Spacing = AppTheme.Spacing.None;
                _labelText.Visibility = Visibility.Collapsed;
                _progressTrack.HorizontalAlignment = HorizontalAlignment.Stretch;
                _progressTrack.Width = double.NaN;
                _progressTrack.Height = AppTheme.Generating.CompactBarHeight;
                ApplyBarCornerRadius(AppTheme.Generating.CompactBarHeight);
                break;

            case GeneratingOverlayDensity.TimelineClip:
                _contentPanel.HorizontalAlignment = HorizontalAlignment.Center;
                _contentPanel.VerticalAlignment = VerticalAlignment.Center;
                // Inset below the clip's top title pill (AppTheme.Spacing.Lg = 14 px height).
                _contentPanel.Padding = AppTheme.Padding.None;
                _contentPanel.Margin = new Thickness(AppTheme.Spacing.Xs, AppTheme.Spacing.Lg, AppTheme.Spacing.Xs, AppTheme.Spacing.Xxs);
                _contentPanel.Spacing = AppTheme.Spacing.Xxs;
                _labelText.FontSize = AppTheme.FontSize.Xs;
                _progressTrack.HorizontalAlignment = HorizontalAlignment.Center;
                _progressTrack.Width = AppTheme.Generating.TimelineBarWidth;
                _progressTrack.Height = AppTheme.Generating.TimelineBarHeight;
                ApplyBarCornerRadius(AppTheme.Generating.TimelineBarHeight);
                break;

            case GeneratingOverlayDensity.Preview:
                _contentPanel.HorizontalAlignment = HorizontalAlignment.Center;
                _contentPanel.VerticalAlignment = VerticalAlignment.Center;
                _contentPanel.Padding = AppTheme.Padding.Xl;
                _contentPanel.Margin = AppTheme.Padding.None;
                _contentPanel.Spacing = AppTheme.Spacing.Lg;
                _labelText.FontSize = AppTheme.FontSize.Xl;
                _labelText.Visibility = Visibility.Visible;
                _labelText.MaxWidth = double.PositiveInfinity;
                _progressTrack.HorizontalAlignment = HorizontalAlignment.Center;
                _progressTrack.Width = AppTheme.Generating.PreviewBarWidth;
                _progressTrack.Height = AppTheme.Generating.PreviewBarHeight;
                ApplyBarCornerRadius(AppTheme.Generating.PreviewBarHeight);
                break;

            default: // GridTile
                _contentPanel.HorizontalAlignment = HorizontalAlignment.Center;
                _contentPanel.VerticalAlignment = VerticalAlignment.Center;
                _contentPanel.Padding = AppTheme.Padding.Sm;
                _contentPanel.Margin = AppTheme.Padding.None;
                _contentPanel.Spacing = AppTheme.Spacing.Sm;
                _labelText.FontSize = AppTheme.FontSize.Xs;
                _labelText.Visibility = Visibility.Visible;
                _progressTrack.HorizontalAlignment = HorizontalAlignment.Center;
                _progressTrack.Width = AppTheme.Generating.GridBarWidth;
                _progressTrack.Height = AppTheme.Generating.GridBarHeight;
                ApplyBarCornerRadius(AppTheme.Generating.GridBarHeight);
                break;
        }
    }

    private void ApplyBarCornerRadius(double barHeight)
    {
        // Capsule radius = height / 2 (DESIGN.md §1 runtime-computed concentric capsule exception).
        var capsule = new CornerRadius(barHeight / 2.0);
        _progressTrack.CornerRadius = capsule;
        _progressFill.CornerRadius = capsule;
    }

    private void UpdateAdaptiveLayout(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        switch (_density)
        {
            case GeneratingOverlayDensity.TimelineClip:
                var showDetail = width >= AppTheme.ComponentSize.TimelineClipLabelMinWidth
                    && height >= AppTheme.Generating.TimelineDetailMinHeight;
                _contentPanel.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;
                if (showDetail)
                {
                    _labelText.Visibility = height >= AppTheme.Generating.TimelineLabelMinHeight
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                    _labelText.MaxWidth = Math.Max(20, width - AppTheme.Spacing.SmMd);
                    _progressTrack.Width = Math.Min(
                        AppTheme.Generating.TimelineBarWidth,
                        Math.Max(20, width - AppTheme.Spacing.MdLg));
                }
                break;

            case GeneratingOverlayDensity.GridTile:
                _contentPanel.Visibility = Visibility.Visible;
                _labelText.Visibility = height >= 42 ? Visibility.Visible : Visibility.Collapsed;
                _labelText.MaxWidth = Math.Max(32, width - AppTheme.Spacing.MdLg);
                _progressTrack.Width = Math.Min(
                    AppTheme.Generating.GridBarWidth,
                    Math.Max(24, width - AppTheme.Spacing.Xl));
                break;

            case GeneratingOverlayDensity.CompactListThumb:
                _contentPanel.Visibility = Visibility.Visible;
                _labelText.Visibility = Visibility.Collapsed;
                break;

            case GeneratingOverlayDensity.Preview:
                _contentPanel.Visibility = Visibility.Visible;
                _labelText.Visibility = Visibility.Visible;
                _progressTrack.Width = Math.Min(
                    AppTheme.Generating.PreviewBarWidth,
                    Math.Max(80, width - AppTheme.Spacing.Xxl * 2));
                break;
        }
    }

    private void SyncAnimationState()
    {
        if (!IsLoaded || Visibility != Visibility.Visible || !_isActive)
        {
            Stop();
            return;
        }

        if (EffectiveReduceMotion)
        {
            StopStoryboards("reduce-motion");
            _shimmerBand.Visibility = Visibility.Collapsed;
            _labelText.Opacity = 1.0;
            _progressTransform.ScaleX = MediaGenerationPresentation.ProgressTarget;
            WriteTrace("reduce-motion-static");
            return;
        }

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 1 || h <= 1)
        {
            ApplyStaticProgress();
            return;
        }

        if (!_isAnimating)
            StartAllAnimations(w, h);
    }

    private void ApplyStaticProgress()
    {
        var anchor = _startedAt ?? _fallbackAnchor;
        _progressTransform.ScaleX = MediaGenerationPresentation.ComputeAsymptoticProgress(
            anchor, DateTimeOffset.UtcNow, EffectiveReduceMotion);
    }

    private void StartAllAnimations(double width, double height)
    {
        StopStoryboards("restart");

        _animatedWidth = width;
        _animatedHeight = height;

        StartShimmerStoryboard(width, height);
        StartProgressStoryboard();
        StartLabelPulseStoryboard();

        _isAnimating = true;
        Interlocked.Increment(ref _activeAnimationCount);
        Interlocked.Increment(ref _totalStartedCount);
        WriteTrace("start");
    }

    private void RestartShimmerAnimation(double width, double height)
    {
        _shimmerStoryboard?.Stop();
        _shimmerStoryboard = null;
        _animatedWidth = width;
        _animatedHeight = height;
        StartShimmerStoryboard(width, height);
    }

    private void RestartProgressAnimation()
    {
        _progressStoryboard?.Stop();
        _progressStoryboard = null;
        if (EffectiveReduceMotion)
        {
            _progressTransform.ScaleX = MediaGenerationPresentation.ProgressTarget;
            return;
        }
        StartProgressStoryboard();
    }

    private void StartShimmerStoryboard(double width, double height)
    {
        var bandWidth = Math.Clamp(width * AppTheme.Generating.ShimmerBandWidthFraction, 28, Math.Max(48, width * 0.65));
        var bandHeight = Math.Max(height * 2.2, height + 40);
        _shimmerBand.Width = bandWidth;
        _shimmerBand.Height = bandHeight;
        Canvas.SetLeft(_shimmerBand, 0);
        Canvas.SetTop(_shimmerBand, (height - bandHeight) / 2.0);
        _shimmerBand.Visibility = Visibility.Visible;

        var startX = -bandWidth * 1.35;
        var endX = width + bandWidth * 0.45;
        _shimmerTransform.TranslateX = startX;

        var anim = new DoubleAnimation
        {
            From = startX,
            To = endX,
            Duration = new Duration(TimeSpan.FromSeconds(AppTheme.Generating.ShimmerDurationSeconds)),
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Storyboard.SetTarget(anim, _shimmerTransform);
        Storyboard.SetTargetProperty(anim, "TranslateX");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        _shimmerStoryboard = sb;
        sb.Begin();
    }

    private void StartProgressStoryboard()
    {
        var now = DateTimeOffset.UtcNow;
        var anchor = _startedAt ?? _fallbackAnchor;
        var current = MediaGenerationPresentation.ComputeAsymptoticProgress(anchor, now, reduceMotion: false);
        var remaining = MediaGenerationPresentation.ComputeRemainingProgressDuration(anchor, now, reduceMotion: false);
        _progressTransform.ScaleX = current;

        if (remaining <= TimeSpan.Zero || current >= MediaGenerationPresentation.ProgressTarget - 0.001)
            return;

        var anim = new DoubleAnimation
        {
            From = current,
            To = MediaGenerationPresentation.ProgressTarget,
            Duration = new Duration(remaining),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        Storyboard.SetTarget(anim, _progressTransform);
        Storyboard.SetTargetProperty(anim, "ScaleX");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        _progressStoryboard = sb;
        sb.Begin();
    }

    private void StartLabelPulseStoryboard()
    {
        if (_density == GeneratingOverlayDensity.CompactListThumb)
            return;

        _labelText.Opacity = 1.0;
        var anim = new DoubleAnimation
        {
            From = 1.0,
            To = AppTheme.Opacity.High,
            Duration = new Duration(TimeSpan.FromSeconds(AppTheme.Generating.LabelPulseDurationSeconds)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(anim, _labelText);
        Storyboard.SetTargetProperty(anim, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        _labelPulseStoryboard = sb;
        sb.Begin();
    }

    private void StopStoryboards(string reason)
    {
        _shimmerStoryboard?.Stop();
        _shimmerStoryboard = null;
        _progressStoryboard?.Stop();
        _progressStoryboard = null;
        _labelPulseStoryboard?.Stop();
        _labelPulseStoryboard = null;

        if (!_isAnimating)
            return;

        _isAnimating = false;
        Interlocked.Decrement(ref _activeAnimationCount);
        Interlocked.Increment(ref _totalStoppedCount);
        WriteTrace(reason);
    }

    private void UpdateAutomation()
    {
        AutomationProperties.SetName(this, _label);
    }

    private void WriteTrace(string reason)
    {
        if (string.IsNullOrWhiteSpace(TracePath))
            return;

        try
        {
            var snapshot = new
            {
                activeAnimations = ActiveAnimationCount,
                totalStarted = TotalStartedCount,
                totalStopped = TotalStoppedCount,
                reduceMotion = EffectiveReduceMotion,
                density = _density.ToString(),
                label = _label,
                progress = Math.Round(_progressTransform.ScaleX, 4),
                reason,
                timestampUtc = DateTimeOffset.UtcNow.ToString("O"),
            };
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
            lock (TraceGate)
            {
                var tmp = TracePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, TracePath, overwrite: true);
            }
        }
        catch
        {
            // Diagnostic trace is best-effort only.
        }
    }

    private static async Task<(byte[] Pixels, int Width, int Height)?> DecodeAndBlurAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath);
            if (ct.IsCancellationRequested) return null;
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (ct.IsCancellationRequested) return null;

            var srcW = (int)decoder.PixelWidth;
            var srcH = (int)decoder.PixelHeight;
            if (srcW <= 0 || srcH <= 0) return null;

            int dstW, dstH;
            if (srcW >= srcH)
            {
                dstW = Math.Min(BlurMaxDimension, srcW);
                dstH = Math.Max(1, (int)Math.Round(dstW * (double)srcH / srcW));
            }
            else
            {
                dstH = Math.Min(BlurMaxDimension, srcH);
                dstW = Math.Max(1, (int)Math.Round(dstH * (double)srcW / srcH));
            }

            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)dstW,
                ScaledHeight = (uint)dstH,
                InterpolationMode = BitmapInterpolationMode.Linear,
            };
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            if (ct.IsCancellationRequested) return null;

            var pixels = data.DetachPixelData();
            if (pixels.Length < dstW * dstH * 4) return null;

            ApplySeparableBoxBlur(pixels, dstW, dstH, BlurRadius, passes: 3);
            return (pixels, dstW, dstH);
        }
        catch
        {
            return null;
        }
    }

    private static void ApplySeparableBoxBlur(byte[] bgra, int width, int height, int radius, int passes)
    {
        if (width < 2 || height < 2 || radius <= 0) return;
        var scratch = new byte[bgra.Length];
        for (var pass = 0; pass < passes; pass++)
        {
            // Horizontal pass: bgra -> scratch
            for (var y = 0; y < height; y++)
            {
                var row = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    int b = 0, g = 0, r = 0, a = 0, count = 0;
                    var x0 = Math.Max(0, x - radius);
                    var x1 = Math.Min(width - 1, x + radius);
                    for (var k = x0; k <= x1; k++)
                    {
                        var i = row + k * 4;
                        b += bgra[i];
                        g += bgra[i + 1];
                        r += bgra[i + 2];
                        a += bgra[i + 3];
                        count++;
                    }
                    var dst = row + x * 4;
                    scratch[dst] = (byte)(b / count);
                    scratch[dst + 1] = (byte)(g / count);
                    scratch[dst + 2] = (byte)(r / count);
                    scratch[dst + 3] = (byte)(a / count);
                }
            }

            // Vertical pass: scratch -> bgra
            for (var x = 0; x < width; x++)
            {
                for (var y = 0; y < height; y++)
                {
                    int b = 0, g = 0, r = 0, a = 0, count = 0;
                    var y0 = Math.Max(0, y - radius);
                    var y1 = Math.Min(height - 1, y + radius);
                    for (var k = y0; k <= y1; k++)
                    {
                        var i = (k * width + x) * 4;
                        b += scratch[i];
                        g += scratch[i + 1];
                        r += scratch[i + 2];
                        a += scratch[i + 3];
                        count++;
                    }
                    var dst = (y * width + x) * 4;
                    bgra[dst] = (byte)(b / count);
                    bgra[dst + 1] = (byte)(g / count);
                    bgra[dst + 2] = (byte)(r / count);
                    bgra[dst + 3] = (byte)(a / count);
                }
            }
        }
    }
}
