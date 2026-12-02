using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temno.Core.Agent;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Transcription;
using Temno.Mcp;
using Temno.Media;
using Temno.Media.Inspection;
using Xunit;
using Xunit.Abstractions;

namespace Temno.Core.Tests;

/// <summary>
/// WP-460: inspect_media's overview returns one storyboard PNG of distinct moments, and a windowed
/// call on a file with no cached transcript transcribes only its window (FFmpeg slices the audio)
/// instead of the whole multi-hour file, without writing that partial result into the whole-file cache.
/// The FFmpeg-backed tests return early when no FFmpeg resolves, like the repo's other media tests.
/// </summary>
[Collection("EnvRegistry")]
public sealed class InspectMediaOverviewAndWindowTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public InspectMediaOverviewAndWindowTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "temno-inspect-window-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        TranscriptDiskCache.SetRootForTests(Path.Combine(_dir, "cache"));
    }

    public void Dispose()
    {
        ToolExecutor.TranscriptionProviderOverride = null;
        ProjectHub.ActiveSession = null;
        TranscriptDiskCache.SetRootForTests(null);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ windowed transcription

    [Fact]
    public void WindowedCall_TranscribesOnlyTheWindow_InSourceSeconds_AndLeavesTheWholeFileCacheEmpty()
    {
        if (!FfmpegAvailable()) return;
        var source = MakeFixture("tone.m4a", "-f lavfi -i sine=frequency=440:sample_rate=48000:duration=720 -c:a aac -b:a 64k");
        Session(Entry("A1", source, ClipType.audio, duration: 720));
        var provider = new RecordingProvider(Relative(("first", 1, 3), ("second", 12, 15)));
        ToolExecutor.TranscriptionProviderOverride = provider;

        var watch = Stopwatch.StartNew();
        var meta = Meta(ToolExecutor.Execute("inspect_media", new JsonObject
        {
            ["mediaRef"] = "A1",
            ["startSeconds"] = 300,
            ["endSeconds"] = 330,
            ["language"] = "en-US",
        }));
        _output.WriteLine($"windowed inspect_media on a 12-minute file: {watch.ElapsedMilliseconds} ms");

        var call = Assert.Single(provider.Calls);
        Assert.NotEqual(Path.GetFullPath(source), Path.GetFullPath(call.Path), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(".wav", Path.GetExtension(call.Path));
        Assert.InRange(call.DurationSeconds, 29.9, 30.1);
        Assert.Equal("en-US", call.Language);
        Assert.False(File.Exists(call.Path), "the window's temporary WAV is deleted");

        var transcription = meta.GetProperty("transcription");
        Assert.Equal("source seconds", transcription.GetProperty("timing").GetString());
        Assert.Equal("local", transcription.GetProperty("source").GetString());
        var rows = transcription.GetProperty("segments");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("first", rows[0][0].GetString());
        Assert.Equal(301, rows[0][1].GetDouble(), 3);
        Assert.Equal(303, rows[0][2].GetDouble(), 3);
        Assert.Equal(312, rows[1][1].GetDouble(), 3);
        var span = transcription.GetProperty("transcribedSpan");
        Assert.Equal(300, span[0].GetDouble(), 3);
        Assert.InRange(span[1].GetDouble(), 329.9, 330.1);

        Assert.False(TranscriptDiskCache.HasCached(source), "a window's transcript must not pose as the whole file's");
    }

    [Fact]
    public void ClipWindow_TranscribesOnlyWhatTheClipShows_AndReportsProjectFrames()
    {
        if (!FfmpegAvailable()) return;
        var source = MakeFixture("voice.flac", "-f lavfi -i sine=frequency=300:sample_rate=16000:duration=600 -c:a flac");
        // Shows source 120..130 s at 30 fps, placed at project frame 900.
        var clip = new Clip
        {
            Id = "c1", MediaRef = "A1", MediaType = ClipType.audio,
            StartFrame = 900, DurationFrames = 300, TrimStartFrame = 3600,
        };
        Session(Entry("A1", source, ClipType.audio, duration: 600), clip);
        var provider = new RecordingProvider(Relative(("inside", 2, 4)));
        ToolExecutor.TranscriptionProviderOverride = provider;

        var meta = Meta(ToolExecutor.Execute("inspect_media", new JsonObject { ["mediaRef"] = "A1", ["clipId"] = "c1" }));

        var call = Assert.Single(provider.Calls);
        Assert.InRange(call.DurationSeconds, 9.9, 10.1);
        var transcription = meta.GetProperty("transcription");
        Assert.Equal("project frames", transcription.GetProperty("timing").GetString());
        // Source 122 s is 2 s into the clip: frame 900 + 60.
        Assert.Equal(960, transcription.GetProperty("segments")[0][1].GetInt32());
        Assert.Equal(900, transcription.GetProperty("transcribedSpan")[0].GetInt32());
        Assert.False(TranscriptDiskCache.HasCached(source));
    }

    [Fact]
    public void ClipOfAnotherAsset_IsRefusedRatherThanUsedAsTheWindow()
    {
        var source = Path.Combine(_dir, "talk.wav");
        File.WriteAllText(source, "not really audio");
        var other = new Clip { Id = "c9", MediaRef = "OTHER", MediaType = ClipType.audio, StartFrame = 0, DurationFrames = 30 };
        Session(Entry("A1", source, ClipType.audio, duration: 100), other);
        ToolExecutor.TranscriptionProviderOverride = new RefusingProvider();

        var result = ToolExecutor.Execute("inspect_media", new JsonObject { ["mediaRef"] = "A1", ["clipId"] = "c9" });

        Assert.True(result.IsError);
        Assert.Contains("does not reference mediaRef", result.Content[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CachedWholeFileTranscript_ServesAWindowWithoutTranscribing()
    {
        // No FFmpeg needed: the cache answers before any audio is touched.
        var source = Path.Combine(_dir, "talk.wav");
        File.WriteAllText(source, "not really audio");
        TranscriptDiskCache.Store(source, Absolute(("early", 10, 12), ("middle", 305, 308), ("late", 900, 902)));
        Session(Entry("A1", source, ClipType.audio, duration: 1000));
        ToolExecutor.TranscriptionProviderOverride = new RefusingProvider();

        var meta = Meta(ToolExecutor.Execute("inspect_media", new JsonObject
        {
            ["mediaRef"] = "A1",
            ["startSeconds"] = 300,
            ["endSeconds"] = 330,
        }));

        var transcription = meta.GetProperty("transcription");
        Assert.Equal("cache", transcription.GetProperty("source").GetString());
        var row = Assert.Single(transcription.GetProperty("segments").EnumerateArray());
        Assert.Equal("middle", row[0].GetString());
        Assert.Equal(305, row[1].GetDouble(), 3);
        Assert.False(transcription.TryGetProperty("transcribedSpan", out _));
    }

    [Fact]
    public void UndecodableWindow_ReportsTheErrorWithoutCallingTheProvider()
    {
        var source = Path.Combine(_dir, "broken.wav");
        File.WriteAllText(source, "not really audio");
        Session(Entry("A1", source, ClipType.audio, duration: 1000));
        ToolExecutor.TranscriptionProviderOverride = new RefusingProvider();

        var meta = Meta(ToolExecutor.Execute("inspect_media", new JsonObject
        {
            ["mediaRef"] = "A1",
            ["startSeconds"] = 10,
            ["endSeconds"] = 20,
        }));

        var error = meta.GetProperty("transcription").GetProperty("error").GetString();
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.DoesNotContain("provider must not be called", error, StringComparison.Ordinal);
        Assert.False(TranscriptDiskCache.HasCached(source));
    }

    // ------------------------------------------------------------------ overview

    [Fact]
    public void Overview_ReturnsOneLabelledStoryboardPng_WithIncreasingTimesInsideTheWindow()
    {
        if (!FfmpegAvailable()) return;
        // 4:3 picture whose brightness steps every 5 s (levels 40..229, steps of 67 or 123).
        var source = MakeFixture("steps.mp4",
            "-f lavfi -i color=c=gray:s=240x180:r=10:d=60,format=yuv420p,"
            + "geq=lum='40+mod(floor(T/5)*67\\,190)':cb=128:cr=128 -c:v libx264 -preset ultrafast -pix_fmt yuv420p");
        Session(Entry("V1", source, ClipType.video, duration: 60, hasAudio: false));
        ToolExecutor.TranscriptionProviderOverride = new RefusingProvider();

        var watch = Stopwatch.StartNew();
        var result = ToolExecutor.Execute("inspect_media", new JsonObject
        {
            ["mediaRef"] = "V1",
            ["overview"] = true,
            ["maxFrames"] = 8,
            ["startSeconds"] = 10,
            ["endSeconds"] = 50,
        });
        _output.WriteLine($"overview of 40 s: {watch.ElapsedMilliseconds} ms");
        var meta = Meta(result);

        var image = Assert.Single(result.Content, c => c.Type == "image");
        Assert.Equal("image/png", image.MimeType);
        var overview = meta.GetProperty("overview");
        var times = overview.GetProperty("tileTimestamps").EnumerateArray().Select(t => t.GetDouble()).ToList();
        _output.WriteLine("tiles: " + string.Join(", ", times));
        // Eight 5-second levels lie inside 10..50 s; each is kept once.
        Assert.Equal(8, times.Count);
        Assert.All(times, t => Assert.InRange(t, 10, 50));
        Assert.True(times.Zip(times.Skip(1)).All(p => p.Second > p.First), "tile times increase");
        Assert.Equal(8, times.Select(t => (int)Math.Floor(t / 5)).Distinct().Count());

        var columns = overview.GetProperty("columns").GetInt32();
        var rows = overview.GetProperty("rows").GetInt32();
        var tileWidth = overview.GetProperty("tileWidth").GetInt32();
        var tileHeight = overview.GetProperty("tileHeight").GetInt32();
        Assert.Equal((6, 2, 160, 90), (columns, rows, tileWidth, tileHeight));

        var png = Convert.FromBase64String(image.Data!);
        Assert.True(png.Length <= StoryboardRenderer.MaxPngBytes);
        Assert.Equal((columns * tileWidth, rows * tileHeight), PngSize(png));
        var policy = new HostedImagePolicy
        {
            MediaTypes = ["image/png"], MaxBytes = 1_048_576, MaxSide = 4096, MaxPixels = 4_194_304,
        };
        Assert.NotNull(HostedImages.Accepted(policy, "image/png", image.Data));

        var rgb = DecodePng(png, columns * tileWidth, rows * tileHeight);
        var width = columns * tileWidth;
        // 4:3 in a 16:9 tile: 20 px pillars of black beside the 120 px picture, below the label.
        Assert.Equal(0, Pixel(rgb, width, 5, 60).R);
        Assert.True(Pixel(rgb, width, 80, 60).R >= 20, "the picture fills the middle of the tile");
        // Every tile carries a burned-in white label in its top-left corner.
        for (var i = 0; i < times.Count; i++)
        {
            var (cellX, cellY) = (i % columns * tileWidth, i / columns * tileHeight);
            var white = 0;
            for (var y = cellY; y < cellY + 11; y++)
                for (var x = cellX; x < cellX + 40; x++)
                    if (Pixel(rgb, width, x, y) is (>= 250, >= 250, >= 250)) white++;
            Assert.True(white >= 10, $"tile {i} has a timestamp label ({white} white pixels)");
        }

        Assert.DoesNotContain(result.Content, c => c.Text?.StartsWith("frame at", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Overview_OfATwoHourSourceWithSparseKeyframes_FinishesQuickly()
    {
        if (!FfmpegAvailable()) return;
        // Brightness changes every 45 s; keyframes only every 2 minutes, so most samples decode exactly.
        var source = MakeFixture("long.mp4",
            "-f lavfi -i color=c=gray:s=160x90:r=2:d=7200,format=yuv420p,"
            + "geq=lum='40+mod(floor(T/45)*67\\,190)':cb=128:cr=128 "
            + "-c:v libx264 -preset ultrafast -g 240 -sc_threshold 0 -pix_fmt yuv420p");
        Session(Entry("V1", source, ClipType.video, duration: 7200, hasAudio: false));
        ToolExecutor.TranscriptionProviderOverride = new RefusingProvider();

        var watch = Stopwatch.StartNew();
        var result = ToolExecutor.Execute("inspect_media", new JsonObject { ["mediaRef"] = "V1", ["overview"] = true });
        watch.Stop();
        _output.WriteLine($"overview of a 2-hour source: {watch.ElapsedMilliseconds} ms");
        var meta = Meta(result);

        Assert.Single(result.Content, c => c.Type == "image");
        var times = meta.GetProperty("overview").GetProperty("tileTimestamps")
            .EnumerateArray().Select(t => t.GetDouble()).ToList();
        Assert.Equal(StoryboardRenderer.MaxTiles, times.Count);
        Assert.All(times, t => Assert.InRange(t, 0, 7200));
        Assert.True(times.Zip(times.Skip(1)).All(p => p.Second > p.First));
        Assert.True(times[^1] > 6000, "the grid spans the whole source");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public async Task Overview_OfIncompressibleFrames_ShrinksTilesToStayUnderTheImageLimit()
    {
        if (!FfmpegAvailable()) return;
        // Full-colour noise over a brightness that steps every second: every sample is distinct, and a
        // 960x540 grid of it encodes to about 1.4 MB.
        var source = MakeFixture("noise.mov",
            "-f lavfi -i color=c=gray:s=160x90:r=4:d=60,format=yuv444p,"
            + "geq=lum='40+mod(floor(T)*67\\,190)':cb=128:cr=128,noise=alls=60:allf=t+u "
            + "-c:v png -pix_fmt rgb24");

        var board = await StoryboardRenderer.RenderAsync(source, 0, null);
        _output.WriteLine($"noise grid: {board.TileTimestamps.Count} tiles at {board.TileWidth}x{board.TileHeight}, {board.Png.Length} bytes");

        Assert.Equal(StoryboardRenderer.MaxTiles, board.TileTimestamps.Count);
        Assert.True(board.Png.Length <= StoryboardRenderer.MaxPngBytes);
        Assert.True(board.TileWidth < StoryboardRenderer.DefaultTileWidth, "a busy grid gives up tile size, not tiles");
        Assert.Equal(board.TileWidth * 9, board.TileHeight * 16);
        Assert.Equal((board.Columns * board.TileWidth, board.Rows * board.TileHeight), PngSize(board.Png));
    }

    [Fact]
    public void Overview_OnAudio_SaysItAppliesToVideoOnly()
    {
        var source = Path.Combine(_dir, "voice.wav");
        File.WriteAllText(source, "not really audio");
        Session(Entry("A1", source, ClipType.audio, duration: 10));
        ToolExecutor.TranscriptionProviderOverride = new FakeTranscriptionProvider(
            FakeTranscriptionProvider.MakeTranscript(["hello", "world"]));

        var result = ToolExecutor.Execute("inspect_media", new JsonObject { ["mediaRef"] = "A1", ["overview"] = true });
        var meta = Meta(result);

        Assert.Contains("video only", meta.GetProperty("overviewNote").GetString()!, StringComparison.Ordinal);
        Assert.False(meta.TryGetProperty("overview", out _));
        Assert.DoesNotContain(result.Content, c => c.Type == "image");
        Assert.True(meta.GetProperty("transcription").GetProperty("segments").GetArrayLength() > 0);
    }

    // ------------------------------------------------------------------ renderer units (no FFmpeg)

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59.4, "0:59")]
    [InlineData(59.5, "1:00")]
    [InlineData(754, "12:34")]
    [InlineData(3600, "1:00:00")]
    [InlineData(7199.6, "2:00:00")]
    [InlineData(3725, "1:02:05")]
    public void TimestampLabels_ReadLikeTheMac(double seconds, string expected)
        => Assert.Equal(expected, TimestampLabel.Format(seconds));

    [Fact]
    public void Candidates_SpreadAboutOneHundredTwentyMomentsAcrossTheWindow()
    {
        var (times, tolerance) = StoryboardRenderer.Candidates(0, 7200);
        Assert.Equal(120, times.Count);
        Assert.Equal(30, tolerance, 6);
        Assert.Equal(30, times[0], 6);
        Assert.Equal(7170, times[^1], 6);

        var (shortTimes, shortTolerance) = StoryboardRenderer.Candidates(10, 50);
        Assert.Equal(40, shortTimes.Count); // the interval never drops below one second
        Assert.Equal(0.5, shortTolerance, 6);

        var (tiny, _) = StoryboardRenderer.Candidates(5, 5.2);
        Assert.Equal(5.1, Assert.Single(tiny), 6);
    }

    [Fact]
    public void SelectDistinct_DropsLookalikesAndOutOfOrderMoments_ThenEvensDownToTheCap()
    {
        static StoryboardRenderer.Grab Flat(double t, byte level)
            => new(t, Enumerable.Repeat(level, 16 * 9 * 3).ToArray(), null);

        var grabs = new StoryboardRenderer.Grab?[]
        {
            Flat(1, 100),
            Flat(2, 105),   // within 12 of the last kept: dropped
            null,           // undecodable: skipped
            Flat(3, 200),
            Flat(2.5, 10),  // earlier than the last kept: dropped
            Flat(4, 30),
            Flat(99, 250),  // outside the window: dropped
        };
        var kept = StoryboardRenderer.SelectDistinct(grabs, 0, 10, 16, 9);
        Assert.Equal(new[] { 1.0, 3.0, 4.0 }, kept.Select(t => t.Seconds));

        var many = Enumerable.Range(0, 100).ToList();
        var even = StoryboardRenderer.EvenlyDownsample(many, 36);
        Assert.Equal(36, even.Count);
        Assert.Equal(0, even[0]);
        Assert.True(even.Zip(even.Skip(1)).All(p => p.Second > p.First));
    }

    [Theory]
    [InlineData(1920, 1080, 160, 90)]
    [InlineData(1440, 1080, 120, 90)]
    [InlineData(1080, 1920, 51, 90)]
    [InlineData(2560, 1080, 160, 68)]
    public void Fit_KeepsTheShownAspectInsideTheTile(int width, int height, int fitWidth, int fitHeight)
        => Assert.Equal((fitWidth, fitHeight), StoryboardRenderer.Fit(width, height, 160, 90));

    // ------------------------------------------------------------------ helpers

    private static MediaManifestEntry Entry(string id, string path, ClipType type, double duration, bool hasAudio = true) => new()
    {
        Id = id,
        Name = Path.GetFileName(path),
        Type = type,
        Source = MediaSource.External(path),
        Duration = duration,
        HasAudio = hasAudio,
    };

    private static void Session(MediaManifestEntry entry, params Clip[] clips)
    {
        var session = ProjectSession.CreateNew(fps: 30, width: 1920, height: 1080);
        session.Manifest.Entries.Add(entry);
        foreach (var clip in clips)
            session.ActiveTimeline.Tracks[0].Clips.Add(clip);
        ProjectHub.ActiveSession = session;
    }

    private static JsonElement Meta(ToolCallResult result)
    {
        Assert.False(result.IsError, result.Content[0].Text);
        return JsonDocument.Parse(result.Content[0].Text!).RootElement;
    }

    private static TranscriptionResult Relative(params (string Text, double Start, double End)[] rows) => Absolute(rows);

    private static TranscriptionResult Absolute(params (string Text, double Start, double End)[] rows) => new()
    {
        Text = string.Join(" ", rows.Select(r => r.Text)),
        Language = "en",
        Segments = rows.Select(r => new TranscriptionSegment { Text = r.Text, Start = r.Start, End = r.End }).ToList(),
        Words = rows.Select(r => new TranscriptionWord { Text = r.Text, Start = r.Start, End = r.End }).ToList(),
    };

    private string MakeFixture(string name, string generatorArgs)
    {
        var path = Path.Combine(_dir, name);
        var (exit, stderr, _) = Run(FFmpegResolver.GetFFmpegPath(), $"-hide_banner -loglevel error -y {generatorArgs} \"{path}\"");
        Assert.True(exit == 0 && File.Exists(path), $"fixture {name} failed: {stderr}");
        return path;
    }

    private static (int Width, int Height) PngSize(byte[] png)
    {
        Assert.True(png.Length > 24 && png[1] == 'P' && png[2] == 'N' && png[3] == 'G');
        return ((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)),
            (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));
    }

    /// <summary>Decodes the PNG with FFmpeg, independently of how it was written.</summary>
    private byte[] DecodePng(byte[] png, int width, int height)
    {
        var file = Path.Combine(_dir, "grid-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(file, png);
        var (exit, stderr, stdout) = Run(FFmpegResolver.GetFFmpegPath(),
            $"-hide_banner -loglevel error -i \"{file}\" -f rawvideo -pix_fmt rgb24 pipe:1");
        Assert.True(exit == 0, stderr);
        Assert.Equal(width * height * 3, stdout.Length);
        return stdout;
    }

    private static (byte R, byte G, byte B) Pixel(byte[] rgb, int width, int x, int y)
    {
        var p = (y * width + x) * 3;
        return (rgb[p], rgb[p + 1], rgb[p + 2]);
    }

    private static (int Exit, string Stderr, byte[] Stdout) Run(string exe, string args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        process.Start();
        using var stdout = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        copy.GetAwaiter().GetResult();
        return (process.ExitCode, stderr.GetAwaiter().GetResult(), stdout.ToArray());
    }

    private static bool FfmpegAvailable()
    {
        try
        {
            return File.Exists(FFmpegResolver.GetFFmpegPath()) && File.Exists(FFmpegResolver.GetFFprobePath());
        }
        catch
        {
            return false;
        }
    }

    private sealed record ProviderCall(string Path, string? Language, double DurationSeconds);

    /// <summary>Records the file each call is given and measures its length with ffprobe while it exists.</summary>
    private sealed class RecordingProvider(TranscriptionResult relative) : ITranscriptionProvider
    {
        public List<ProviderCall> Calls { get; } = [];

        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public async Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default)
        {
            var info = await new FfmpegMediaProbe().ProbeAsync(mediaPath, cancellationToken).ConfigureAwait(false);
            Calls.Add(new ProviderCall(mediaPath, language, info.DurationSeconds));
            return relative;
        }
    }

    private sealed class RefusingProvider : ITranscriptionProvider
    {
        public TranscriptionProvider Provider => TranscriptionProvider.local;

        public Task<TranscriptionResult> TranscribeAsync(
            string mediaPath, string? language = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("provider must not be called");
    }
}
