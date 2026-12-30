using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.Core.Transcription;

/// <summary>
/// The transcripts gathered for the speech on one timeline, by media file, and the files that could not be
/// transcribed. Filled one file at a time with the project gate free, and read between files and afterwards,
/// never at once from two threads. It names its timeline by id: the project may be edited, or an edit undone,
/// while a file is transcribed, and a timeline object read before that may no longer be the one in the project.
/// </summary>
public class SpeechTranscripts
{
    /// <summary>
    /// How many times the timeline is read for files to transcribe. Media put on the timeline while another
    /// file is transcribed is picked up by the next read.
    /// </summary>
    private const int MaxRounds = 3;

    private readonly Dictionary<string, TranscriptionResult> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _failures = new(StringComparer.OrdinalIgnoreCase);

    internal SpeechTranscripts(TranscriptionProvider source, string timelineId)
    {
        Source = source;
        TimelineId = timelineId;
    }

    /// <summary>The provider that was asked, whether or not a cached transcript answered instead.</summary>
    public TranscriptionProvider Source { get; }

    /// <summary>The timeline that was active when transcription began.</summary>
    public string TimelineId { get; }

    /// <summary>
    /// For the entry points that await: a caller that holds the project gate is refused before anything is read.
    /// Were it to block until the work finished, a read of the timeline from the thread where a transcription
    /// ended would wait for that gate for good; on a worker thread with a dispatcher set, the very first read
    /// would.
    /// </summary>
    internal static void RefuseACallerThatHoldsTheGate()
    {
        if (ProjectHub.HoldsGate)
            throw new InvalidOperationException(
                "Speech is transcribed with the project gate free. Start it from outside ProjectHub.RunSerialized.");
    }

    internal bool Has(string path) => _byPath.ContainsKey(path);

    internal bool Knows(string path) => _byPath.ContainsKey(path) || _failures.ContainsKey(path);

    internal TranscriptionResult For(string path) => _byPath[path];

    internal string? FailureFor(string path) => _failures.GetValueOrDefault(path);

    /// <summary>The timeline these transcripts were started for, as it is in the project now; null once it is gone.</summary>
    internal Timeline? TimelineIn(ProjectSession session) =>
        session.ProjectFile.Timelines.FirstOrDefault(t => string.Equals(t.Id, TimelineId, StringComparison.Ordinal));

    /// <summary>
    /// Gathers a transcript for every file <paramref name="filesWanted"/> lists, for a caller that awaits.
    /// The list is read under <see cref="ProjectHub.RunSerialized{T}(Func{T})"/>, from whichever thread a
    /// transcription ended on; the gate is free while a file is transcribed. A caller that blocks its thread
    /// until this is done uses <see cref="Gather"/> instead.
    /// </summary>
    /// <exception cref="InvalidOperationException">The calling thread holds the project gate.</exception>
    internal async Task GatherAsync(
        Func<List<string>> filesWanted,
        ITranscriptionProvider provider,
        string? language,
        bool reuseEmptyLegacy,
        CancellationToken cancellationToken)
    {
        RefuseACallerThatHoldsTheGate();
        for (var round = 0; round < MaxRounds; round++)
        {
            var paths = ProjectHub.RunSerialized(filesWanted);
            if (paths.Count == 0) break;
            await TranscribeAsync(paths, provider, language, reuseEmptyLegacy, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The same for a caller that blocks, such as an agent's tool: each read of the timeline is asked for by the
    /// calling thread itself, so it works whichever thread that is. On the thread that owns the session it holds
    /// that thread for the whole wait; anywhere else the owner stays free.
    /// </summary>
    internal void Gather(
        Func<List<string>> filesWanted,
        ITranscriptionProvider provider,
        string? language,
        bool reuseEmptyLegacy,
        CancellationToken cancellationToken)
    {
        for (var round = 0; round < MaxRounds; round++)
        {
            var paths = ProjectHub.RunSerialized(filesWanted);
            if (paths.Count == 0) break;
            TranscribeAsync(paths, provider, language, reuseEmptyLegacy, cancellationToken).GetAwaiter().GetResult();
        }
    }

    /// <summary>Transcribes each file once, from the cache when it is there. Touches no project state.</summary>
    private async Task TranscribeAsync(
        IReadOnlyList<string> paths,
        ITranscriptionProvider provider,
        string? language,
        bool reuseEmptyLegacy,
        CancellationToken cancellationToken)
    {
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Knows(path)) continue;
            try
            {
                // Prefer the disk cache (spoken search, and no second transcription of the same file).
                if (TranscriptDiskCache.TryLoad(path, out var cached, reuseEmptyLegacy) && cached is not null)
                {
                    _byPath[path] = cached;
                    continue;
                }

                var transcript = await provider
                    .TranscribeAsync(path, language, cancellationToken)
                    .ConfigureAwait(false);
                _byPath[path] = transcript;
                try { TranscriptDiskCache.Store(path, transcript); }
                catch { /* cache write is best-effort */ }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _failures[path] = ex.Message;
            }
        }
    }
}
