using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Theme;
using Temno.Core.Models;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Colors = Microsoft.UI.Colors;

namespace Temno.App.Controls;

/// <summary>
/// The timeline's visuals outlive a redraw. A pass works out what each track, clip, block, header and ruler
/// mark should look like and writes only what changed, so a scroll moves things and a selection restyles two
/// clips. Every visual remembers the values it last received: comparing them costs no XAML call.
/// Drawing used to clear the canvases and create some 1,500 objects per pass, which kept the GC busy.
/// </summary>
public sealed partial class TimelineControl
{
    /// <summary>Visuals of clips that scrolled off, kept for the next ones that scroll on.</summary>
    private const int MaxSpareClips = 64;
    private const int MaxSpareBlocks = 16;

    private readonly List<TrackLane> _lanes = [];
    private readonly Dictionary<string, ClipVisual> _clipVisuals = new(StringComparer.Ordinal);
    private readonly Stack<ClipVisual> _spareClips = new();
    private readonly Stack<BlockVisual> _spareBlocks = new();
    private readonly List<(Clip Clip, double Cx, double Cy, double Cw, double Ch, double Vx, double Vw)> _visibleClips = [];
    private readonly Dictionary<string, ClipVisual> _claimableClips = new(StringComparer.Ordinal);
    private readonly Stack<ClipVisual> _unclaimedClips = new();
    private readonly Dictionary<Color, SolidColorBrush> _brushes = new();

    /// <summary>One brush per colour. The timeline uses a few dozen at most: track, clip and marker colours.</summary>
    private SolidColorBrush BrushOf(Color color)
    {
        if (!_brushes.TryGetValue(color, out var brush))
            _brushes[color] = brush = new SolidColorBrush(color);
        return brush;
    }

    /// <summary>Drops every retained visual, so the next pass draws from nothing.</summary>
    private void ResetRetainedVisuals()
    {
        foreach (var clip in _lanes.SelectMany(lane => lane.Clips))
            clip.EndGenerating();
        LaneCanvas.Children.Clear();
        HeaderCanvas.Children.Clear();
        RulerCanvas.Children.Clear();
        _lanes.Clear();
        _clipVisuals.Clear();
        _spareClips.Clear();
        _spareBlocks.Clear();
        _headers.Clear();
        _headerDivider = null;
        _inGuide = null;
        _outGuide = null;
        _ruler = null;
    }

