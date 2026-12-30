using Temno.Core.Export;
using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.Media.Audio;

/// <summary>
/// Mac: EditorViewModel.syncClips — audio-envelope alignment of target clips to a reference,
/// with source-timecode alignment.
/// </summary>
public sealed class ClipSyncEngine
{
    public const double DefaultSearchWindowSeconds = 30;
    public const double DefaultMinConfidence = 0.5;
    public const double MinOverlapSeconds = 3;
    public const double MinSpeed = 0.0001;

    public enum SyncMode
    {
        auto,
        audio,
        timecode,
    }

    public enum SyncMethod
    {
        audio,
        timecode,
    }

    public sealed class SyncHit
    {
        public required string ClipId { get; init; }
        public int OffsetFrames { get; init; }
        public double Confidence { get; init; }
        public required string Method { get; init; }
    }

    public sealed class SyncFailure
    {
        public required string ClipId { get; init; }
        public required string Reason { get; init; }
    }

    public sealed class SyncBatchReport
    {
        public List<SyncHit> Synced { get; } = [];
        public List<SyncFailure> Failures { get; } = [];
        public int ShiftedFrames { get; set; }
    }

    /// <summary>The moves a sync came to, and its report. Nothing is moved yet.</summary>
    public sealed class SyncPlan
    {
        internal SyncPlan(SyncBatchReport report, string referenceClipId, List<ClipMove> moves)
        {
            Report = report;
            ReferenceClipId = referenceClipId;
            Moves = moves;
        }

        public SyncBatchReport Report { get; }
        internal string ReferenceClipId { get; }
        internal IReadOnlyList<ClipMove> Moves { get; }
    }

    /// <summary>A clip as it was when the sync began: the file it plays and the part of it.</summary>
    internal sealed record ClipShot(string Id, string MediaRef, string? Path, int TrimStartFrame, int DurationFrames, double Speed)
    {
        public static ClipShot Of(Clip clip, string? path) =>
            new(clip.Id, clip.MediaRef, path, clip.TrimStartFrame, clip.DurationFrames, clip.Speed);

        /// <summary>
        /// What was measured for this clip still describes it only while it plays the same part of the same file.
        /// The file is compared as well as the media id: a relink keeps the id and changes the file.
        /// </summary>
        public bool StillIs(Clip clip, string? pathNow) =>
            clip.MediaRef == MediaRef
            && string.Equals(pathNow, Path, StringComparison.OrdinalIgnoreCase)
            && clip.TrimStartFrame == TrimStartFrame
            && clip.DurationFrames == DurationFrames
            && clip.Speed.Equals(Speed);
    }

    /// <summary>
    /// The clips one sync was asked to compare, read from the timeline in one go (<see cref="Read"/>). Nothing is
    /// decoded yet. <see cref="MeasureAsync"/> works from this alone, so it needs no access to the project.
    /// </summary>
    public sealed class SyncRequest
    {
        internal SyncRequest(string timelineId, double fps, string referenceClipId, List<string> targetClipIds,
            SyncMode mode, double searchWindowSeconds, double minConfidence)
        {
            TimelineId = timelineId;
            Fps = fps;
            ReferenceClipId = referenceClipId;
            TargetClipIds = targetClipIds;
            Mode = mode;
            SearchWindowSeconds = searchWindowSeconds;
            MinConfidence = minConfidence;
        }

        /// <summary>The timeline the clips were on.</summary>
        public string TimelineId { get; }
        internal double Fps { get; }
        internal string ReferenceClipId { get; }
        internal List<string> TargetClipIds { get; }
        internal SyncMode Mode { get; }
        internal double SearchWindowSeconds { get; }
        internal double MinConfidence { get; }
        internal ClipShot? Reference { get; set; }
        /// <summary>
        /// For each target: its place in the request, the clip that was asked for, and the clip to measure, which
        /// in audio mode is the one that carries the target's sound (its linked audio clip, or itself).
        /// </summary>
        internal List<(int Order, string TargetId, ClipShot Shot)> Targets { get; } = [];
        internal List<(int Order, SyncFailure Failure)> Failures { get; } = [];
    }

