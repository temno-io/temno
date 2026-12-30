using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Audio;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Temno.Media.Cache;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Colors = Microsoft.UI.Colors;

namespace Temno.App.Controls;

public sealed partial class TimelineControl : UserControl
{
    private enum WaveformStatus { Active, NoAudio, Error, Offline }

    private sealed class WaveformEntry(WaveformFileIdentity source)
    {
        public WaveformFileIdentity Source { get; } = source;
        public DateTime LastCheckedUtc { get; set; } = DateTime.UtcNow;
        public WaveformStatus Status { get; set; } = source == WaveformFileIdentity.Missing
            ? WaveformStatus.Offline : WaveformStatus.Active;
        public string Detail { get; set; } = "";
        public Dictionary<long, (WaveformEnvelope Envelope, long Revision)> Tiles { get; } = [];
        public WaveformEnvelope? Lookup(long index) => Tiles.GetValueOrDefault(index).Envelope;

        public long RevisionFor(WaveformTileSpan span)
        {
            // A new tile for another cut of this recording doesn't invalidate this geometry.
            long revision = 0;
            foreach (var (index, tile) in Tiles)
                if (index >= span.First && index <= span.Last)
                    revision = Math.Max(revision, tile.Revision);
            return revision;
        }
    }

    private readonly List<(double X, double Y)> _waveformOutline = [];

    private double RasterScale()
        => XamlRoot?.RasterizationScale is double scale && double.IsFinite(scale) && scale > 0 ? scale : 1.0;

    private (bool Bars, bool Note) DrawClipWaveform(
        ClipVisual visual, Clip clip, double fps, double cx, double cw, double vx, double cy, double vw, double ch, double opacity, bool firstAudio)
    {
        if (vw < 4) return (false, false);
        var entry = GetWaveformEntry(clip.MediaRef);
        var drawn = false;
        if (entry.Status == WaveformStatus.Active)
        {
            var visible = WaveformBars.Covering(cw, vx - cx, vx + vw - cx, AppTheme.Waveform.BarPitch, 0);
            if (WaveformSampler.VisibleTiles(clip, fps, _pixelsPerFrame, visible) is not { } span)
                return (false, false);
            _waveformViews[clip.Id] = (entry, span, clip.MediaRef, firstAudio);
            var revision = entry.RevisionFor(span);
            if (revision != 0)
            {
                var rasterScale = RasterScale();
                var wave = visual.ShowWave();
                var key = new WaveformKey(
                    revision, clip.TrimStartFrame, clip.DurationFrames, clip.Speed, fps, _pixelsPerFrame, ch, rasterScale);
                if (wave.Key != key || !wave.Bars.Covers(cw, vx - cx, vx + vw - cx))
                {
                    var bars = _isZooming || IsLiveTrim ? visible :
                        WaveformBars.Covering(cw, vx - cx, vx + vw - cx, AppTheme.Waveform.BarPitch);
                    var peaks = WaveformSampler.SampleTiledBars(clip, fps, entry.Lookup, _pixelsPerFrame, bars);
                    bars.TraceOutline(
                        peaks, ch, Math.Max(1, ch / 2 - AppTheme.Spacing.Xs), AppTheme.Waveform.StrokeWidth, rasterScale, _waveformOutline);
                    wave.SetOutline(key, bars, _waveformOutline);
                    wave.PartialPeaks = Array.Exists(peaks, float.IsNaN) ? peaks : null;
                }

                // Keep the loading note within the largest pending interval so it can't cover ready peaks.
                var gap = WaveformSampler.LargestPendingRun(wave.PartialPeaks, wave.Bars, visible);
                if (gap.Count < visible.Count)
                {
                    var clipLeft = Math.Floor(LocalX(cx) * rasterScale + 0.5) / rasterScale;
                    wave.MoveBars(clipLeft + wave.Bars.Origin(rasterScale), cy);
                    wave.MoveCentre(LocalX(vx), LocalX(vx + vw), cy + ch / 2);
                    wave.Fade(opacity);
                    drawn = true;
                    if (gap.Count == 0) return (true, false);
                    var right = Math.Min(vx + vw, cx + gap.End);
                    vx = Math.Max(vx, cx + gap.Start);
                    vw = right - vx;
                }
            }
        }

        if (vw < WaveformStateMinWidth) return (drawn, false);
        DrawWaveformNote(visual, vx, cy, vw, ch, opacity, entry);
        return (drawn, true);
    }