    /// <summary>An element and the values it last received, so an unchanged value costs a comparison.</summary>
    private class Retained<T>(T element)
        where T : FrameworkElement
    {
        private double _left = double.NaN;
        private double _top = double.NaN;
        private double _width = double.NaN;
        private double _height = double.NaN;
        private double _maxWidth = double.NaN;
        private double _opacity = 1;

        public T Element { get; } = element;

        public bool Shown { get; private set; } = true;

        public void Place(double left, double top)
        {
            if (left != _left) Canvas.SetLeft(Element, _left = left);
            if (top != _top) Canvas.SetTop(Element, _top = top);
        }

        public void Size(double width, double height)
        {
            if (width != _width) Element.Width = _width = width;
            if (height != _height) Element.Height = _height = height;
        }

        public void LimitWidth(double maxWidth)
        {
            if (maxWidth != _maxWidth) Element.MaxWidth = _maxWidth = maxWidth;
        }

        public void Fade(double opacity)
        {
            if (opacity != _opacity) Element.Opacity = _opacity = opacity;
        }

        public void Show(bool shown)
        {
            if (shown == Shown) return;
            Shown = shown;
            Element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>A retained item and the sibling elements it owns in its canvas.</summary>
    private interface IRetainedParts
    {
        UIElement[] Parts { get; }
    }

    /// <summary>
    /// Gives the leading <paramref name="children"/> the wanted order with the fewest removes and inserts.
    /// Children after the retained items (guides, indicators) stay where they are.
    /// </summary>
    private static void SyncOrder<T>(UIElementCollection children, List<T> shown, List<T> wanted)
        where T : class, IRetainedParts
    {
        var plan = RetainedOrder.Plan(shown, wanted);
        if (plan.IsEmpty) return;
        foreach (var index in plan.RemoveAt)
        {
            var parts = shown[index].Parts.Length;
            for (var part = parts - 1; part >= 0; part--)
                children.RemoveAt((index * parts) + part);
        }
        foreach (var index in plan.InsertAt)
        {
            var parts = wanted[index].Parts;
            for (var part = 0; part < parts.Length; part++)
                children.Insert((index * parts.Length) + part, parts[part]);
        }
        shown.Clear();
        shown.AddRange(wanted);
    }

    // ---- Tracks ----

    /// <summary>One track's lane: the tint and divider, then clips, transition blocks and trim handles, lowest first.</summary>
    private sealed class TrackLane : IRetainedParts
    {
        public TrackLane(string trackId)
        {
            TrackId = trackId;
            Root.Children.Add(Tint.Element);
            Root.Children.Add(Divider.Element);
            Root.Children.Add(ClipHost);
            Root.Children.Add(BlockHost);
            Root.Children.Add(HandleHost);
            Parts = [Root];
        }

        public string TrackId { get; }
        public Canvas Root { get; } = new();
        public UIElement[] Parts { get; }
        public Retained<Rectangle> Tint { get; } = new(new Rectangle());
        public Retained<Rectangle> Divider { get; } = new(new Rectangle { Fill = AppTheme.Border.SubtleBrush });
        public Canvas ClipHost { get; } = new();
        public Canvas BlockHost { get; } = new();
        public Canvas HandleHost { get; } = new();
        public List<ClipVisual> Clips { get; } = [];
        public List<BlockVisual> Blocks { get; } = [];
        public List<EdgeHandle> Handles { get; } = [];
        public Retained<Border>? LockScrim { get; set; }

        private Brush? _tint;

        public void SetTint(Brush brush)
        {
            if (!ReferenceEquals(_tint, brush)) Tint.Element.Fill = _tint = brush;
        }
    }

    /// <summary>Matches the lanes to the timeline's tracks, in track order.</summary>
    private void SyncLanes(Timeline timeline)
    {
        var tracks = timeline.Tracks;
        var same = _lanes.Count == tracks.Count;
        for (var ti = 0; same && ti < tracks.Count; ti++)
            same = string.Equals(_lanes[ti].TrackId, tracks[ti].Id, StringComparison.Ordinal);
        if (same) return;

        var byId = new Dictionary<string, TrackLane>(StringComparer.Ordinal);
        foreach (var lane in _lanes) byId.TryAdd(lane.TrackId, lane);
        var wanted = new List<TrackLane>(tracks.Count);
        foreach (var track in tracks)
            wanted.Add(byId.Remove(track.Id, out var lane) ? lane : new TrackLane(track.Id));

        var leaving = _lanes.Except(wanted).ToList();
        SyncOrder(LaneCanvas.Children, _lanes, wanted);
        foreach (var lane in leaving)
        {
            lane.ClipHost.Children.Clear();
            lane.BlockHost.Children.Clear();
            foreach (var clip in lane.Clips) ReleaseClip(clip);
            foreach (var block in lane.Blocks) ReleaseBlock(block);
        }
    }

    // ---- Clips ----

    /// <summary>One clip's elements, lowest first: picture strip, body, generating overlay, waveform, name.</summary>
    private sealed class ClipVisual : IRetainedParts
    {
        private enum Layer { Strip, Body, Generating, Wave, WaveNote, Name }

        private readonly List<Layer> _layers = [];
        private readonly List<StripCell> _cells = [];
        private Canvas? _strip;
        private int _cellsUsed;

        public ClipVisual()
        {
            Parts = [Root];
            NameText = new TextBlock
            {
                FontSize = AppTheme.FontSize.Xs,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Name = new(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
                CornerRadius = AppTheme.CornerRadius.Xxs,
                Padding = AppTheme.Padding.HXs,
                Height = AppTheme.Spacing.Lg,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = NameText,
            });
            Add(Layer.Body, Body.Element);
            Add(Layer.Name, Name.Element);
        }

        public Canvas Root { get; } = new();
        public UIElement[] Parts { get; }
        public string ClipId { get; set; } = "";
        public bool Claimed { get; set; }
        public ClipLook? Look { get; set; }
        public Retained<Border> Body { get; } = new(new Border { CornerRadius = new CornerRadius(AppTheme.Radius.XsSm) });
        public Retained<Border> Name { get; }
        public TextBlock NameText { get; }
        public Retained<GeneratingOverlayControl>? Generating { get; private set; }
        public WaveformVisual? Wave { get; private set; }
        public WaveNoteVisual? WaveNote { get; private set; }

        /// <summary>The clip's on-screen part and full span in content space, for placing its name.</summary>
        public (double Vx, double Vw, double Cx, double Cw, double Cy) Span { get; set; }

        private void Add(Layer layer, UIElement element)
        {
            var at = _layers.Count(existing => existing < layer);
            _layers.Insert(at, layer);
            Root.Children.Insert(at, element);
        }

        public void BeginStrip() => _cellsUsed = 0;

        public StripCell NextStripCell()
        {
            if (_strip is null) Add(Layer.Strip, _strip = new Canvas { IsHitTestVisible = false });
            if (_cellsUsed == _cells.Count)
            {
                var cell = new StripCell();
                _cells.Add(cell);
                _strip.Children.Add(cell.Element);
            }
            var next = _cells[_cellsUsed++];
            next.Show(true);
            return next;
        }

        public void EndStrip()
        {
            // A hidden cell lets go of its picture, so a relinked or closed project's frames can be freed.
            for (var i = _cellsUsed; i < _cells.Count; i++)
            {
                _cells[i].Show(false);
                _cells[i].SetPicture(null);
            }
        }

        public Retained<GeneratingOverlayControl> ShowGenerating()
        {
            if (Generating is null)
            {
                Generating = new(new GeneratingOverlayControl { Density = GeneratingOverlayDensity.TimelineClip });
                Add(Layer.Generating, Generating.Element);
            }
            return Generating;
        }

        public void EndGenerating()
        {
            if (Generating is null) return;
            Generating.Element.Stop();
            Root.Children.Remove(Generating.Element);
            _layers.Remove(Layer.Generating);
            Generating = null;
        }

        public WaveformVisual ShowWave()
        {
            if (Wave is null) Add(Layer.Wave, (Wave = new WaveformVisual()).Root.Element);
            Wave.Root.Show(true);
            return Wave;
        }

        public WaveNoteVisual ShowWaveNote()
        {
            if (WaveNote is null) Add(Layer.WaveNote, (WaveNote = new WaveNoteVisual()).Element);
            WaveNote.Show(true);
            return WaveNote;
        }

        /// <summary>Hides whichever of the waveform and its note this pass did not draw.</summary>
        public void KeepWave(bool bars, bool note)
        {
            if (!bars) Wave?.Root.Show(false);
            if (!note) WaveNote?.Show(false);
        }

        /// <summary>Off screen: stop animating and let go of pictures and audio, but keep the elements.</summary>
        public void Release()
        {
            BeginStrip();
            EndStrip();
            EndGenerating();
            KeepWave(bars: false, note: false);
            Wave?.Forget();
        }
    }

    /// <summary>Everything a clip's look depends on except its place and size.</summary>
    private readonly record struct ClipLook(
        string ClipId,
        int TrackIndex,
        string Label,
        MediaGenerationState State,
        string? StateLabel,
        Color Color,
        double LaneOpacity,
        bool Selected,
        bool Disabled,
        bool Locked,
        bool Adjustment,
        bool HasStrip);

    private List<ClipVisual> ClaimClipVisuals(TrackLane lane)
    {
        _claimableClips.Clear();
        _unclaimedClips.Clear();
        foreach (var visual in lane.Clips)
        {
            visual.Claimed = false;
            _claimableClips.TryAdd(visual.ClipId, visual);
        }

        var wanted = new List<ClipVisual?>(_visibleClips.Count);
        foreach (var (clip, _, _, _, _, _, _) in _visibleClips)
        {
            if (_claimableClips.Remove(clip.Id, out var kept)) kept.Claimed = true;
            wanted.Add(kept);
        }
        foreach (var visual in lane.Clips)
            if (!visual.Claimed) _unclaimedClips.Push(visual);

        // A clip that scrolls on takes over the visual of one that scrolled off.
        for (var i = 0; i < wanted.Count; i++)
        {
            var visual = wanted[i];
            if (visual is null)
            {
                visual = _unclaimedClips.TryPop(out var left) ? left : _spareClips.TryPop(out var spare) ? spare : MakeClipVisual();
                ForgetClip(visual);
                visual.ClipId = _visibleClips[i].Clip.Id;
                wanted[i] = visual;
            }
            _clipVisuals[visual.ClipId] = visual;
        }
        return wanted!;
    }

    private ClipVisual MakeClipVisual()
    {
        var visual = new ClipVisual();
        visual.Body.Element.PointerPressed += Clip_PointerPressed;
        return visual;
    }

    private void ReleaseUnclaimedClips()
    {
        while (_unclaimedClips.TryPop(out var visual)) ReleaseClip(visual);
    }

    private void ReleaseClip(ClipVisual visual)
    {
        ForgetClip(visual);
        visual.ClipId = "";
        visual.Release();
        if (_spareClips.Count < MaxSpareClips) _spareClips.Push(visual);
    }

    private void ForgetClip(ClipVisual visual)
    {
        if (_clipVisuals.TryGetValue(visual.ClipId, out var known) && ReferenceEquals(known, visual))
            _clipVisuals.Remove(visual.ClipId);
    }

    private void ApplyClipLook(ClipVisual visual, in ClipLook look)
    {
        if (visual.Look == look) return;
        visual.Look = look;

        var clipOpacity = look.Disabled ? Math.Min(look.LaneOpacity, AppTheme.Opacity.Medium) : look.LaneOpacity;
        var failed = look.State == MediaGenerationState.Failed;
        var body = visual.Body.Element;
        if (look.HasStrip)
        {
            // The strip lies under the body, so the border, radius and selection ring still belong to one element
            // and the clip keeps a single hit target. A Transparent brush is hit-testable in WinUI; null is not.
            body.Background = BrushOf(Colors.Transparent);
        }
        else if (failed && !look.Selected)
        {
            body.Background = AppTheme.Status.ErrorFillBrush;
        }
        else if (look.Disabled)
        {
            var fill = look.Selected ? AppTheme.Accent.Selected : look.Color;
            body.Background = BrushOf(Color.FromArgb((byte)Math.Round(clipOpacity * 255), fill.R, fill.G, fill.B));
        }
        else
        {
            body.Background = look.Selected ? AppTheme.Accent.SelectedBrush : BrushOf(look.Color);
        }
        body.BorderBrush = look.Selected
            ? AppTheme.Accent.BrandBrush
            : failed ? AppTheme.Status.ErrorBrush : AppTheme.Border.SubtleBrush;
        body.BorderThickness = new Thickness(look.Selected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin);
        visual.Body.Fade(look.Disabled
            ? (look.Selected ? AppTheme.Opacity.High : AppTheme.Opacity.Opaque)
            : look.LaneOpacity);
        body.IsHitTestVisible = !look.Locked;
        body.Tag = new ClipTag(look.ClipId, look.TrackIndex);

        var name = look.State switch
        {
            MediaGenerationState.Generating => $"{look.Label}, {look.StateLabel}",
            MediaGenerationState.Failed => $"{look.Label}, generation failed",
            _ => look.Label,
        };
        AutomationProperties.SetName(body, look.Disabled ? $"{name} (disabled)" : name);
        ToolTipService.SetToolTip(body, look switch
        {
            { Disabled: true } => $"{look.Label} — disabled (Shift+E to enable)",
            { Adjustment: true } => "Applies grading and effects to the tracks below.",
            { State: MediaGenerationState.Failed } => $"{look.Label} — {look.StateLabel}",
            _ => null,
        });

        visual.Name.Fade(look.Disabled ? AppTheme.Opacity.Strong : AppTheme.Opacity.Opaque);
        visual.NameText.Text = look.Label;
        visual.NameText.Foreground = look.Disabled ? AppTheme.Text.TertiaryBrush : AppTheme.Text.PrimaryBrush;
        visual.NameText.TextDecorations = look.Disabled ? TextDecorations.Strikethrough : TextDecorations.None;
    }

    // ---- Picture strip ----

    private sealed class StripCell : Retained<Border>
    {
        private readonly ImageBrush _brush;
        private ImageSource? _picture;
        private Rect? _crop;

        public StripCell()
            : this(new ImageBrush { Stretch = Stretch.UniformToFill })
        {
        }

        private StripCell(ImageBrush brush)
            : base(new Border { IsHitTestVisible = false, Background = brush })
            => _brush = brush;

        public void SetPicture(ImageSource? picture)
        {
            if (!ReferenceEquals(_picture, picture)) _brush.ImageSource = _picture = picture;
        }

        public void Crop(Rect? crop)
        {
            if (_crop == crop) return;
            _crop = crop;
            Element.Clip = crop is { } rect ? new RectangleGeometry { Rect = rect } : null;
        }
    }

    // ---- Waveform ----

    /// <summary>
    /// A clip's waveform: the centre line and one filled outline of every bar. The outline is traced again only when
    /// its <see cref="WaveformKey"/> changes or a scroll leaves the bars it holds; otherwise it just moves.
    /// </summary>
    private sealed class WaveformVisual
    {
        private readonly Line _centre = new()
        {
            Stroke = AppTheme.Text.MutedBrush,
            StrokeThickness = AppTheme.BorderWidth.Hairline,
            IsHitTestVisible = false,
        };
        private readonly TranslateTransform _shift = new();
        private readonly PolyLineSegment _outline = new();
        private readonly PathFigure _figure = new() { IsClosed = true, IsFilled = true };
        private (double X1, double X2, double Y) _centreAt;
        private (double X, double Y) _shiftBy;
        private readonly Microsoft.UI.Xaml.Shapes.Path _bars;
        private double _opacity = 1;

        public WaveformVisual()
        {
            _figure.Segments.Add(_outline);
            var geometry = new PathGeometry { FillRule = FillRule.Nonzero };
            geometry.Figures.Add(_figure);
            _bars = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = geometry,
                Fill = AppTheme.Text.SecondaryBrush,
                UseLayoutRounding = true,
                IsHitTestVisible = false,
                RenderTransform = _shift,
            };
            var root = new Canvas { IsHitTestVisible = false };
            root.Children.Add(_centre);
            root.Children.Add(_bars);
            Root = new(root);
        }

        public Retained<Canvas> Root { get; }
        public WaveformKey? Key { get; private set; }
        public WaveformBars Bars { get; private set; }
        public float[]? PartialPeaks { get; set; }

        public void SetOutline(in WaveformKey key, in WaveformBars bars, List<(double X, double Y)> outline)
        {
            Key = key;
            Bars = bars;
            var points = new PointCollection();
            for (var i = 1; i < outline.Count; i++) points.Add(new Point(outline[i].X, outline[i].Y));
            _figure.StartPoint = outline.Count > 0 ? new Point(outline[0].X, outline[0].Y) : default;
            _outline.Points = points;
        }

        public void MoveBars(double x, double y)
        {
            if (_shiftBy == (x, y)) return;
            _shiftBy = (x, y);
            _shift.X = x;
            _shift.Y = y;
        }

        public void MoveCentre(double x1, double x2, double y)
        {
            if (_centreAt == (x1, x2, y)) return;
            _centreAt = (x1, x2, y);
            _centre.X1 = x1;
            _centre.X2 = x2;
            _centre.Y1 = _centre.Y2 = y;
        }

        /// <summary>Fades the line and the bars apart, not as one group, so the line still shows through the bars.</summary>
        public void Fade(double opacity)
        {
            if (_opacity == opacity) return;
            _opacity = opacity;
            _centre.Opacity = _bars.Opacity = opacity;
        }

        public void Forget()
        {
            Key = null;
            PartialPeaks = null;
        }
    }

    /// <summary>What a waveform's bars depend on. Not the clip's place on the timeline: moving it keeps the bars.</summary>
    private readonly record struct WaveformKey(
        long Revision,
        int TrimStartFrame,
        int DurationFrames,
        double Speed,
        double Fps,
        double PixelsPerFrame,
        double Height,
        double RasterScale);

    /// <summary>The waveform's loading, offline, no-audio or error text.</summary>
    private sealed class WaveNoteVisual() : Retained<TextBlock>(new TextBlock
    {
        FontSize = AppTheme.FontSize.Xs,
        IsHitTestVisible = false,
        TextTrimming = TextTrimming.CharacterEllipsis,
    })
    {
        private (string Text, Brush Ink, string Tip)? _note;

        public void SetNote(string text, Brush ink, string tip)
        {
            if (_note == (text, ink, tip)) return;
            _note = (text, ink, tip);
            Element.Text = text;
            Element.Foreground = ink;
            ToolTipService.SetToolTip(Element, tip);
        }
    }

    // ---- Trim handles ----

    /// <summary>A selected clip's trim handle. A lane reuses its handles for whichever clips show them.</summary>
    private sealed class EdgeHandle : Retained<Border>
    {
        private readonly Retained<Border> _grip;
        private (string ClipId, int TrackIndex, string Label, bool Left)? _look;

        public EdgeHandle()
            : base(new Border { Background = AppTheme.Accent.TimecodeBrush, Opacity = AppTheme.Opacity.High })
        {
            _grip = new(new Border
            {
                CornerRadius = AppTheme.CornerRadius.Hairline,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = AppTheme.Accent.PrimaryBrush,
                Opacity = AppTheme.Opacity.Prominent,
                IsHitTestVisible = false,
            });
            Element.Child = _grip.Element;
        }

        public void SetLook(string clipId, int trackIndex, string clipLabel, bool left)
        {
            if (_look == (clipId, trackIndex, clipLabel, left)) return;
            _look = (clipId, trackIndex, clipLabel, left);
            Element.CornerRadius = left
                ? new CornerRadius(AppTheme.Radius.XsSm, 0, 0, AppTheme.Radius.XsSm)
                : new CornerRadius(0, AppTheme.Radius.XsSm, AppTheme.Radius.XsSm, 0);
            Element.Tag = new EdgeTag(clipId, trackIndex, left);
            AutomationProperties.SetName(Element, left ? $"Trim start of {clipLabel}" : $"Trim end of {clipLabel}");
            ToolTipService.SetToolTip(Element, left ? "Drag to trim clip start" : "Drag to trim clip end");
        }

        public void SetGrip(double width, double height)
        {
            var show = width >= AppTheme.Spacing.Xs && height >= AppTheme.Spacing.LgXl;
            _grip.Show(show);
            if (!show) return;
            var minGrip = Math.Min(AppTheme.Spacing.Sm, Math.Max(AppTheme.Spacing.Xxs, height - AppTheme.Spacing.Xs));
            _grip.Size(AppTheme.BorderWidth.Thin, Math.Clamp(height * 0.36, minGrip, AppTheme.Spacing.LgXl));
        }
    }

    // ---- Ruler ----

    /// <summary>The ruler, lowest first: the In/Out span, ticks and timecodes, marker ranges, markers, In/Out handles.</summary>
    private sealed class RulerVisuals
    {
        private readonly Canvas _scale = new();
        private readonly Canvas _ranges = new() { IsHitTestVisible = false };
        private readonly Canvas _marks = new();
        private readonly List<(Retained<Rectangle> Tick, Brush? Fill)> _ticks = [];
        private readonly List<(Retained<TextBlock> Label, string Text)> _labels = [];
        private readonly List<(Retained<Rectangle> Bar, Brush? Fill)> _bars = [];
        private readonly List<MarkerVisual> _markers = [];
        private int _ticksUsed;
        private int _labelsUsed;
        private int _barsUsed;

        public RulerVisuals(UIElementCollection into)
        {
            into.Add(Band.Element);
            into.Add(BandTop.Element);
            into.Add(_scale);
            into.Add(_ranges);
            into.Add(_marks);
            // A hovered marker rises over its neighbours and over the In/Out handles, so they share one canvas.
            foreach (var part in In.Parts.Concat(Out.Parts)) _marks.Children.Add(part);
        }

        public Retained<Rectangle> Band { get; } = new(new Rectangle
        {
            Fill = new SolidColorBrush(Color.FromArgb(48, AppTheme.Accent.Brand.R, AppTheme.Accent.Brand.G, AppTheme.Accent.Brand.B)),
            IsHitTestVisible = false,
        });

        public Retained<Rectangle> BandTop { get; } = new(new Rectangle { Fill = AppTheme.Accent.ReadableBrush, IsHitTestVisible = false });

        public MarkHandleVisual In { get; } = new(isIn: true);

        public MarkHandleVisual Out { get; } = new(isIn: false);

        public void ShowSpan(bool shown)
        {
            Band.Show(shown);
            BandTop.Show(shown);
        }

        public void BeginScale() => _ticksUsed = _labelsUsed = 0;

        public void NextTick(Brush fill, double x, double y, double height)
        {
            if (_ticksUsed == _ticks.Count)
            {
                var added = new Rectangle();
                _ticks.Add((new(added), null));
                _scale.Children.Add(added);
            }
            var (tick, was) = _ticks[_ticksUsed];
            if (!ReferenceEquals(was, fill))
            {
                tick.Element.Fill = fill;
                _ticks[_ticksUsed] = (tick, fill);
            }
            tick.Size(1, height);
            tick.Place(x, y);
            tick.Show(true);
            _ticksUsed++;
        }

        public void NextLabel(string text, double x, double y)
        {
            if (_labelsUsed == _labels.Count)
            {
                var added = new TextBlock
                {
                    FontSize = AppTheme.FontSize.Xs,
                    Foreground = AppTheme.Text.TertiaryBrush,
                    FontFamily = AppTheme.FontFamily.Mono,
                };
                _labels.Add((new(added), ""));
                _scale.Children.Add(added);
            }
            var (label, was) = _labels[_labelsUsed];
            if (!string.Equals(was, text, StringComparison.Ordinal))
            {
                label.Element.Text = text;
                _labels[_labelsUsed] = (label, text);
            }
            label.Place(x, y);
            label.Show(true);
            _labelsUsed++;
        }

        public void EndScale()
        {
            for (var i = _ticksUsed; i < _ticks.Count; i++) _ticks[i].Tick.Show(false);
            for (var i = _labelsUsed; i < _labels.Count; i++) _labels[i].Label.Show(false);
        }

        public void BeginRanges() => _barsUsed = 0;

        public void NextRange(Brush fill, double x, double y, double width)
        {
            if (_barsUsed == _bars.Count)
            {
                var added = new Rectangle
                {
                    RadiusX = MarkerPalette.RangeBarHeightPx / 2,
                    RadiusY = MarkerPalette.RangeBarHeightPx / 2,
                    Opacity = AppTheme.Opacity.Strong,
                    IsHitTestVisible = false,
                };
                _bars.Add((new(added), null));
                _ranges.Children.Add(added);
            }
            var (bar, was) = _bars[_barsUsed];
            if (!ReferenceEquals(was, fill))
            {
                bar.Element.Fill = fill;
                _bars[_barsUsed] = (bar, fill);
            }
            bar.Size(width, MarkerPalette.RangeBarHeightPx);
            bar.Place(x, y);
            bar.Show(true);
            _barsUsed++;
        }

        public void EndRanges()
        {
            for (var i = _barsUsed; i < _bars.Count; i++) _bars[i].Bar.Show(false);
        }

        /// <summary>The visuals for these markers in draw order, reusing each marker's own where it has one.</summary>
        public List<MarkerVisual> ClaimMarkers(IEnumerable<string> ids, Func<MarkerVisual> create)
        {
            var byId = new Dictionary<string, MarkerVisual>(StringComparer.Ordinal);
            var free = new Stack<MarkerVisual>();
            foreach (var marker in _markers)
                if (marker.Words is not { } words || !byId.TryAdd(words.Id, marker)) free.Push(marker);
            var wanted = ids.Select(id => byId.Remove(id, out var kept) ? kept : null).ToList();
            foreach (var marker in byId.Values) free.Push(marker);
            for (var i = 0; i < wanted.Count; i++)
            {
                if (wanted[i] is not null) continue;
                var visual = free.TryPop(out var spare) ? spare : create();
                visual.SetHovered(false);
                wanted[i] = visual;
            }
            return wanted!;
        }

        public void SyncMarkers(List<MarkerVisual> wanted) => SyncOrder(_marks.Children, _markers, wanted);
    }

    /// <summary>What a marker's tooltip and accessible name are made of.</summary>
    private readonly record struct MarkerWords(
        string Id, int Frame, int? EndFrame, string? Name, string? Color, string? Note, string? Kind, double? Score, int Fps, bool DropFrame);

    /// <summary>
    /// A ruler marker: its stem, its diamond head and a generous transparent hit target (the head is 11 px wide
    /// and hard to click). They are siblings of every other marker's, so a hovered one can rise over its neighbours.
    /// </summary>
    private sealed class MarkerVisual : IRetainedParts
    {
        private readonly Polygon _head;
        private readonly Retained<Rectangle> _stem;
        private readonly CompositeTransform _headAt;
        private readonly double _stemTop;
        private Brush? _fill;
        private double _x = double.NaN;
        private bool _covered;
        private bool _hovered;

        public MarkerVisual(double headTop, double headMid, double rulerH)
        {
            const double half = MarkerPalette.HeadHalfPx;
            _stemTop = headTop + half * 2;
            _headAt = new CompositeTransform { CenterY = headMid };
            _head = new Polygon
            {
                Points = [new Point(0, headTop), new Point(half, headMid), new Point(0, _stemTop), new Point(-half, headMid)],
                Stroke = AppTheme.Background.RaisedBrush,
                StrokeThickness = AppTheme.BorderWidth.Thin,
                StrokeLineJoin = PenLineJoin.Round,
                RenderTransform = _headAt,
                IsHitTestVisible = false,
            };
            _stem = new(new Rectangle { Opacity = AppTheme.Opacity.High, IsHitTestVisible = false });
            _stem.Size(MarkerPalette.StemPx, Math.Max(0, rulerH - _stemTop - 1));
            Hit = new(new Rectangle { Fill = new SolidColorBrush(Colors.Transparent) });
            Hit.Size(MarkerPalette.HitPx, rulerH);
            Hit.Place(0, 0);
            Hit.Element.PointerEntered += (_, _) => SetHovered(true);
            Hit.Element.PointerExited += (_, _) => SetHovered(false);
            Parts = [_stem.Element, _head, Hit.Element];
        }

        public UIElement[] Parts { get; }
        public Retained<Rectangle> Hit { get; }
        public MarkerWords? Words { get; set; }

        public void Place(double x)
        {
            if (x == _x) return;
            _x = x;
            _headAt.TranslateX = x;
            _stem.Place(x - MarkerPalette.StemPx / 2, _stemTop);
            Hit.Place(x - MarkerPalette.HitPx / 2, 0);
        }

        public void SetFill(Brush fill)
        {
            if (ReferenceEquals(_fill, fill)) return;
            _head.Fill = _stem.Element.Fill = _fill = fill;
        }

        public void SetCovered(bool covered)
        {
            if (_covered == covered) return;
            _covered = covered;
            ShowHead();
        }

        public void SetHovered(bool hovered)
        {
            if (_hovered == hovered) return;
            _hovered = hovered;
            _headAt.ScaleX = _headAt.ScaleY = hovered ? MarkerPalette.HoverScale : 1;
            _head.Stroke = hovered ? AppTheme.Text.PrimaryBrush : AppTheme.Background.RaisedBrush;
            _stem.Element.Opacity = hovered ? AppTheme.Opacity.Opaque : AppTheme.Opacity.High;
            Canvas.SetZIndex(_stem.Element, hovered ? RulerMarkerHoverZIndex : 0);
            Canvas.SetZIndex(_head, hovered ? RulerMarkerHoverZIndex : 0);
            ShowHead();
        }

        private void ShowHead() => _head.Visibility = _covered && !_hovered ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The In or Out bracket on the ruler and the wider strip that drags it.</summary>
    private sealed class MarkHandleVisual
    {
        private const double StemWidth = 2;
        private const double SerifWidth = 7;
        private const double TopSerifHeight = 4;
        private const double BottomSerifHeight = 2;
        private const double HitWidth = 12;

        private readonly bool _isIn;
        private readonly Retained<Rectangle> _stem = Bar();
        private readonly Retained<Rectangle> _topSerif = Bar();
        private readonly Retained<Rectangle> _bottomSerif = Bar();
        private string? _timecode;

        public MarkHandleVisual(bool isIn)
        {
            _isIn = isIn;
            Hit = new(new Rectangle
            {
                Fill = new SolidColorBrush(Colors.Transparent),
                Tag = isIn ? MarkDragKind.In : MarkDragKind.Out,
            });
            Parts = [_stem.Element, _topSerif.Element, _bottomSerif.Element, Hit.Element];
            Show(false);
        }

        public UIElement[] Parts { get; }
        public Retained<Rectangle> Hit { get; }
        public bool Wired { get; set; }

        private static Retained<Rectangle> Bar() => new(new Rectangle { Fill = AppTheme.Accent.ReadableBrush, IsHitTestVisible = false });

        public void Show(bool shown)
        {
            _stem.Show(shown);
            _topSerif.Show(shown);
            _bottomSerif.Show(shown);
            Hit.Show(shown);
        }

        public void Place(double x, double rulerH)
        {
            var serifLeft = _isIn ? x : x - SerifWidth;
            _stem.Size(StemWidth, rulerH);
            _stem.Place(_isIn ? x : x - StemWidth, 0);
            _topSerif.Size(SerifWidth, TopSerifHeight);
            _topSerif.Place(serifLeft, 0);
            _bottomSerif.Size(SerifWidth, BottomSerifHeight);
            _bottomSerif.Place(serifLeft, Math.Max(0, rulerH - BottomSerifHeight - 1));
            Hit.Size(HitWidth, rulerH);
            Hit.Place(x - HitWidth / 2, 0);
        }

        public void Describe(string label, string timecode)
        {
            if (_timecode == timecode) return;
            _timecode = timecode;
            AutomationProperties.SetName(Hit.Element, $"{label} mark at {timecode}");
            ToolTipService.SetToolTip(Hit.Element, $"{label} · {timecode} (drag to adjust, right-click for mark options)");
        }
    }
}
