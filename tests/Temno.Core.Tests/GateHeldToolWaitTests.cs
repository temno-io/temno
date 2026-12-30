using System.Text;
using System.Text.Json.Nodes;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// A tool that held the project gate for its whole call once waited on async work that ended on another thread, and
// recording an edit takes the gate: add_captions and sync_clips made their edit where the wait ended and never
// returned in the running app. Both have since moved off the dispatcher and wait with the gate free. They must
// still return.
// A stuck call keeps the gate for good, and every later test that edits a session would wait
// behind it without a word, so a call that does not return ends the test run at once with the reason.
[Collection("EnvRegistry")]
public sealed class GateHeldToolWaitTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "temno-gate-wait-" + Guid.NewGuid().ToString("N"));

    public GateHeldToolWaitTests()
    {
        Directory.CreateDirectory(_temp);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_temp, "cache"));
    }

    public void Dispose()
    {
        ProjectHub.ActiveSession = null;
        ToolExecutor.TranscriptionProviderOverride = null;
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_temp, recursive: true); } catch { /* best effort */ }
    }

    private static ToolCallResult Returns(string tool, JsonObject args)
    {
        var call = Task.Run(() => ToolExecutor.Execute(tool, args));
        if (!call.Wait(TimeSpan.FromSeconds(30)))
            Environment.FailFast($"GateHeldToolWaitTests: {tool} never returned. Its edit is waiting for the project gate the call holds.");
        return call.Result;
    }

    [Fact]
    public void Add_captions_returns_when_the_transcript_arrives_on_another_thread()
    {
        var media = Path.Combine(_temp, "speech.mp4");
        File.WriteAllText(media, "audio");
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "M1", Name = "speech", Type = ClipType.video, HasAudio = true, Source = MediaSource.External(media), Duration = 5,
        });
        session.ActiveTimeline.Tracks[0].Clips.Add(new Clip { Id = "src", MediaRef = "M1", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 150 });
        ProjectHub.ActiveSession = session;
        var late = new LateProvider(FakeTranscriptionProvider.MakeTranscript(["captions", "arrive", "late", "today"]));
        ToolExecutor.TranscriptionProviderOverride = late;
        var tracks = session.ActiveTimeline.Tracks.Count;

        var result = Returns("add_captions", new JsonObject { ["maxWords"] = 2 });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.True(late.EndedOffTheCallersThread, "the fake did not end on another thread, so this proved nothing");
        Assert.Equal(tracks + 1, session.ActiveTimeline.Tracks.Count);
        Assert.Equal(2, session.ActiveTimeline.Tracks[0].Clips.Count);
        Assert.False(Returns("undo", []).IsError);
        Assert.Equal(tracks, session.ActiveTimeline.Tracks.Count);
    }

    [Fact]
    public void Sync_clips_returns_when_the_audio_is_read_on_another_thread()
    {
        if (!FfmpegFixture.IsAvailable) return;
        // The same recording twice. The second file starts one second in, so its clip belongs 30 frames later.
        var reference = WriteBursts(Path.Combine(_temp, "reference.wav"), skipSeconds: 0);
        var target = WriteBursts(Path.Combine(_temp, "target.wav"), skipSeconds: 1);
        var session = ProjectSession.CreateNew(fps: 30);
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "Rmedia", Name = "reference", Type = ClipType.audio, HasAudio = true, Source = MediaSource.External(reference), Duration = 8,
        });
        session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "Tmedia", Name = "target", Type = ClipType.audio, HasAudio = true, Source = MediaSource.External(target), Duration = 7,
        });
        var audio = session.ActiveTimeline.Tracks.Select((t, i) => (t, i)).Where(x => x.t.Type == ClipType.audio).Select(x => x.i).ToList();
        session.ActiveTimeline.Tracks[audio[0]].Clips.Add(new Clip { Id = "Ref", MediaRef = "Rmedia", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 240 });
        session.ActiveTimeline.Tracks[audio[1]].Clips.Add(new Clip { Id = "Tgt", MediaRef = "Tmedia", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 210 });
        ProjectHub.ActiveSession = session;

        var result = Returns("sync_clips", new JsonObject
        {
            ["referenceClipId"] = "Ref", ["targetClipId"] = "Tgt", ["mode"] = "audio", ["searchWindowSeconds"] = 5.0,
        });

        Assert.False(result.IsError, result.Content[0].Text);
        Assert.InRange(session.ActiveTimeline.Tracks[audio[1]].Clips[0].StartFrame, 29, 31);
        Assert.Equal(0, session.ActiveTimeline.Tracks[audio[0]].Clips[0].StartFrame);
        Assert.False(Returns("undo", []).IsError);
        Assert.Equal(0, session.ActiveTimeline.Tracks[audio[1]].Clips[0].StartFrame);
    }

    /// <summary>Answers after a real wait, so the caller's continuation runs on a thread-pool thread.</summary>
    private sealed class LateProvider(TranscriptionResult result) : ITranscriptionProvider
    {
        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public bool EndedOffTheCallersThread { get; private set; }

        public async Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default)
        {
            var caller = Environment.CurrentManagedThreadId;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            EndedOffTheCallersThread = Environment.CurrentManagedThreadId != caller;
            return result;
        }
    }

    // Eight seconds of tone bursts whose lengths do not repeat, 16-bit mono PCM at 16 kHz, from skipSeconds on.
    private static string WriteBursts(string path, int skipSeconds)
    {
        const int rate = 16_000;
        var whole = new short[rate * 8];
        uint state = 12345;
        var at = 0;
        var loud = true;
        while (at < whole.Length)
        {
            state = state * 1664525 + 1013904223;
            var length = (int)(rate * (0.08 + (state >> 24) / 255.0 * 0.4));
            for (var i = at; i < Math.Min(whole.Length, at + length) && loud; i++)
                whole[i] = (short)(14_000 * Math.Sin(2 * Math.PI * 330 * i / rate));
            at += length;
            loud = !loud;
        }
        var samples = whole.AsSpan(skipSeconds * rate).ToArray();
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length * 2);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length * 2);
        foreach (var s in samples)
            writer.Write(s);
        return path;
    }
}