    private WaveformEntry GetWaveformEntry(string mediaRef)
    {
        var now = DateTime.UtcNow;
        if (_waveformCache.TryGetValue(mediaRef, out var existing) && now - existing.LastCheckedUtc < WaveformRevalidateInterval)
            return existing;

        var path = _session?.Resolver.ResolvePath(mediaRef);
        var source = path is null ? WaveformFileIdentity.Missing : WaveformFileIdentity.Capture(path);
        if (existing is not null && existing.Source == source)
        {
            existing.LastCheckedUtc = now;
            return existing;
        }

        // Two manifest entries can refer to the same recording.
        var shared = source == WaveformFileIdentity.Missing ? null :
            _waveformCache.Values.FirstOrDefault(e => e.Source == source);
        return _waveformCache[mediaRef] = shared ?? new WaveformEntry(source);
    }

    /// <summary>Honest loading / offline / no-audio / error text; token type, colour and spacing only.</summary>
    private void DrawWaveformNote(
        ClipVisual visual, double vx, double cy, double vw, double ch, double opacity, WaveformEntry? entry)
    {
        var (text, brush) = entry?.Status switch
        {
            WaveformStatus.NoAudio => ("No audio", AppTheme.Text.MutedBrush),
            WaveformStatus.Error => ("Waveform unavailable", AppTheme.Text.TertiaryBrush),
            WaveformStatus.Offline => ("Media offline", AppTheme.Text.MutedBrush),
            _ => ("Loading waveform\u2026", AppTheme.Text.TertiaryBrush),
        };
        var tip = entry?.Status is WaveformStatus.Error or WaveformStatus.Offline
            && !string.IsNullOrEmpty(entry.Detail)
            ? entry.Detail
            : text;
        var note = visual.ShowWaveNote();
        note.SetNote(text, brush, tip);
        note.LimitWidth(Math.Max(2, vw - AppTheme.Spacing.MdLg));
        note.Place(LocalX(vx) + AppTheme.Spacing.Sm, cy + ch / 2 - AppTheme.Spacing.SmMd);
        note.Fade(opacity);
    }

