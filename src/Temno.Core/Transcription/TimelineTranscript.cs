using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.Core.Transcription;

/// <summary>One transcript word placed on the timeline. Mac: TimelineWord (ToolExecutor+Transcription.swift).</summary>
public sealed record TimelineWord(
    int Index,
    string ClipId,
    int TrackIndex,
    int ClipStartFrame,
    int ClipEndFrame,
    string Text,
    int StartFrame,
    int EndFrame,
    double SourceStart,
    double SourceEnd,
    string? Speaker)
{
    /// <summary>The file the word was transcribed from. A relink keeps the clip and changes this.</summary>
    public string? SourcePath { get; init; }
}

/// <summary>A clip that could not contribute transcript words, with the honest reason.</summary>
public sealed record TranscriptSkip(string ClipId, string MediaRef, string Reason);

/// <summary>A contiguous run of words belonging to one clip, in global word order.</summary>
public sealed record TimelineTranscriptGroup(
    string ClipId,
    int TrackIndex,
    int ClipStartFrame,
    int ClipEndFrame,
    IReadOnlyList<TimelineWord> Words);

/// <summary>
/// The spoken transcript of a timeline in project frames.
/// Mac: TimelineTranscript (ToolExecutor+Transcription.swift).
/// </summary>
public sealed class TimelineTranscript
{
    public TimelineTranscript(IReadOnlyList<TimelineWord> words, IReadOnlyList<TranscriptSkip> skipped, string source)
    {
        Words = words;
        Skipped = skipped;
        Source = source;
    }

    public IReadOnlyList<TimelineWord> Words { get; }

    public IReadOnlyList<TranscriptSkip> Skipped { get; }

    /// <summary>Provider name, e.g. "cloud" — surfaced as transcriptionSource.</summary>
    public string Source { get; }

    public bool IncludesSpeakers => Words.Any(w => w.Speaker != null);

    /// <summary>Contiguous per-clip runs in word order, optionally filtered to one clip.</summary>
    public List<TimelineTranscriptGroup> Groups(string? clipIdFilter = null)
    {
        var groups = new List<TimelineTranscriptGroup>();
        var i = 0;
        while (i < Words.Count)
        {
            var clipId = Words[i].ClipId;
            var j = i + 1;
            while (j < Words.Count && Words[j].ClipId == clipId) j++;
            if (clipIdFilter is null || clipIdFilter == clipId)
            {
                var slice = new List<TimelineWord>(j - i);
                for (var k = i; k < j; k++) slice.Add(Words[k]);
                groups.Add(new TimelineTranscriptGroup(
                    clipId, Words[i].TrackIndex, Words[i].ClipStartFrame, Words[i].ClipEndFrame, slice));
            }
            i = j;
        }
        return groups;
    }
}

/// <summary>
/// Walks the active timeline's speech-capable clips, transcribes each unique media file once, and
/// maps the words onto project frames through each clip's placement/trim/speed.
/// Mac: ToolExecutor.timelineWords — minus speaker identity alignment, which needs the voice
/// fingerprint models (see IMPLEMENTATION_PLAN era work).
/// </summary>
public static class TimelineTranscriptBuilder
{
    /// <summary>
    /// For a caller that awaits. The timeline is read, and the words are placed on it, under
    /// <see cref="ProjectHub.RunSerialized{T}(Func{T})"/>; the project gate is free while a file is transcribed.
    /// The words are placed on the timeline as it is when transcription ends.
    /// </summary>
    public static async Task<TimelineTranscript> BuildAsync(
        ProjectSession session,
        ITranscriptionProvider provider,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        SpeechTranscripts.RefuseACallerThatHoldsTheGate();
        var transcripts = Begin(session, provider);
        await transcripts
            .GatherAsync(() => PathsToTranscribe(session, transcripts), provider, language, reuseEmptyLegacy: false, cancellationToken)
            .ConfigureAwait(false);
        return ProjectHub.RunSerialized(() => Build(session, transcripts));
    }

    /// <summary>
    /// Gathers a transcript for every speech file on the active timeline, for a caller that blocks its thread
    /// until they are in, such as an agent's tool. The gate is free while a file is transcribed. Changes nothing
    /// in the project. <see cref="Build"/> then places the words.
    /// </summary>
    public static SpeechTranscripts TranscribeFor(
        ProjectSession session,
        ITranscriptionProvider provider,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        var transcripts = Begin(session, provider);
        transcripts.Gather(() => PathsToTranscribe(session, transcripts), provider, language, reuseEmptyLegacy: false, cancellationToken);
        return transcripts;
    }

    private static SpeechTranscripts Begin(ProjectSession session, ITranscriptionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(provider);
        return ProjectHub.RunSerialized(() => new SpeechTranscripts(provider.Provider, session.ActiveTimeline.Id));
    }

    /// <summary>The speech files on the timeline, as it stands, that have no transcript or failure yet.</summary>
    private static List<string> PathsToTranscribe(ProjectSession session, SpeechTranscripts transcripts)
    {
        if (transcripts.TimelineIn(session) is not { } timeline) return [];
        return Fragments(session, timeline, [])
            .Select(f => f.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => !transcripts.Knows(path))
            .ToList();
    }