    /// <summary>What <see cref="MeasureAsync"/> found for a request: per clip, where it belongs against the reference, or why that could not be told.</summary>
    public sealed class SyncMeasurement
    {
        internal SyncMeasurement() { }

        /// <summary>Set when the reference itself could not be measured: every target fails with this reason.</summary>
        internal string? ReferenceFailure { get; set; }
        internal SourceTimecode? ReferenceTimecode { get; set; }
        /// <summary>Audio: how many timeline frames after the reference's start the clip belongs.</summary>
        internal List<(int Order, string TargetId, ClipShot Shot, double LagFrames, double Confidence)> Lags { get; } = [];
        internal List<(int Order, string TargetId, ClipShot Shot, SourceTimecode Timecode)> Timecodes { get; } = [];
        internal List<(int Order, SyncFailure Failure)> Failures { get; } = [];
    }

    private readonly IAudioSource _audioSource;
    private readonly Func<string, string?> _resolvePath;
    private readonly Func<string, CancellationToken, Task<SourceTimecode?>> _readTimecode;

    public ClipSyncEngine(
        Func<string, string?> resolvePath,
        IAudioSource? audioSource = null,
        Func<string, CancellationToken, Task<SourceTimecode?>>? readTimecode = null)
    {
        _resolvePath = resolvePath ?? throw new ArgumentNullException(nameof(resolvePath));
        _audioSource = audioSource ?? new FfmpegAudioSource();
        _readTimecode = readTimecode ?? ((path, ct) => FfmpegSourceTimecodeReader.ReadAsync(path, ct));
    }

    /// <summary>Mac: EditorViewModel.timecodeAlignedStart.</summary>
    public static int TimecodeAlignedStart(
        int refStartFrame,
        int refTrimStartFrame,
        double refSpeed,
        SourceTimecode refTimecode,
        int targetTrimStartFrame,
        SourceTimecode targetTimecode,
        double fps)
    {
        fps = Math.Max(1e-9, fps);
        var refClock = refTimecode.Seconds + refTrimStartFrame / fps;
        var targetClock = targetTimecode.Seconds + targetTrimStartFrame / fps;
        var lagFrames = (targetClock - refClock) * fps / Math.Max(refSpeed, MinSpeed);
        return (int)Math.Round(refStartFrame + lagFrames);
    }

    /// <summary>
    /// For a caller that awaits. The clips are read, and moved, under
    /// <see cref="ProjectHub.RunSerialized{T}(Func{T})"/>; the project gate is free while their audio is decoded
    /// and compared. A caller that blocks its thread runs the three steps itself: <see cref="Read"/>,
    /// <see cref="MeasureAsync"/>, then <see cref="Resolve"/> and <see cref="Apply"/>.
    /// </summary>
    public async Task<SyncBatchReport> SyncAsync(
        ProjectSession session,
        string referenceClipId,
        IReadOnlyList<string> targetClipIds,
        SyncMode mode = SyncMode.auto,
        double searchWindowSeconds = DefaultSearchWindowSeconds,
        double minConfidence = DefaultMinConfidence,
        CancellationToken cancellationToken = default)
    {
        // A caller that holds the gate and blocks until this is done could never be handed the moves: they are
        // made from the thread where the comparison ended, which would wait for that gate. Refused before any read.
        if (ProjectHub.HoldsGate)
            throw new InvalidOperationException(
                "Clips are compared with the project gate free. Start the sync from outside ProjectHub.RunSerialized.");
        var request = ProjectHub.RunSerialized(() => Read(session, referenceClipId, targetClipIds, mode, searchWindowSeconds, minConfidence));
        var measured = await MeasureAsync(request, cancellationToken).ConfigureAwait(false);
        return ProjectHub.RunSerialized(() => Apply(session, Resolve(session, request, measured)));
    }