    /// <summary>Clears cached waveforms and filmstrip cells for relinked media refs so timeline visuals refresh immediately.</summary>
    public void InvalidateMediaCaches(IEnumerable<string> mediaRefs)
    {
        var ids = new HashSet<string>(mediaRefs.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
        if (ids.Count == 0) return;

        foreach (var id in ids) _waveformCache.Remove(id);
        foreach (var (key, view) in _waveformViews)
            if (ids.Contains(view.MediaRef)) _waveformViews.Remove(key);
        SettleWaveformViews();
        RequestVisualRedraw();

        foreach (var key in _stripCache.Keys.Where(k => ids.Contains(k.MediaRef)).ToList())
            _stripCache.Remove(key);
        foreach (var key in _stripRequested.Where(k => ids.Contains(k.MediaRef)).ToList())
            _stripRequested.Remove(key);
    }

    private void CancelWaveformRequests()
    {
        _waveformViews.Clear();
        foreach (var cts in _waveformInflight.Values)
            cts.Cancel();
        _waveformInflight.Clear();
        foreach (var entry in _waveformCache.Values)
            entry.Tiles.Clear();
    }

    private bool NeedsWaveformTile(WaveformEntry entry, long index)
    {
        foreach (var view in _waveformViews.Values)
            if (view.Entry == entry && index >= view.Span.First && index <= view.Span.Last) return true;
        return false;
    }

    private void SettleWaveformViews()
    {
        // Retain peaks only for the current viewport. Nearby views can page them back from disk.
        foreach (var (key, cts) in _waveformInflight)
        {
            if (NeedsWaveformTile(key.Entry, key.Index)) continue;
            _waveformInflight.Remove(key);
            cts.Cancel();
        }
        foreach (var entry in _waveformCache.Values)
        {
            if (entry.Tiles.Count == 0) continue;
            foreach (var index in entry.Tiles.Keys)
                if (!NeedsWaveformTile(entry, index))
                    entry.Tiles.Remove(index);
        }
        ScheduleWaveformTiles();
    }

    private void ScheduleWaveformTiles()
    {
        // Re-evaluate against the live playhead after each completion. Don't queue a recording's
        // worth of work ahead of the user's next seek, even when zoomed out to the entire clip.
        while (_waveformInflight.Count < WaveformTileCache.WorkerCount)
        {
            var best = double.PositiveInfinity;
            var bestIsFirstAudio = false;
            WaveformEntry? next = null;
            long tile = 0;
            foreach (var (entry, span, _, firstAudio) in _waveformViews.Values)
            {
                if (entry.Status != WaveformStatus.Active || (bestIsFirstAudio && !firstAudio)) continue;
                var nearest = span.Nearest(_playheadFrame);
                Find(nearest, 1);
                Find(nearest - 1, -1);

                void Find(long first, int step)
                {
                    for (var i = first; i >= span.First && i <= span.Last; i += step)
                    {
                        var distance = span.Distance(i, _playheadFrame);
                        if (firstAudio == bestIsFirstAudio && distance >= best) break;
                        if (entry.Tiles.ContainsKey(i) || _waveformInflight.ContainsKey((entry, i))) continue;
                        (best, next, tile, bestIsFirstAudio) = (distance, entry, i, firstAudio);
                        break;
                    }
                }
            }
            if (next is null) return;
            var cts = new CancellationTokenSource();
            _waveformInflight.Add((next, tile), cts);
            _ = GenerateWaveformAsync(next, tile, _waveformGeneration, cts);
        }
    }

    private async Task GenerateWaveformAsync(WaveformEntry entry, long index, long generation, CancellationTokenSource cts)
    {
        bool Current() => generation == _waveformGeneration && !cts.IsCancellationRequested
            && _waveformInflight.GetValueOrDefault((entry, index)) == cts;

        try
        {
            var envelope = await WaveformTileCache.Shared.ReadAsync(entry.Source, index, cts.Token).ConfigureAwait(true);
            if (!Current()) return;
            entry.Tiles[index] = (envelope, ++_waveformRevision);
            entry.LastCheckedUtc = DateTime.MinValue;
            RequestVisualRedraw();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            entry.LastCheckedUtc = DateTime.MinValue;
            entry.Status = ex is InvalidOperationException && ex.Message.Contains("does not contain an audio stream", StringComparison.Ordinal)
                ? WaveformStatus.NoAudio : WaveformStatus.Error;
            entry.Detail = ex.Message;
            RequestVisualRedraw();
        }
        finally
        {
            var current = Current();
            if (current) _waveformInflight.Remove((entry, index));
            cts.Dispose();
            if (current) ScheduleWaveformTiles();
        }
    }

    private void CancelStripRequests()
    {
        _stripGeneration++;
        var previous = _stripCts;
        _stripCts = new CancellationTokenSource();
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async void GenerateStripCellAsync(string mediaRef, string path, double seconds)
    {
        var generation = _stripGeneration;
        var token = _stripCts.Token;
        var key = (mediaRef, seconds);
        // Count filmstrip extractions inside the playback trace window (see DrawLanes).
        PreviewHostControl.PlaybackTrace("strip", (int)seconds);
        // GetOrCreateAsync starts ffmpeg before its first await. Hop off the UI thread
        // first, or that start blocks the frame that asked for the cell. Temno.Media stays as it is.
        Interlocked.Increment(ref _stripInflight);
        var canceled = false;
        try
        {
            // Jobs can wait behind hundreds of cells queued before Play. Check
            // again when a slot opens, on the thread that owns the bitmap cache.
            await _stripGate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                token.ThrowIfCancellationRequested();
                if (_isPlaying && _stripCache.Keys.Any(k => k.MediaRef == mediaRef))
                {
                    // The nearest cached picture keeps the strip populated.
                    // The normal pause redraw will request the exact sample.
                    _preferCachedStrip = true;
                    _stripRequested.Remove(key);
                    canceled = true;
                    return;
                }
                var pixels = await Task.Run(async () =>
                {
                    token.ThrowIfCancellationRequested();
                    var spT0 = System.Diagnostics.Stopwatch.GetTimestamp(); // Trim probe (TEMNO_TIMELINE_TRACE)
                    var thumbTask = _thumbnailCache.GetOrCreateAsync(path, seconds, 80, token);
                    TimelineTrace.Mark("sp", System.Diagnostics.Stopwatch.GetTimestamp() - spT0, Environment.CurrentManagedThreadId);
                    var thumbPath = await thumbTask.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return await DecodeStripCellAsync(thumbPath).ConfigureAwait(false);
                }, token).ConfigureAwait(true);

                if (generation != _stripGeneration || token.IsCancellationRequested)
                {
                    canceled = true;
                    return;
                }

                TimelineTrace.Mark("sd", (long)Math.Round(seconds * 1000));
                if (pixels is not null && _session?.Resolver.ResolvePath(mediaRef) == path)
                    _stripCache[key] = ToStripBitmap(pixels);
            }
            finally { _stripGate.Release(); }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch
        {
            // Undecodable media or a source that went offline keeps the flat colour. The request is
            // deliberately not retried here: a failing extraction retried on every redraw would spawn
            // ffmpeg per frame of scroll.
        }
        finally
        {
            Interlocked.Decrement(ref _stripInflight);
            if (!canceled && generation == _stripGeneration)
                RequestVisualRedraw();
        }
    }

    private sealed record StripPixels(byte[] Bgra, int Width, int Height);

    /// <summary>
    /// Decodes a strip cell off the UI thread. A <see cref="BitmapImage"/> decodes lazily on
    /// the render thread, so a cell drawn before its decode was ready showed the empty lane for a
    /// frame: at 200% a trim blanked the strip for single frames, and so did exact cells landing
    /// after release. Pixels already in memory draw on the frame the cell is added.
    /// </summary>
    /// <remarks>
    /// The full thumbnail is kept, and the GPU scales it to the cell. Decoding to the cell's height
    /// matched BitmapImage's 100% rendering no better than 1-pixel edges on hard colour bars, and a
    /// track made taller later would have drawn those cells upscaled.
    /// </remarks>
    private static async Task<StripPixels?> DecodeStripCellAsync(string thumbPath)
    {
        if (!File.Exists(thumbPath)) return null;
        var file = await StorageFile.GetFileFromPathAsync(thumbPath);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        return new StripPixels(data.DetachPixelData(), (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
    }

    private static WriteableBitmap ToStripBitmap(StripPixels pixels)
    {
        var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(pixels.Bgra, 0, Math.Min(pixels.Bgra.Length, (int)bitmap.PixelBuffer.Capacity));
        bitmap.Invalidate();
        return bitmap;
    }

    private void RequestViewportRedraw()
    {
        if (_rebuilding || _session is null) return;
        if (_viewportTimer is null)
        {
            _viewportTimer = DispatcherQueue.CreateTimer();
            _viewportTimer.Interval = TimeSpan.FromMilliseconds(16);
            _viewportTimer.IsRepeating = false;
            _viewportTimer.Tick += ViewportTimer_Tick;
        }
        // Throttle rather than debounce: calling Start() on a running timer resets the 16 ms
        // window and starves ruler/lane redraws throughout continuous auto-scroll or scrollbar panning.
        if (!_viewportTimer.IsRunning)
            _viewportTimer.Start();
    }

    private void ViewportTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_session?.ActiveTimeline is not { } timeline) return;
        var headerHeightChanged = SyncViewportSurfaces(Math.Max(120, BodyContent.Height));
        TimelineTrace.Mark("vp"); // Trim probe (TEMNO_TIMELINE_TRACE)
        DrawLanes(timeline);
        UpdatePlayheadVisual();
        if (!_isZooming)
            PersistViewState();
        if (headerHeightChanged)
            ScheduleHeaderVerticalSync();
    }

    private void RequestVisualRedraw()
    {
        // A stream of tile completions must not restart the timer and starve the first peaks.
        if (_redrawTimer?.IsRunning == true) return;
        _redrawTimer ??= DispatcherQueue.CreateTimer();
        _redrawTimer.Interval = TimeSpan.FromMilliseconds(120);
        _redrawTimer.IsRepeating = false;
        _redrawTimer.Tick -= RedrawTimer_Tick;
        _redrawTimer.Tick += RedrawTimer_Tick;
        _redrawTimer.Start();
    }

    private void RedrawTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        TimelineTrace.Mark("rt"); // Trim probe (TEMNO_TIMELINE_TRACE)
        if (IsLiveTrim)
        {
            RedrawTrimTracks();
            return;
        }
        Rebuild();
    }
}
