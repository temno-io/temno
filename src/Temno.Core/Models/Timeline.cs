using System.Text.Json;
using System.Text.Json.Serialization;
using Temno.Core.Editing;

namespace Temno.Core.Models;

/// <summary>Mac: Models/Timeline.swift</summary>
public sealed class Timeline
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = NewId();

    [JsonPropertyName("name")]
    public string Name { get; set; } = "Timeline 1";

    [JsonInclude, JsonPropertyName("fps")]
    public int StoredFps { get; private set; } = 30;

    [JsonIgnore]
    public int Fps
    {
        get => StoredFps;
        set
        {
            StoredFps = value;
            FpsNumerator = FpsDenominator = null;
            DropFrame = null;
        }
    }

    [JsonPropertyName("fpsNumerator"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FpsNumerator { get; set; }

    [JsonPropertyName("fpsDenominator"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FpsDenominator { get; set; }

    [JsonPropertyName("dropFrame"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DropFrame { get; set; }

    [JsonIgnore]
    public FrameRate Rate
    {
        get => FrameRate.FromStored(Fps, FpsNumerator, FpsDenominator);
        set
        {
            if (!FrameRate.TryProjectRate(value.Numerator, value.Denominator, out _))
                throw new ArgumentOutOfRangeException(nameof(value), "Unsupported project frame rate.");
            StoredFps = value.Nominal;
            FpsNumerator = value.Denominator == 1 ? null : value.Numerator;
            FpsDenominator = value.Denominator == 1 ? null : value.Denominator;
            if (!value.SupportsDropFrame) DropFrame = null;
        }
    }

    [JsonIgnore]
    public bool UsesDropFrame => Rate.SupportsDropFrame && DropFrame != false;

    [JsonPropertyName("width")]
    public int Width { get; set; } = 1920;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 1080;

    [JsonPropertyName("settingsConfigured")]
    public bool SettingsConfigured { get; set; }

    [JsonPropertyName("folderId")]
    public string? FolderId { get; set; }

    [JsonPropertyName("tracks")]
    public List<Track> Tracks { get; set; } = [];

    [JsonPropertyName("markers")]
    public List<Marker> Markers { get; set; } = [];

    [JsonPropertyName("transitions")]
    public List<Transition> Transitions { get; set; } = [];

    /// <summary>Optional timeline In mark (inclusive frame). Omitted from JSON when unset.</summary>
    [JsonPropertyName("inFrame"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InFrame { get; set; }

    /// <summary>Optional timeline Out mark (exclusive frame). Omitted from JSON when unset.</summary>
    [JsonPropertyName("outFrame"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OutFrame { get; set; }

    [JsonIgnore]
    public bool HasMarks => InFrame.HasValue || OutFrame.HasValue;

    [JsonIgnore]
    public int TotalFrames
    {
        get
        {
            var max = 0;
            foreach (var t in Tracks)
                max = Math.Max(max, t.EndFrame);
            return max;
        }
    }

    public (int TrackIndex, Clip ClipA, Clip ClipB)? AdjacentVideoClipPair(string clipIdA, string clipIdB)
        => AdjacentClipPair(clipIdA, clipIdB) is { ClipA.MediaType: not ClipType.audio } pair ? pair : null;

    public (int TrackIndex, Clip ClipA, Clip ClipB)? AdjacentClipPair(string clipIdA, string clipIdB)
    {
        for (int trackIndex = 0; trackIndex < Tracks.Count; trackIndex++)
        {
            var track = Tracks[trackIndex];
            var clipA = track.Clips.FirstOrDefault(c => c.Id == clipIdA);
            var clipB = track.Clips.FirstOrDefault(c => c.Id == clipIdB);
            if (clipA is not null && clipB is not null && clipA.DurationFrames > 0 && clipB.DurationFrames > 0
                && clipB.StartFrame == clipA.EndFrame
                && TransitionBlocks.SupportsCut(track.Type, clipA, clipB))
                return (trackIndex, clipA, clipB);
        }
        return null;
    }

    [JsonIgnore]
    public List<ResolvedTransition> ResolvedTransitions => ResolveTransitions(audio: null);

    public List<ResolvedTransition> ResolveTransitions(bool? audio)
    {
        var list = new List<ResolvedTransition>();
        foreach (var t in Transitions)
        {
            var isAudio = TransitionBlocks.IsAudio(t.Type);
            if (audio.HasValue && audio.Value != isAudio) continue;
            if (AdjacentClipPair(t.ClipIdA, t.ClipIdB) is not { } pair
                || !TransitionBlocks.SupportsType(pair.ClipA.MediaType, t.Type)) continue;
            var frames = Math.Max(1, Math.Min(t.DurationFrames, Math.Min(pair.ClipA.DurationFrames, pair.ClipB.DurationFrames)));
            if (isAudio)
            {
                frames = Math.Min(frames, TransitionBlocks.AudioHandleLimit(pair.ClipA, pair.ClipB, pair.ClipA.TrimEndFrame));
                if (frames < TransitionBlocks.MinCutFrames) continue;
            }
            list.Add(new ResolvedTransition(t, pair.TrackIndex, pair.ClipA, pair.ClipB, frames));
        }
        return list;
    }

    public static string NewId() => Guid.NewGuid().ToString().ToUpperInvariant();
}

public sealed class Track
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Timeline.NewId();

    [JsonPropertyName("type")]
    public ClipType Type { get; set; } = ClipType.video;

    [JsonPropertyName("muted")]
    public bool Muted { get; set; }

    [JsonPropertyName("hidden")]
    public bool Hidden { get; set; }

    [JsonPropertyName("syncLocked")]
    public bool SyncLocked { get; set; } = true;

    [JsonPropertyName("locked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Locked { get; set; }

    [JsonPropertyName("clips")]
    public List<Clip> Clips { get; set; } = [];

    /// <summary>
    /// On-disk and in-memory track row height in pixels. Clamped to the Mac-compatible
    /// 32–200 range (see <see cref="Editing.TimelineGeometry.MinTrackHeight"/> /
    /// <see cref="Editing.TimelineGeometry.MaxTrackHeight"/>) so decode matches Mac
    /// <c>Track.init(from:)</c> behaviour.
    /// </summary>
    [JsonPropertyName("displayHeight")]
    public double DisplayHeight
    {
        get => _displayHeight;
        set => _displayHeight = Editing.TimelineGeometry.ClampTrackHeight(value);
    }

    private double _displayHeight = Editing.TimelineGeometry.DefaultTrackHeight;

    [JsonIgnore]
    public int EndFrame
    {
        get
        {
            var max = 0;
            foreach (var c in Clips)
                max = Math.Max(max, c.EndFrame);
            return max;
        }
    }
}

public sealed class Clip
{
    // Reserved still reference. Both clip type fields stay readable by older editors.
    public const string AdjustmentMediaRef = "temno:adjustment";
    internal const string AdjustmentAssetPrefix = "temno-adjustment-";

    public static bool IsAdjustmentReference(string? id)
        => id == AdjustmentMediaRef || (id is not null && id.StartsWith(AdjustmentAssetPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(id.AsSpan(AdjustmentAssetPrefix.Length), "D", out _));

    [JsonIgnore]
    public bool IsAdjustmentLayer => MediaType == ClipType.image && IsAdjustmentReference(MediaRef);

    public const string DenoiseEffectType = "audio.denoise";
    public const double DefaultDenoiseAmount = 0.6;

    [JsonPropertyName("id")]
    public string Id { get; set; } = Timeline.NewId();

    [JsonPropertyName("mediaRef")]
    public string MediaRef { get; set; } = "";

    [JsonPropertyName("mediaType")]
    public ClipType MediaType { get; set; } = ClipType.video;

    [JsonPropertyName("sourceClipType")]
    public ClipType SourceClipType { get; set; } = ClipType.video;

    [JsonPropertyName("startFrame")]
    public int StartFrame { get; set; }

    [JsonPropertyName("durationFrames")]
    public int DurationFrames { get; set; }

    [JsonPropertyName("trimStartFrame")]
    public int TrimStartFrame { get; set; }

    [JsonPropertyName("trimEndFrame")]
    public int TrimEndFrame { get; set; }

    [JsonPropertyName("speed")]
    public double Speed { get; set; } = 1.0;

    [JsonPropertyName("volume")]
    public double Volume { get; set; } = 1.0;

    [JsonPropertyName("fadeInFrames")]
    public int FadeInFrames { get; set; }

    [JsonPropertyName("fadeOutFrames")]
    public int FadeOutFrames { get; set; }

    [JsonPropertyName("fadeInInterpolation")]
    public Interpolation FadeInInterpolation { get; set; } = Interpolation.linear;

    [JsonPropertyName("fadeOutInterpolation")]
    public Interpolation FadeOutInterpolation { get; set; } = Interpolation.linear;

    [JsonPropertyName("opacity")]
    public double Opacity { get; set; } = 1.0;

    [JsonPropertyName("transform")]
    public Transform Transform { get; set; } = new();

    [JsonPropertyName("crop")]
    public Crop Crop { get; set; } = new();

    [JsonPropertyName("linkGroupId")]
    public string? LinkGroupId { get; set; }

    [JsonPropertyName("captionGroupId")]
    public string? CaptionGroupId { get; set; }

    /// <summary>Mac: Clip.multicamGroupId — stamps program/audio fragments of a multicam group.</summary>
    [JsonPropertyName("multicamGroupId")]
    public string? MulticamGroupId { get; set; }

    [JsonPropertyName("textContent")]
    public string? TextContent { get; set; }

    // Complex text models: preserve as raw JSON until full port.
    [JsonPropertyName("textStyle")]
    public System.Text.Json.JsonElement? TextStyle { get; set; }

    [JsonPropertyName("textAnimation")]
    public System.Text.Json.JsonElement? TextAnimation { get; set; }

    [JsonPropertyName("wordTimings")]
    public List<WordTiming>? WordTimings { get; set; }

    [JsonPropertyName("opacityTrack")]
    public KeyframeTrack<double>? OpacityTrack { get; set; }

    [JsonPropertyName("positionTrack")]
    public KeyframeTrack<AnimPair>? PositionTrack { get; set; }

    [JsonPropertyName("scaleTrack")]
    public KeyframeTrack<AnimPair>? ScaleTrack { get; set; }

    [JsonPropertyName("rotationTrack")]
    public KeyframeTrack<double>? RotationTrack { get; set; }

    [JsonPropertyName("cropTrack")]
    public KeyframeTrack<Crop>? CropTrack { get; set; }

    [JsonPropertyName("volumeTrack")]
    public KeyframeTrack<double>? VolumeTrack { get; set; }

    [JsonPropertyName("effects")]
    public List<Effect>? Effects { get; set; }

    [JsonPropertyName("blendMode")]
    public string? BlendMode { get; set; }

    /// <summary>
    /// Clip masks, combined in order, limit where the picture is visible. Temno-only and omitted
    /// when null, so packages without masks stay byte-identical (docs/contracts/project-package.md).
    /// </summary>
    [JsonPropertyName("masks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Mask>? Masks { get; set; }

    private bool _enabled = true;

    /// <summary>
    /// When <c>false</c>, the clip is temporarily muted/disabled (skipped by video/audio renderers
    /// and dimmed on the timeline) without clobbering its authored opacity or volume.
    /// </summary>
    [JsonIgnore]
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>
    /// Wire backing for <see cref="Enabled"/>: omitted from <c>project.json</c> when <c>true</c>
    /// (preserving Mac defensive <c>decodeIfPresent</c> compatibility) and serialized as
    /// <c>"enabled": false</c> only when disabled.
    /// </summary>
    [JsonInclude, JsonPropertyName("enabled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool? StoredEnabled
    {
        get => _enabled ? null : false;
        private set => _enabled = value ?? true;
    }

    [JsonIgnore]
    public int EndFrame => StartFrame + DurationFrames;

    [JsonIgnore]
    public bool SupportsRetiming => SourceClipType != ClipType.sequence && !IsAdjustmentLayer;

    /// <summary>Mac: round(durationFrames * speed)</summary>
    [JsonIgnore]
    public int SourceFramesConsumed => (int)Math.Round(DurationFrames * Speed);

    [JsonIgnore]
    public int SourceDurationFrames => SourceFramesConsumed + TrimStartFrame + TrimEndFrame;

    public bool Contains(int timelineFrame)
        => timelineFrame >= StartFrame && timelineFrame < EndFrame;

    /// <summary>
    /// Maps a source-media time (seconds) into a timeline frame on this clip, or null when
    /// outside the visible source window. Mac: <c>Clip.timelineFrame(sourceSeconds:fps:)</c>.
    /// </summary>
    public int? TimelineFrameFromSourceSeconds(double sourceSeconds, double fps)
    {
        if (fps <= 0 || DurationFrames <= 0) return null;
        var sourceFrame = sourceSeconds * fps;
        var offsetFromTrim = sourceFrame - TrimStartFrame;
        if (offsetFromTrim < 0) return null;
        var speed = Math.Max(Speed, 0.0001);
        var frame = (int)Math.Round(StartFrame + offsetFromTrim / speed, MidpointRounding.AwayFromZero);
        if (frame < StartFrame || frame >= EndFrame) return null;
        return frame;
    }

    private int KeyframeOffset(int frame) => frame - StartFrame;

    public double RawOpacityAt(int frame)
        => KeyframeMath.Sample(OpacityTrack, KeyframeOffset(frame), Opacity);

    public double OpacityAt(int frame)
    {
        var bas = RawOpacityAt(frame);
        if (MediaType == ClipType.audio || (FadeInFrames <= 0 && FadeOutFrames <= 0))
            return bas;
        return bas * FadeMultiplier(frame);
    }

    public double RotationAt(int frame)
        => KeyframeMath.Sample(RotationTrack, KeyframeOffset(frame), Transform.Rotation);

    public (double X, double Y) SizeAt(int frame)
    {
        var fallback = new AnimPair(Transform.Width, Transform.Height);
        var s = KeyframeMath.Sample(ScaleTrack, KeyframeOffset(frame), fallback);
        return (s.A, s.B);
    }

    public (double X, double Y) TopLeftAt(int frame)
    {
        if (PositionTrack is { IsActive: true })
        {
            var p = KeyframeMath.Sample(PositionTrack, KeyframeOffset(frame), new AnimPair(0, 0));
            return (p.A, p.B);
        }
        var c = Transform.Center;
        var sz = SizeAt(frame);
        return (c.X - sz.X / 2, c.Y - sz.Y / 2);
    }

    public Transform TransformAt(int frame)
    {
        var tl = TopLeftAt(frame);
        var sz = SizeAt(frame);
        var t = Transform.FromTopLeft(tl.X, tl.Y, sz.X, sz.Y);
        t.Rotation = RotationAt(frame);
        t.FlipHorizontal = Transform.FlipHorizontal;
        t.FlipVertical = Transform.FlipVertical;
        return t;
    }

    public Crop CropAt(int frame)
        => KeyframeMath.Sample(CropTrack, KeyframeOffset(frame), Crop);

    public double FadeMultiplier(int frame)
    {
        var rel = frame - StartFrame;
        if (rel < 0 || rel > DurationFrames) return 0;

        double inMul = 1.0;
        if (FadeInFrames > 0)
        {
            var t = Math.Min(1.0, (double)rel / FadeInFrames);
            inMul = FadeInInterpolation == Interpolation.smooth ? KeyframeMath.Smoothstep(t) : t;
        }

        var outRem = DurationFrames - rel;
        double outMul = 1.0;
        if (FadeOutFrames > 0)
        {
            var t = Math.Min(1.0, (double)outRem / FadeOutFrames);
            outMul = FadeOutInterpolation == Interpolation.smooth ? KeyframeMath.Smoothstep(t) : t;
        }

        return Math.Min(inMul, outMul);
    }

    public double VolumeAt(int frame)
    {
        double kfGain = 1.0;
        if (VolumeTrack is { IsActive: true })
        {
            var dB = KeyframeMath.Sample(VolumeTrack, KeyframeOffset(frame), 0);
            kfGain = VolumeScale.LinearFromDb(dB);
        }
        return Volume * kfGain * FadeMultiplier(frame);
    }

    public void ClampFadesToDuration()
    {
        FadeInFrames = Math.Max(0, Math.Min(FadeInFrames, DurationFrames));
        FadeOutFrames = Math.Max(0, Math.Min(FadeOutFrames, DurationFrames - FadeInFrames));
    }
}

public sealed class WordTiming
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("startFrame")]
    public int StartFrame { get; set; }

    [JsonPropertyName("endFrame")]
    public int EndFrame { get; set; }

    public WordTiming Clone() => new()
    {
        Text = Text,
        StartFrame = StartFrame,
        EndFrame = EndFrame,
    };
}

/// <summary>
/// Canonical detector marker kinds. Manual user markers leave <see cref="Marker.Kind"/> null.
/// </summary>
public static class MarkerKinds
{
    public const string ShotCut = "shot_cut";
    public const string AudioMoment = "audio_moment";
    public const string VisualMatch = "visual_match";
    public const string ManualFilter = "manual";

    public static readonly IReadOnlyList<string> All = [ShotCut, AudioMoment, VisualMatch];

    public static bool IsValid(string? kind)
        => kind is ShotCut or AudioMoment or VisualMatch;

    public static bool TryNormalize(string? kind, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            normalized = null;
            return false;
        }

        normalized = kind.Trim().ToLowerInvariant() switch
        {
            ShotCut => ShotCut,
            AudioMoment => AudioMoment,
            VisualMatch => VisualMatch,
            _ => null,
        };
        return normalized is not null;
    }

    public static string DefaultColorFor(string? kind) => kind switch
    {
        ShotCut => "blue",
        AudioMoment => "orange",
        VisualMatch => "purple",
        _ => "blue",
    };

    public static string DefaultNameFor(string? kind) => kind switch
    {
        ShotCut => "Shot cut",
        AudioMoment => "Audio moment",
        VisualMatch => "Visual match",
        _ => "Marker",
    };
}

public sealed class Marker
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Timeline.NewId();

    [JsonPropertyName("frame")]
    public int Frame { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("color")]
    public string? Color { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    /// <summary>
    /// Optional detector kind (<c>"shot_cut"</c>, <c>"audio_moment"</c>, <c>"visual_match"</c>).
    /// Null (and omitted from JSON) for manual user markers so Mac <c>decodeIfPresent</c> stays untouched.
    /// </summary>
    [JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; }

    /// <summary>
    /// Optional normalized confidence/intensity score in <c>0.0.1.0</c>. Omitted from JSON when null.
    /// </summary>
    [JsonPropertyName("score"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Score { get; set; }

    /// <summary>
    /// Optional range end frame for span markers (e.g. audio moments or visual match spans).
    /// Null (and omitted from JSON) for point markers.
    /// </summary>
    [JsonPropertyName("endFrame"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EndFrame { get; set; }
}

public sealed class Transition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Timeline.NewId();

    [JsonIgnore]
    public TransitionType Type
    {
        get => StoredAudioCurve ?? StoredType;
        set
        {
            StoredAudioCurve = TransitionBlocks.IsAudio(value) ? value : null;
            StoredType = StoredAudioCurve.HasValue ? TransitionType.CrossDissolve : value;
        }
    }

    // Older readers have a strict picture-type enum. They ignore an audio pair on a picture cut.
    [JsonInclude, JsonPropertyName("type")]
    public TransitionType StoredType { get; private set; } = TransitionType.CrossDissolve;

    [JsonInclude, JsonPropertyName("audioCurve"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TransitionType? StoredAudioCurve { get; private set; }

    [JsonPropertyName("durationFrames")]
    public int DurationFrames { get; set; }

    [JsonPropertyName("clipIdA")]
    public string ClipIdA { get; set; } = "";

    [JsonPropertyName("clipIdB")]
    public string ClipIdB { get; set; } = "";
}

public sealed class ResolvedTransition
{
    public Transition Transition { get; }
    public int TrackIndex { get; }
    public Clip ClipA { get; }
    public Clip ClipB { get; }
    public int Frames { get; }

    /// <summary>The edit point: B's first frame, which is A's end frame.</summary>
    public int CutFrame => ClipB.StartFrame;

    /// <summary>
    /// The window is centred on the cut: <c>CutFrame − Frames / 2</c> to
    /// <see cref="EndFrame"/>, end exclusive. The renderer, smart render and the timeline
    /// blocks all read these two, so the drawn block is the rendered blend.
    /// </summary>
    public int StartFrame => CutFrame - (Frames / 2);

    public int EndFrame => StartFrame + Frames;

    public bool IsActiveAt(int frame) => frame >= StartFrame && frame < EndFrame;

    public ResolvedTransition(Transition transition, int trackIndex, Clip clipA, Clip clipB, int frames)
    {
        Transition = transition;
        TrackIndex = trackIndex;
        ClipA = clipA;
        ClipB = clipB;
        Frames = frames;
    }
}

public sealed class Effect
{
    /// <summary>Keys a newer build wrote that this one does not know; carried through a resave.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = Timeline.NewId();

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("params")]
    public Dictionary<string, EffectParam> Params { get; set; } = new();

    /// <summary>Effect masks limit this effect to a region; outside them the input passes through.</summary>
    [JsonPropertyName("masks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Mask>? Masks { get; set; }

    public Effect Clone() => new()
    {
        Id = Id,
        Type = Type,
        Enabled = Enabled,
        Params = Params.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Clone(),
            StringComparer.Ordinal),
        Masks = Masks?.Select(m => m.Clone()).ToList(),
        ExtensionData = ExtensionData is null ? null : new Dictionary<string, JsonElement>(ExtensionData),
    };
}

public sealed class EffectParam
{
    /// <summary>Keys a newer build wrote that this one does not know; carried through a resave.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    [JsonPropertyName("value")]
    public double? Value { get; set; }

    [JsonPropertyName("string")]
    public string? String { get; set; }

    [JsonPropertyName("track")]
    public KeyframeTrack<double>? Track { get; set; }

    public double Resolved(int offset, double defaultValue)
    {
        if (Track is { IsActive: true })
            return KeyframeMath.Sample(Track, offset, Value ?? defaultValue);
        return Value ?? defaultValue;
    }

    public EffectParam Clone() => new()
    {
        Value = Value,
        String = String,
        Track = Track?.Clone(),
        ExtensionData = ExtensionData is null ? null : new Dictionary<string, JsonElement>(ExtensionData),
    };
}
