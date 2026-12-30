using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Generation;
using Temno.Media;
using Temno.Media.Export;
using Temno.Mcp;
using Xunit;

namespace Temno.Core.Tests;

// Mac parity for generate_video / upscale_media sourceClipId and generate_audio videoSourceStartFrame +
// videoSourceEndFrame on the BYOK path: what leaves the machine is the clip's trimmed range, or a render of the
// timeline span, never the whole source.
[Collection("EnvRegistry")]
public sealed class TrimmedRangeGenerationTests : IDisposable
{
    private readonly string _folder;
    private readonly ProjectSession _session;
    private readonly RecordingClient _client = new();
    private readonly List<(string Source, TrimmedSource Range)> _cuts = [];
    private readonly List<(Timeline Snapshot, ExportRange Range)> _renders = [];

    // Records what was uploaded, as it was at upload time, then stops the job at submission.
    private sealed class RecordingClient : IGenerationClient
    {
        public readonly List<(string Path, string ContentType, string Bytes, bool Temporary)> Uploads = [];
        public readonly TaskCompletionSource<BackendGenerationParams> Submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? KeepCopyAt;

        public Task<string> UploadReferenceAsync(string filePath, string contentType, CancellationToken cancellationToken = default)
        {
            if (KeepCopyAt is not null)
                File.Copy(filePath, KeepCopyAt, overwrite: true);
            lock (Uploads)
                Uploads.Add((filePath, contentType, File.ReadAllText(filePath),
                    Path.GetFullPath(filePath).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(filePath).StartsWith("temno-", StringComparison.Ordinal)));
            return Task.FromResult("https://fixture.invalid/" + Path.GetFileName(filePath));
        }

        public Task<List<CatalogEntry>> ListModelsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new List<CatalogEntry>());

        public Task<string> SubmitGenerationAsync(string model, BackendGenerationParams parameters, string? projectId = null, CancellationToken cancellationToken = default)
        {
            Submitted.TrySetResult(parameters);
            throw new InvalidOperationException("stopped by the test");
        }

