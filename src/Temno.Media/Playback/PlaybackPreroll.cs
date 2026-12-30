using Temno.Core.IO;
using Temno.Core.Models;

namespace Temno.Media.Playback;

/// <summary>
/// One decode that playback will need soon: <see cref="SourceSeconds"/> of <see cref="MediaPath"/>,
/// first asked for at timeline frame <see cref="NeededAtFrame"/>.
/// </summary>
public readonly record struct PrerollTarget(string MediaPath, double SourceSeconds, int NeededAtFrame)
{
    public bool IsStill { get; init; }
}

/// <summary>
/// The decodes that playback is about to need and is not making yet: the first source
/// position of every video clip that becomes visible inside the lookahead window. The preview starts
/// a decoder at each one ahead of time, because a decoder started at the cut (probe, spawn, D3D11
/// init, seek) held the picture for 377–685 ms in the running app while audio played on.
///
/// The position is the one <see cref="TimelineFrameRenderer"/> will request, from the same
/// arithmetic: <see cref="TimelineFrameResolver.SourceSecondsAt"/> at the clip's start frame. A clip
/// entering through a transition is first decoded at the transition's start, still at its own start
/// frame (the renderer clamps), so that is when it is needed. Clips are taken with the resolver's
/// own visibility rules: hidden tracks and clips that start inside their predecessor never show.
/// With a timeline lookup, include child cuts and still images. Stills are warmed separately
/// from video pipes. Resolve every path through the same session access check as demand reads.
/// </summary>
public static class PlaybackPreroll
{
    /// <summary>
    /// How far ahead to start. More than twice the worst cold start measured, so a start that runs
    /// slow under decode load still lands before its cut.
    /// </summary>
    public const double LeadSeconds = 1.5;

    public static int LeadFrames(double fps) => (int)Math.Ceiling(LeadSeconds * Math.Max(1, fps));

    /// <summary>
    /// Targets needed after <paramref name="frame"/> and no later than
    /// <paramref name="frame"/> + <paramref name="lookaheadFrames"/>, soonest first.
    /// </summary>
    public static IReadOnlyList<PrerollTarget> Plan(
        Timeline timeline, int frame, int lookaheadFrames, MediaResolver? mediaResolver,
        Func<string, Timeline?>? timelineLookup = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        if (timeline.Fps <= 0 || lookaheadFrames <= 0 || frame == int.MaxValue || mediaResolver is null)
            return [];

        var targets = new List<PrerollTarget>();
        var last = (int)Math.Min(int.MaxValue, (long)frame + lookaheadFrames);
        Collect(timeline, frame + 1, last, entering: false, static f => f, 0);
        targets.Sort(static (a, b) => a.NeededAtFrame.CompareTo(b.NeededAtFrame));
        return targets;

        // All root-frame bounds are inclusive. Matching nested round-to-even and source
        // handles at each level avoids off-by-one starts for trimmed or retimed carriers.
        void Collect(Timeline current, int first, int through, bool entering, Func<int, int> localFrame, int depth)
        {
            var start = localFrame(first);
            var lastLocal = localFrame(through);
            var previousLocal = entering || depth == 0 ? first - 1 : localFrame(first - 1);
            Dictionary<string, int>? starts = null, ends = null;
            foreach (var cut in current.ResolveTransitions(audio: false))
            {
                if (!cut.ClipA.Enabled || !cut.ClipB.Enabled) continue;
                (starts ??= new(StringComparer.Ordinal)).TryAdd(cut.ClipB.Id, cut.StartFrame);
                (ends ??= new(StringComparer.Ordinal)).TryAdd(cut.ClipA.Id, cut.EndFrame);
            }
            var rate = current.Rate;
            foreach (var track in current.Tracks)
            {
                if (track.Type == ClipType.audio || track.Hidden) continue;
                Clip? previous = null;
                foreach (var clip in track.Clips.OrderBy(c => c.StartFrame))
                {
                    if (!clip.Enabled || previous is not null && clip.StartFrame < previous.EndFrame) continue;
                    var before = previous;
                    previous = clip;
                    if (clip.DurationFrames <= 0 || clip.IsAdjustmentLayer) continue;
                    var needed = starts?.GetValueOrDefault(clip.Id, clip.StartFrame) ?? clip.StartFrame;
                    if (needed > lastLocal) continue;
                    var until = ends?.GetValueOrDefault(clip.Id, clip.EndFrame) ?? clip.EndFrame;
                    if (until <= start) continue;
                    var enters = entering || needed > previousLocal;
                    if (!enters && clip.MediaType != ClipType.sequence) continue;
                    var at = depth == 0 ? Math.Max(first, needed) : FirstAtOrAfter(needed, first, through, localFrame);
                    var local = localFrame(at);
                    if (local >= until) continue;
                    if (clip.MediaType == ClipType.sequence)
                    {
                        if (depth >= TimelineFrameRenderer.MaxSequenceNestingDepth || !double.IsFinite(clip.Speed)
                            || clip.Speed <= 0 || timelineLookup?.Invoke(clip.MediaRef) is not { } child)
                            continue;
                        var end = through;
                        if (lastLocal >= until)
                            end = FirstAtOrAfter(until, at, through, localFrame) - 1;
                        var childRate = child.Rate;
                        Collect(child, at, end, enters, root =>
                        {
                            var edge = Math.Clamp(localFrame(root), clip.StartFrame, clip.EndFrame - 1);
                            var seconds = TimelineFrameResolver.SourceSecondsAt(clip, edge, rate);
                            return Math.Max(0, (int)Math.Round(childRate.FramesForSeconds(seconds)));
                        }, depth + 1);
                        continue;
                    }
                    var still = clip.MediaType == ClipType.image && timelineLookup is not null;
                    if (!still && clip.MediaType != ClipType.video) continue;
                    var clamped = Math.Clamp(local, clip.StartFrame, clip.EndFrame - 1);
                    var source = still ? 0 : TimelineFrameResolver.SourceSecondsAt(clip, clamped, rate);
                    if (!entering && !still && needed == clip.StartFrame && clamped == clip.StartFrame
                        && ContinuesSource(before, clip, source, rate)) continue;
                    if (mediaResolver.ResolvePath(clip.MediaRef) is not { Length: > 0 } path) continue;
                    targets.Add(new PrerollTarget(path, source, at) { IsStill = still });
                }
            }
        }
    }

    private static int FirstAtOrAfter(int local, int first, int last, Func<int, int> localFrame)
    {
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (localFrame(middle) < local) first = middle + 1;
            else last = middle;
        }
        return first;
    }

    /// <summary>
    /// A split with nothing removed: the clip before it plays the same media, at the same speed,
    /// and ends exactly where this one starts in the source. The decoder playing that clip reads
    /// straight on into this one, so starting a second one would only cost a process.
    /// </summary>
    private static bool ContinuesSource(Clip? before, Clip clip, double startSeconds, FrameRate fps)
        => before is not null
           && before.EndFrame == clip.StartFrame
           && before.MediaType == ClipType.video
           && string.Equals(before.MediaRef, clip.MediaRef, StringComparison.Ordinal)
           && before.Speed.Equals(clip.Speed)
           && Math.Abs(TimelineFrameResolver.SourceSecondsAt(before, clip.StartFrame, fps) - startSeconds) < fps.SecondsForFrames(0.5);
}