    /// <summary>
    /// Reads from the active timeline what a sync needs: the reference and, for each target, the clip that carries
    /// its sound, each with the file and the part of it that it plays. The caller owns the session.
    /// </summary>
    public SyncRequest Read(
        ProjectSession session,
        string referenceClipId,
        IReadOnlyList<string> targetClipIds,
        SyncMode mode = SyncMode.auto,
        double searchWindowSeconds = DefaultSearchWindowSeconds,
        double minConfidence = DefaultMinConfidence)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(targetClipIds);

        var timeline = session.ActiveTimeline;
        var request = new SyncRequest(timeline.Id, timeline.Rate.FramesPerSecond, referenceClipId, targetClipIds.ToList(),
            mode, searchWindowSeconds, minConfidence);
        if (!TryFind(timeline, referenceClipId, out var refClip, out _) || refClip is null)
            return request;

        request.Reference = ClipShot.Of(refClip, _resolvePath(refClip.MediaRef));
        var refUnitKey = refClip.LinkGroupId ?? refClip.Id;
        var seenUnits = new HashSet<string>(StringComparer.Ordinal);
        var order = -1;
        foreach (var targetId in targetClipIds.Distinct(StringComparer.Ordinal))
        {
            if (targetId == referenceClipId) continue;
            order++;
            if (!TryFind(timeline, targetId, out var targetClip, out _) || targetClip is null)
            {
                request.Failures.Add((order, new SyncFailure { ClipId = targetId, Reason = "Clip not found." }));
                continue;
            }

            var unitKey = targetClip.LinkGroupId ?? targetClip.Id;
            if (unitKey == refUnitKey)
            {
                request.Failures.Add((order, new SyncFailure
                {
                    ClipId = targetId,
                    Reason = "Clip is linked to the reference — they already move together.",
                }));
                continue;
            }
            if (!seenUnits.Add(unitKey))
                continue;

            if (mode == SyncMode.timecode)
            {
                request.Targets.Add((order, targetId, ClipShot.Of(targetClip, _resolvePath(targetClip.MediaRef))));
                continue;
            }

            // Prefer audio clip in link group for correlation bearer.
            var bearer = ResolveAudioBearer(timeline, targetClip);
            if (bearer is null)
            {
                request.Failures.Add((order, new SyncFailure { ClipId = targetId, Reason = "Clip has no audio." }));
                continue;
            }
            request.Targets.Add((order, targetId, ClipShot.Of(bearer, _resolvePath(bearer.MediaRef))));
        }
        return request;
    }

    /// <summary>
    /// Decodes and compares the audio (or reads the source timecodes) of a request's clips. This is the slow
    /// part, and it touches no project state: run it with the project gate free.
    /// </summary>
    public async Task<SyncMeasurement> MeasureAsync(SyncRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var measured = new SyncMeasurement();
        if (request.Reference is not { } reference)
            return measured;

        if (request.Mode == SyncMode.timecode)
        {
            if (string.IsNullOrEmpty(reference.Path))
            {
                measured.ReferenceFailure = "Reference media has no readable path.";
                return measured;
            }

            var refTc = await _readTimecode(reference.Path, cancellationToken).ConfigureAwait(false);
            if (refTc is null)
            {
                measured.ReferenceFailure = "Reference has no source timecode; use mode audio or auto.";
                return measured;
            }
            measured.ReferenceTimecode = refTc;

            foreach (var (order, targetId, shot) in request.Targets)
            {
                if (string.IsNullOrEmpty(shot.Path))
                {
                    measured.Failures.Add((order, new SyncFailure { ClipId = shot.Id, Reason = "Media offline or unresolved." }));
                    continue;
                }

                var targetTc = await _readTimecode(shot.Path, cancellationToken).ConfigureAwait(false);
                if (targetTc is null)
                {
                    measured.Failures.Add((order, new SyncFailure
                    {
                        ClipId = shot.Id,
                        Reason = "Source timecode unavailable for this media.",
                    }));
                    continue;
                }
                measured.Timecodes.Add((order, targetId, shot, targetTc.Value));
            }
            return measured;
        }

        var fps = request.Fps;
        var hop = AudioEnvelopeExtractor.HopSeconds;
        var maxLag = Math.Max(1, (int)Math.Round(request.SearchWindowSeconds / hop));

        AudioEnvelope? refEnv;
        try
        {
            refEnv = await EnvelopeForClipAsync(reference, fps, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            measured.ReferenceFailure = "Reference clip has no audio: " + ex.Message;
            return measured;
        }

        if (refEnv.Samples.Length == 0)
        {
            measured.ReferenceFailure = "Reference clip has no audio.";
            return measured;
        }

        foreach (var (order, targetId, shot) in request.Targets)
        {
            AudioEnvelope tgtEnv;
            try
            {
                tgtEnv = await EnvelopeForClipAsync(shot, fps, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                measured.Failures.Add((order, new SyncFailure
                {
                    ClipId = shot.Id,
                    Reason = "Clip has no audio: " + ex.Message,
                }));
                continue;
            }

            if (tgtEnv.Samples.Length == 0)
            {
                measured.Failures.Add((order, new SyncFailure { ClipId = shot.Id, Reason = "Clip has no audio." }));
                continue;
            }

            // Prefer Mac 3s min-overlap, but shorten for brief clips so short dual-system still works.
            var minOverlap = Math.Max(
                AudioSyncCorrelator.MinOverlapHops,
                (int)Math.Round(MinOverlapSeconds / hop));
            var available = Math.Min(refEnv.Samples.Length, tgtEnv.Samples.Length);
            minOverlap = Math.Min(minOverlap, Math.Max(AudioSyncCorrelator.MinOverlapHops, available / 3));

            var corr = AudioSyncCorrelator.SeededCorrelate(
                refEnv.Samples,
                tgtEnv.Samples,
                seedHops: null,
                seedWindowHops: maxLag,
                maxLagHops: maxLag,
                minOverlapHops: minOverlap,
                minConfidence: request.MinConfidence);

            if (corr is null)
            {
                measured.Failures.Add((order, new SyncFailure
                {
                    ClipId = shot.Id,
                    Reason = "No confident alignment — clips may not overlap.",
                }));
                continue;
            }

            var lagFrames = corr.Value.LagHops * hop * fps / Math.Max(reference.Speed, MinSpeed);
            measured.Lags.Add((order, targetId, shot, lagFrames, corr.Value.Confidence));
        }
        return measured;
    }

    /// <summary>
    /// Turns what was measured into moves on the timeline as it is now. A clip, or the reference, that no longer
    /// plays the part of the file that was measured is not moved and is reported; one that was only moved is
    /// placed against where the reference is now. The caller owns the session.
    /// </summary>
    public SyncPlan Resolve(ProjectSession session, SyncRequest request, SyncMeasurement measured)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(measured);

        var report = new SyncBatchReport();
        var moves = new List<ClipMove>();
        SyncPlan Done() => new(report, request.ReferenceClipId, moves);
        void FailEveryTarget(string reason)
        {
            foreach (var id in request.TargetClipIds.Where(t => t != request.ReferenceClipId).Distinct())
                report.Failures.Add(new SyncFailure { ClipId = id, Reason = reason });
        }

        if (request.Reference is not { } referenceShot)
        {
            FailEveryTarget("Reference clip unavailable.");
            return Done();
        }
        if (measured.ReferenceFailure is { } referenceFailure)
        {
            FailEveryTarget(referenceFailure);
            return Done();
        }

        var timeline = session.ActiveTimeline;
        if (!string.Equals(timeline.Id, request.TimelineId, StringComparison.Ordinal))
        {
            FailEveryTarget("Another timeline was opened while the clips were being compared. Sync them again.");
            return Done();
        }
        // The parts of the files that were compared, and the lags between them, were counted in frames of the rate
        // the timeline had. At another rate the same frames are another time.
        var fps = timeline.Rate.FramesPerSecond;
        if (!fps.Equals(request.Fps))
        {
            FailEveryTarget("The timeline's frame rate changed while the clips were being compared. Sync them again.");
            return Done();
        }
        if (!TryFind(timeline, request.ReferenceClipId, out var refClip, out _) || refClip is null
            || !referenceShot.StillIs(refClip, _resolvePath(refClip.MediaRef)))
        {
            FailEveryTarget("The reference clip was changed or removed while the clips were being compared. Sync them again.");
            return Done();
        }

        var timecode = request.Mode == SyncMode.timecode;
        var failures = new List<(int Order, SyncFailure Failure)>(request.Failures);
        failures.AddRange(measured.Failures);
        var placements = new List<(string ClipId, int NewStart, double Confidence, int CurrentStart, int TrackIndex)>();

        void Place(int order, string targetId, ClipShot shot, double confidence, Func<Clip, int> newStart)
        {
            // The clip that was measured must still be the one that carries the sound of the clip that was asked
            // for: unlinked from it, or with the target gone, moving it would not sync that target.
            var found = TryFind(timeline, targetId, out var asked, out _) && asked is not null;
            // Linked to the reference during the wait, it already moves with it, as Read says of one linked before.
            // Asked first: once the two share a link, the clip that carries the target's sound may be the reference's.
            if (found && (asked!.LinkGroupId ?? asked.Id) == (refClip.LinkGroupId ?? refClip.Id))
            {
                failures.Add((order, new SyncFailure
                {
                    ClipId = targetId,
                    Reason = "Clip is linked to the reference — they already move together.",
                }));
                return;
            }
            var stillTheTargets = found
                && (timecode ? asked!.Id == shot.Id : ResolveAudioBearer(timeline, asked!)?.Id == shot.Id);
            if (!stillTheTargets
                || !TryFind(timeline, shot.Id, out var clip, out var track) || clip is null
                || !shot.StillIs(clip, _resolvePath(clip.MediaRef)))
            {
                failures.Add((order, new SyncFailure
                {
                    ClipId = shot.Id,
                    Reason = "Clip was changed or removed while the clips were being compared. Sync it again.",
                }));
                return;
            }
            placements.Add((clip.Id, newStart(clip), confidence, clip.StartFrame, track));
        }

        foreach (var (order, targetId, shot, lagFrames, confidence) in measured.Lags)
            Place(order, targetId, shot, confidence, _ => (int)Math.Round(refClip.StartFrame + lagFrames));
        foreach (var (order, targetId, shot, targetTimecode) in measured.Timecodes)
            Place(order, targetId, shot, 1.0, clip => TimecodeAlignedStart(
                refClip.StartFrame,
                refClip.TrimStartFrame,
                refClip.Speed,
                measured.ReferenceTimecode!.Value,
                clip.TrimStartFrame,
                targetTimecode,
                fps));

        // In the order the targets were asked for, whichever step found the failure.
        report.Failures.AddRange(failures.OrderBy(f => f.Order).Select(f => f.Failure));
        if (placements.Count == 0)
            return Done();

        // Desired absolute starts for each bearer (before global shift).
        var desired = new Dictionary<string, (int Track, int Start, double Confidence, int OriginalStart)>(
            StringComparer.Ordinal);
        foreach (var p in placements)
        {
            desired[p.ClipId] = (p.TrackIndex, p.NewStart, p.Confidence, p.CurrentStart);
            // Linked partners keep relative offset to bearer.
            if (!TryFind(timeline, p.ClipId, out var bearer, out _) || bearer is null) continue;
            var delta = p.NewStart - p.CurrentStart;
            foreach (var partner in LinkedPartners(timeline, bearer))
            {
                if (partner.Id == p.ClipId) continue;
                if (!TryFind(timeline, partner.Id, out var pc, out var pt) || pc is null) continue;
                desired[partner.Id] = (pt, pc.StartFrame + delta, p.Confidence, pc.StartFrame);
            }
        }

        var minStart = desired.Values.Min(v => v.Start);
        var shift = Math.Max(0, -minStart);
        report.ShiftedFrames = shift;

        if (shift > 0)
        {
            // Shift reference unit too so relative sync is preserved.
            foreach (var partner in LinkedPartners(timeline, refClip))
            {
                if (!TryFind(timeline, partner.Id, out var pc, out var pt) || pc is null) continue;
                desired[partner.Id] = (pt, pc.StartFrame + shift, 1.0, pc.StartFrame);
            }

            foreach (var key in desired.Keys.ToList())
            {
                var v = desired[key];
                desired[key] = (v.Track, v.Start + shift, v.Confidence, v.OriginalStart);
            }
        }

        moves.AddRange(desired
            .Where(kv =>
            {
                if (!TryFind(timeline, kv.Key, out var c, out _) || c is null) return false;
                return c.StartFrame != kv.Value.Start;
            })
            .Select(kv => new ClipMove(kv.Key, kv.Value.Track, kv.Value.Start)));

        foreach (var p in placements)
        {
            var finalStart = desired.TryGetValue(p.ClipId, out var d) ? d.Start : p.NewStart;
            report.Synced.Add(new SyncHit
            {
                ClipId = p.ClipId,
                OffsetFrames = finalStart - p.CurrentStart,
                Confidence = timecode ? 1 : Math.Round(p.Confidence, 3),
                Method = timecode ? nameof(SyncMethod.timecode) : nameof(SyncMethod.audio),
            });
        }

        return Done();
    }

    /// <summary>Moves the clips of a plan in one undoable edit. A refused move clears the hits and reports why.</summary>
    public static SyncBatchReport Apply(ProjectSession session, SyncPlan plan)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Moves.Count == 0) return plan.Report;
        var result = EditCommands.MoveClips(session, plan.Moves, overwrite: false);
        if (!result.Ok)
        {
            plan.Report.Failures.Add(new SyncFailure
            {
                ClipId = plan.ReferenceClipId,
                Reason = result.Error ?? "Move clips failed.",
            });
            plan.Report.Synced.Clear();
        }
        return plan.Report;
    }

    private async Task<AudioEnvelope> EnvelopeForClipAsync(ClipShot clip, double fps, CancellationToken ct)
    {
        var path = clip.Path
            ?? throw new InvalidOperationException("Media offline or unresolved.");
        var startSec = clip.TrimStartFrame / (double)fps;
        var durationSec = clip.DurationFrames * Math.Max(clip.Speed, MinSpeed) / fps;
        if (durationSec <= 0) durationSec = 0.1;
        return await AudioEnvelopeExtractor.ExtractFromFileAsync(
            path, startSec, durationSec, _audioSource, ct).ConfigureAwait(false);
    }

    private static Clip? ResolveAudioBearer(Timeline timeline, Clip target)
    {
        var unit = LinkedPartners(timeline, target);
        return unit.FirstOrDefault(c => c.MediaType == ClipType.audio)
            ?? unit.FirstOrDefault(c => c.MediaType == ClipType.video)
            ?? unit.FirstOrDefault();
    }

    private static List<Clip> LinkedPartners(Timeline timeline, Clip clip)
    {
        if (string.IsNullOrEmpty(clip.LinkGroupId))
            return [clip];
        return timeline.Tracks
            .SelectMany(t => t.Clips)
            .Where(c => c.LinkGroupId == clip.LinkGroupId)
            .ToList();
    }

    private static bool TryFind(Timeline timeline, string clipId, out Clip? clip, out int trackIndex)
    {
        clip = null;
        trackIndex = -1;
        var tracks = timeline.Tracks;
        for (var i = 0; i < tracks.Count; i++)
        {
            var c = tracks[i].Clips.FirstOrDefault(x => x.Id == clipId);
            if (c is null) continue;
            clip = c;
            trackIndex = i;
            return true;
        }
        return false;
    }
}