        public Task<BackendGenerationJob?> GetJobStatusAsync(string jobId, CancellationToken cancellationToken = default) => Task.FromResult<BackendGenerationJob?>(null);
    }

    public TrimmedRangeGenerationTests()
    {
        _folder = Path.Combine(Path.GetTempPath(), "temno-trimmed-gen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_folder, "media"));
        File.WriteAllText(Path.Combine(_folder, "media", "source.mp4"), "WHOLE-SOURCE");
        File.WriteAllText(Path.Combine(_folder, "media", "still.png"), "STILL");
        _session = ProjectSession.CreateNew(fps: 30);
        _session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "VID", Name = "source.mp4", Type = ClipType.video, HasAudio = false,
            Source = MediaSource.Project("media/source.mp4"), Duration = 10,
        });
        _session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "IMG", Name = "still.png", Type = ClipType.image, Source = MediaSource.Project("media/still.png"),
        });
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "TRIMMED", MediaRef = "VID", MediaType = ClipType.video, StartFrame = 0, DurationFrames = 60, TrimStartFrame = 90,
        });
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "WHOLE", MediaRef = "VID", MediaType = ClipType.video, StartFrame = 60, DurationFrames = 300,
        });
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "STILL", MediaRef = "IMG", MediaType = ClipType.image, StartFrame = 360, DurationFrames = 30,
        });
        _session.ActiveTimeline.Tracks[2].Clips.Add(new Clip
        {
            Id = "SOUND", MediaRef = "VID", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 60,
        });
        _session.Save(_folder);
        ProjectHub.ActiveSession = _session;
        UserPreferences.SetPathForTests(Path.Combine(_folder, "prefs.json"));
        ToolExecutor.ResetGenerationService();
        ToolExecutor.GenerationServiceOverride = new GenerationService(_client);
        ToolExecutor.SourceRangeExportOverride = (source, range, output, _) =>
        {
            lock (_cuts) _cuts.Add((source, range));
            File.WriteAllText(output, $"CUT {range.StartSeconds.ToString(CultureInfo.InvariantCulture)}+{range.DurationSeconds.ToString(CultureInfo.InvariantCulture)}");
            return Task.CompletedTask;
        };
        ToolExecutor.TimelineSpanRenderOverride = (snapshot, range, output, _) =>
        {
            lock (_renders) _renders.Add((snapshot, range));
            File.WriteAllText(output, $"SPAN {range.StartFrame}-{range.EndFrame}");
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        ToolExecutor.SourceRangeExportOverride = null;
        ToolExecutor.TimelineSpanRenderOverride = null;
        ToolExecutor.GenerationServiceOverride = null;
        ToolExecutor.ResetGenerationService();
        ProjectHub.ActiveSession = null;
        UserPreferences.SetPathForTests(null);
        try { Directory.Delete(_folder, true); } catch { /* best effort */ }
    }

    private async Task<T> SubmittedAs<T>() where T : BackendGenerationParams
    {
        var done = await Task.WhenAny(_client.Submitted.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.Same(_client.Submitted.Task, done);
        return Assert.IsType<T>(await _client.Submitted.Task);
    }

    private static string Text(ToolCallResult result) => result.Content[0].Text!;

    // --- generate_video ---

    [Fact]
    public async Task Generate_video_sends_only_the_trimmed_clips_range()
    {
        var result = ToolExecutor.Execute("generate_video", new JsonObject
        {
            ["prompt"] = "make it night", ["model"] = "edit-model", ["sourceVideoMediaRef"] = "VID", ["sourceClipId"] = "TRIMMED",
        });
        Assert.False(result.IsError, Text(result));
        var range = JsonNode.Parse(Text(result))!["sourceRange"]!;
        Assert.Equal(3.0, range["startSeconds"]!.GetValue<double>(), 6);
        Assert.Equal(2.0, range["durationSeconds"]!.GetValue<double>(), 6);

        var sent = await SubmittedAs<VideoGenerationParams>();
        var upload = Assert.Single(_client.Uploads);
        // The cut, not the source: frames 90 to 150 of a 30 fps source are seconds 3 to 5.
        Assert.Equal("CUT 3+2", upload.Bytes);
        Assert.Equal("video/mp4", upload.ContentType);
        Assert.True(upload.Temporary);
        Assert.Equal(Path.Combine(_folder, "media", "source.mp4"), Assert.Single(_cuts).Source);
        Assert.EndsWith(Path.GetFileName(upload.Path), sent.SourceVideoUrl);
        // The temporary cut is removed once it has been sent.
        for (var i = 0; i < 100 && File.Exists(upload.Path); i++) await Task.Delay(20);
        Assert.False(File.Exists(upload.Path));
    }

    [Fact]
    public async Task Generate_video_sends_the_whole_file_for_an_untrimmed_clip_or_no_clip()
    {
        var result = ToolExecutor.Execute("generate_video", new JsonObject
        {
            ["prompt"] = "make it night", ["model"] = "edit-model", ["sourceVideoMediaRef"] = "VID", ["sourceClipId"] = "WHOLE",
        });
        Assert.False(result.IsError, Text(result));
        Assert.Null(JsonNode.Parse(Text(result))!["sourceRange"]);
        await SubmittedAs<VideoGenerationParams>();
        Assert.Equal("WHOLE-SOURCE", Assert.Single(_client.Uploads).Bytes);
        Assert.Empty(_cuts);
    }

    [Theory]
    [InlineData("MISSING", "VID", "sourceClipId not found: MISSING")]
    [InlineData("STILL", "VID", "sourceClipId STILL references a different asset than sourceVideoMediaRef")]
    [InlineData("STILL", "IMG", "sourceClipId only applies to video sources")]
    [InlineData("TRIMMED", null, "sourceClipId needs sourceVideoMediaRef")]
    public void Generate_video_refuses_a_clip_that_is_not_of_the_source_before_anything_starts(string clipId, string? source, string message)
    {
        var args = new JsonObject { ["prompt"] = "x", ["model"] = "edit-model", ["sourceClipId"] = clipId };
        if (source is not null) args["sourceVideoMediaRef"] = source;
        var before = _session.Manifest.Entries.Count;

        var result = ToolExecutor.Execute("generate_video", args);

        Assert.True(result.IsError);
        Assert.Contains(message, Text(result));
        Assert.Equal(before, _session.Manifest.Entries.Count);
        Assert.Empty(_client.Uploads);
    }

    // --- upscale_media ---

    [Fact]
    public async Task Upscale_media_sends_and_bills_only_the_trimmed_clips_range()
    {
        var result = ToolExecutor.Execute("upscale_media", new JsonObject { ["mediaRef"] = "VID", ["model"] = "up", ["sourceClipId"] = "TRIMMED" });
        Assert.False(result.IsError, Text(result));
        var placeholder = _session.Manifest.Entries.Single(e => e.Name == "source.mp4 (upscaled)");
        Assert.Equal(2.0, placeholder.Duration, 6);

        var sent = await SubmittedAs<UpscaleGenerationParams>();
        Assert.Equal("CUT 3+2", Assert.Single(_client.Uploads).Bytes);
        Assert.Equal(2, sent.DurationSeconds);
    }

    [Fact]
    public async Task Upscale_media_without_a_clip_sends_the_whole_file()
    {
        var result = ToolExecutor.Execute("upscale_media", new JsonObject { ["mediaRef"] = "VID", ["model"] = "up" });
        Assert.False(result.IsError, Text(result));
        var sent = await SubmittedAs<UpscaleGenerationParams>();
        Assert.Equal("WHOLE-SOURCE", Assert.Single(_client.Uploads).Bytes);
        Assert.Equal(10, sent.DurationSeconds);
    }

    // --- generate_audio ---

    [Fact]
    public async Task Generate_audio_renders_the_timeline_span_and_scores_that()
    {
        var result = ToolExecutor.Execute("generate_audio", new JsonObject
        {
            ["prompt"] = "tense score", ["model"] = "v2a", ["videoSourceStartFrame"] = 30, ["videoSourceEndFrame"] = 120,
        });
        Assert.False(result.IsError, Text(result));
        var body = JsonNode.Parse(Text(result))!;
        Assert.Equal(30, body["placeAtFrame"]!.GetValue<int>());
        Assert.Equal(120, body["timelineSpan"]!["endFrame"]!.GetValue<int>());

        var sent = await SubmittedAs<AudioGenerationParams>();
        var upload = Assert.Single(_client.Uploads);
        Assert.Equal("SPAN 30-120", upload.Bytes);
        Assert.Equal("video/mp4", upload.ContentType);
        Assert.True(upload.Temporary);
        Assert.EndsWith(Path.GetFileName(upload.Path), sent.VideoUrl);
        // Three seconds of timeline: the length unless one is asked for, as on the Mac.
        Assert.Equal(3, sent.DurationSeconds);

        // The render got a copy of the timeline with its sound left out, not the live object.
        var (snapshot, range) = Assert.Single(_renders);
        Assert.Equal(new ExportRange(30, 120), range);
        Assert.NotSame(_session.ActiveTimeline, snapshot);
        Assert.Empty(snapshot.Tracks.Where(t => t.Type == ClipType.audio).SelectMany(t => t.Clips));
        Assert.Equal(3, snapshot.Tracks[0].Clips.Count);
        Assert.Single(_session.ActiveTimeline.Tracks[2].Clips);
    }

    [Theory]
    [InlineData("""{"prompt":"x","videoSourceStartFrame":10}""", "Pass videoSourceStartFrame and videoSourceEndFrame together")]
    [InlineData("""{"prompt":"x","videoSourceStartFrame":50,"videoSourceEndFrame":50}""", "videoSourceEndFrame must be greater than videoSourceStartFrame")]
    [InlineData("""{"prompt":"x","videoSourceStartFrame":-1,"videoSourceEndFrame":50}""", "videoSourceEndFrame must be greater than videoSourceStartFrame")]
    [InlineData("""{"prompt":"x","videoSourceStartFrame":1.5,"videoSourceEndFrame":50}""", "videoSourceEndFrame must be greater than videoSourceStartFrame")]
    [InlineData("""{"prompt":"x","videoSourceStartFrame":0,"videoSourceEndFrame":50,"videoSourceMediaRef":"VID"}""", "not both")]
    [InlineData("""{"prompt":"x","videoSourceStartFrame":5000,"videoSourceEndFrame":5100}""", "past the end of the timeline")]
    public void Generate_audio_refuses_a_bad_span_before_anything_starts(string json, string message)
    {
        var before = _session.Manifest.Entries.Count;
        var result = ToolExecutor.Execute("generate_audio", JsonNode.Parse(json)!.AsObject());
        Assert.True(result.IsError);
        Assert.Contains(message, Text(result));
        Assert.Equal(before, _session.Manifest.Entries.Count);
        Assert.Empty(_renders);
    }

    // --- the range arithmetic ---

    [Theory]
    [InlineData(0, 300, 0, 1.0, 10.0, null, null)]            // the whole 10 s source
    [InlineData(90, 60, 0, 1.0, 10.0, 3.0, 2.0)]              // head and tail trimmed
    [InlineData(0, 150, 0, 1.0, 10.0, 0.0, 5.0)]              // a split's left half: the stored tail trim is still 0
    [InlineData(150, 150, 0, 1.0, 10.0, 5.0, 5.0)]            // its right half
    [InlineData(30, 60, 0, 2.0, 10.0, 1.0, 4.0)]              // double speed shows twice the source
    [InlineData(270, 60, 0, 1.0, 10.0, 9.0, 1.0)]             // never past the end of the source
    [InlineData(0, 300, 0, 1.0, null, null, null)]            // length unknown: the stored trims decide
    [InlineData(0, 300, 12, 1.0, null, 0.0, 10.0)]
    public void The_trimmed_range_is_what_the_clip_shows_of_its_source(
        int trimStart, int duration, int trimEnd, double speed, double? sourceSeconds, double? expectedStart, double? expectedDuration)
    {
        var clip = new Clip { DurationFrames = duration, TrimStartFrame = trimStart, TrimEndFrame = trimEnd, Speed = speed };
        var range = TrimmedSource.ForClip(clip, new FrameRate(30), sourceSeconds);
        if (expectedStart is null)
        {
            Assert.Null(range);
            return;
        }
        Assert.NotNull(range);
        Assert.Equal(expectedStart.Value, range!.StartSeconds, 6);
        Assert.Equal(expectedDuration!.Value, range.DurationSeconds, 6);
    }

    [Theory]
    [InlineData(1920, 1080, 426, 240)]
    [InlineData(1080, 1920, 240, 426)]
    [InlineData(1080, 1080, 240, 240)]
    public void A_span_renders_at_a_short_side_of_240(int width, int height, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), ToolExecutor.SpanRenderSize(width, height));
    }

    // --- the real cut ---

    private static string Run(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(FFmpegResolver.GetFFmpegPath(), arguments)
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        return stderr + stdout.Result;
    }

    private static double Ssim(string source, double sourceStart, string cut, string? scaleTo = null)
    {
        var start = sourceStart.ToString("0.######", CultureInfo.InvariantCulture);
        var graph = scaleTo is null ? "[0:v][1:v]ssim" : $"[0:v]scale={scaleTo}[a];[a][1:v]ssim";
        var log = Run($"-hide_banner -ss {start} -t 1 -i \"{source}\" -i \"{cut}\" -lavfi \"{graph}\" -f null -");
        var all = log[(log.LastIndexOf("All:", StringComparison.Ordinal) + 4)..];
        return double.Parse(all[..all.IndexOf(' ')], CultureInfo.InvariantCulture);
    }

    // The real span render, with no stub: the uploaded file is the asked-for stretch of timeline, small, with no sound.
    [Fact]
    public async Task The_span_render_is_that_stretch_of_the_timeline_at_240_and_silent()
    {
        if (!FfmpegFixture.IsAvailable) return;
        ToolExecutor.TimelineSpanRenderOverride = null;
        var source = Path.Combine(_folder, "media", "moving.mp4");
        Run($"-hide_banner -y -f lavfi -i testsrc2=size=640x360:rate=30:duration=4 -f lavfi -i sine=frequency=440:duration=4 " +
            $"-c:v libx264 -pix_fmt yuv420p -c:a aac -shortest \"{source}\"");
        _session.Manifest.Entries.Add(new MediaManifestEntry
        {
            Id = "REAL", Name = "moving.mp4", Type = ClipType.video, HasAudio = true,
            Source = MediaSource.Project("media/moving.mp4"), Duration = 4, SourceWidth = 640, SourceHeight = 360, SourceFps = 30,
        });
        _session.ActiveTimeline.Tracks[0].Clips.Add(new Clip
        {
            Id = "REALCLIP", MediaRef = "REAL", MediaType = ClipType.video, StartFrame = 400, DurationFrames = 90,
        });
        _session.ActiveTimeline.Tracks[2].Clips.Add(new Clip
        {
            Id = "REALSOUND", MediaRef = "REAL", MediaType = ClipType.audio, SourceClipType = ClipType.video, StartFrame = 400, DurationFrames = 90,
        });
        _client.KeepCopyAt = Path.Combine(_folder, "uploaded-span.mp4");

        var result = ToolExecutor.Execute("generate_audio", new JsonObject
        {
            ["prompt"] = "score", ["model"] = "v2a", ["videoSourceStartFrame"] = 415, ["videoSourceEndFrame"] = 475,
        });
        Assert.False(result.IsError, Text(result));
        var done = await Task.WhenAny(_client.Submitted.Task, Task.Delay(TimeSpan.FromSeconds(90)));
        Assert.Same(_client.Submitted.Task, done);

        var probe = await new FfmpegMediaProbe().ProbeAsync(_client.KeepCopyAt);
        Assert.InRange(probe.DurationSeconds, 1.9, 2.1);
        Assert.Equal((426, 240), (probe.Width, probe.Height));
        Assert.False(probe.HasAudio);
        // Timeline frame 415 is source second 0.5 of the clip placed at 400.
        var match = Ssim(source, 0.5, _client.KeepCopyAt, scaleTo: "426:240");
        Assert.True(match > 0.85, $"span SSIM {match}");
        var elsewhere = Ssim(source, 1.5, _client.KeepCopyAt, scaleTo: "426:240");
        Assert.True(elsewhere < match - 0.04, $"a different second should match worse: {elsewhere} against {match}");
    }

    [Fact]
    public async Task The_cut_is_the_exact_range_of_the_source()
    {
        if (!FfmpegFixture.IsAvailable) return;
        var source = Path.Combine(_folder, "moving.mp4");
        var cut = Path.Combine(_folder, "cut.mp4");
        // Four seconds of a moving test picture with a tone, keyframes two seconds apart, so second 1.5 is not one.
        Run($"-hide_banner -y -f lavfi -i testsrc2=size=320x180:rate=30:duration=4 -f lavfi -i sine=frequency=440:duration=4 " +
            $"-c:v libx264 -g 60 -keyint_min 60 -sc_threshold 0 -pix_fmt yuv420p -c:a aac -shortest \"{source}\"");

        await SourceRangeExporter.ExportAsync(source, 1.5, 1.0, cut);

        var probe = await new FfmpegMediaProbe().ProbeAsync(cut);
        Assert.InRange(probe.DurationSeconds, 0.95, 1.1);
        Assert.Equal((320, 180), (probe.Width, probe.Height));
        Assert.True(probe.HasAudio);
        // The same second of the source matches frame for frame; one frame early or late does not.
        var exact = Ssim(source, 1.5, cut);
        Assert.True(exact > 0.97, $"exact range SSIM {exact}");
        Assert.True(Ssim(source, 1.5 - 1 / 30.0, cut) < exact - 0.02, "a range one frame early should match worse");
        Assert.True(Ssim(source, 1.5 + 1 / 30.0, cut) < exact - 0.02, "a range one frame late should match worse");
    }
}