    /// <summary>
    /// Places the transcribed words on the timeline as it stands, through each clip's placement, trim and speed.
    /// The caller owns the session: its own thread, or inside <see cref="ProjectHub.RunSerialized{T}(Func{T})"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The timeline was removed while its audio was being transcribed.</exception>
    public static TimelineTranscript Build(ProjectSession session, SpeechTranscripts transcripts)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(transcripts);
        var timeline = transcripts.TimelineIn(session)
            ?? throw new InvalidOperationException("The timeline was removed while its audio was being transcribed.");
        var skipped = new List<TranscriptSkip>();
        var fragments = Fragments(session, timeline, skipped);

        var words = new List<TimelineWord>();
        foreach (var frag in fragments.OrderBy(f => f.Clip.StartFrame).ThenBy(f => f.TrackIndex))
        {
            // A failure skips every clip using that file. So does a file that reached the timeline after the
            // last read for files to transcribe.
            if (transcripts.FailureFor(frag.Path) is { } reason)
            {
                skipped.Add(new TranscriptSkip(frag.Clip.Id, frag.Clip.MediaRef, $"transcription failed: {reason}"));
                continue;
            }
            if (!transcripts.Has(frag.Path))
            {
                skipped.Add(new TranscriptSkip(frag.Clip.Id, frag.Clip.MediaRef,
                    "added to the timeline while other media was being transcribed; call again"));
                continue;
            }

            foreach (var mapped in WordCutPlanner.MapToTimeline(frag.Clip, timeline.Rate.FramesPerSecond, transcripts.For(frag.Path).Words))
            {
                words.Add(new TimelineWord(
                    words.Count,
                    frag.Clip.Id,
                    frag.TrackIndex,
                    frag.Clip.StartFrame,
                    frag.Clip.EndFrame,
                    mapped.Text,
                    mapped.StartFrame,
                    mapped.EndFrame,
                    mapped.SourceStart,
                    mapped.SourceEnd,
                    mapped.Speaker) { SourcePath = frag.Path });
            }
        }

        return new TimelineTranscript(words, skipped, transcripts.Source.ToString());
    }

    /// <summary>The timeline's speech-capable clips and the file each one plays; the rest go to <paramref name="skipped"/> with the reason.</summary>
    private static List<(Clip Clip, int TrackIndex, string Path)> Fragments(
        ProjectSession session, Timeline timeline, List<TranscriptSkip> skipped)
    {
        var entriesById = session.Manifest.Entries
            .GroupBy(e => e.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var linkGroupsWithAudio = LinkGroupsWithAudio(timeline);
        var fragments = new List<(Clip Clip, int TrackIndex, string Path)>();
        var transfer = session.Resolver.ForTransfer();
        for (var trackIndex = 0; trackIndex < timeline.Tracks.Count; trackIndex++)
        {
            foreach (var clip in timeline.Tracks[trackIndex].Clips)
            {
                if (clip.MediaType is not (ClipType.video or ClipType.audio)) continue;
                // Mac captionTargets link-group rule: when a link group carries an audio clip,
                // that audio clip carries the speech and its linked video partner is excluded so
                // every linked A/V clip is not listed twice.
                if (clip.MediaType == ClipType.video
                    && !string.IsNullOrEmpty(clip.LinkGroupId)
                    && linkGroupsWithAudio.Contains(clip.LinkGroupId!))
                    continue;
                if (!entriesById.TryGetValue(clip.MediaRef, out var entry))
                {
                    skipped.Add(new TranscriptSkip(clip.Id, clip.MediaRef, "media entry not found"));
                    continue;
                }
                if (entry.HasAudio == false)
                {
                    skipped.Add(new TranscriptSkip(clip.Id, clip.MediaRef, "media has no audio stream"));
                    continue;
                }
                // The transcript goes back to the caller (an agent's model, a hosted provider), so an
                // external file must be one the user allowed and must still lead where it did then.
                if (transfer.IsBlocked(entry))
                {
                    skipped.Add(new TranscriptSkip(clip.Id, clip.MediaRef, "media is outside the project and not allowed"));
                    continue;
                }
                var path = transfer.ResolvePath(entry);
                if (path is null && entry.Source is MediaSource.ExternalSource)
                {
                    skipped.Add(new TranscriptSkip(clip.Id, clip.MediaRef,
                        "media is outside the project and now leads somewhere other than where it did when it was allowed"));
                    continue;
                }
                if (path is null || !File.Exists(path))
                {
                    skipped.Add(new TranscriptSkip(clip.Id, clip.MediaRef, "media is offline"));
                    continue;
                }
                fragments.Add((clip, trackIndex, Path.GetFullPath(path)));
            }
        }
        return fragments;
    }

    internal static HashSet<string> LinkGroupsWithAudio(Timeline timeline)
        => timeline.Tracks
            .SelectMany(t => t.Clips)
            .Where(c => c.MediaType == ClipType.audio && !string.IsNullOrEmpty(c.LinkGroupId))
            .Select(c => c.LinkGroupId!)
            .ToHashSet(StringComparer.Ordinal);
}
