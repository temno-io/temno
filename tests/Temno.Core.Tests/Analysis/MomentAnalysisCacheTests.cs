using System.Text.Json;
using Temno.Media.Analysis;
using Xunit;

namespace Temno.Core.Tests.Analysis;

public sealed class MomentAnalysisCacheTests : IDisposable
{
    private readonly string _tempRoot;

    public MomentAnalysisCacheTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "temno-moment-cache-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData(MomentKind.ShotCut, "shot_cut")]
    [InlineData(MomentKind.AudioMoment, "audio_moment")]
    [InlineData(MomentKind.VisualMatch, "visual_match")]
    public void MomentKind_WireStringAndJsonRoundTrip(MomentKind kind, string expectedWire)
    {
        Assert.Equal(expectedWire, kind.ToWireString());
        Assert.True(MomentKindWire.TryParse(expectedWire, out var parsed));
        Assert.Equal(kind, parsed);
        Assert.Equal(kind, MomentKindWire.Parse(expectedWire));

        var moment = new DetectedMoment(
            StartSeconds: 1.5,
            EndSeconds: 3.0,
            PeakSeconds: 2.25,
            Score: 0.87,
            Kind: kind,
            SubKind: MomentSubKinds.HardCut,
            TrackIndex: 1,
            Label: "Test");

        var json = JsonSerializer.Serialize(moment);
        Assert.Contains($"\"kind\":\"{expectedWire}\"", json, StringComparison.Ordinal);
        Assert.Contains("\"trackIndex\":1", json, StringComparison.Ordinal);

        var roundTripped = JsonSerializer.Deserialize<DetectedMoment>(json);
        Assert.Equal(moment, roundTripped);
    }

    [Fact]
    public void DetectedMoment_OmitsNullOptionalFieldsInJson()
    {
        var moment = new DetectedMoment(1.0, 1.0, 1.0, 0.9, MomentKind.ShotCut, MomentSubKinds.HardCut);
        var json = JsonSerializer.Serialize(moment);

        Assert.DoesNotContain("trackIndex", json, StringComparison.Ordinal);
        Assert.DoesNotContain("label", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Cache_SaveAndTryLoad_ReturnsFromCacheTrueAndPreservesResult()
    {
        var cacheDir = Path.Combine(_tempRoot, "cache");
        var mediaFile = Path.Combine(_tempRoot, "clip.bin");
        File.WriteAllBytes(mediaFile, new byte[4096]);

        var cache = new MomentAnalysisCache(cacheDir);
        var fingerprint = MomentAnalysisCache.ComputeFileFingerprint(mediaFile);
        var optionsHash = MomentAnalysisCache.ComputeOptionsHash("sens=0.5|fades=1");

        var original = new MomentDetectionResult(
            MediaRef: "media-1",
            Kind: MomentKind.ShotCut,
            FromCache: false,
            Moments:
            [
                new DetectedMoment(2.0, 2.0, 2.0, 0.92, MomentKind.ShotCut, MomentSubKinds.HardCut, Label: "Hard cut"),
                new DetectedMoment(5.0, 5.8, 5.8, 0.78, MomentKind.ShotCut, MomentSubKinds.FadeOut, Label: "Fade out"),
            ],
            DetectorVersion: ShotCutDetector.DetectorVersion,
            ElapsedMs: 145,
            Notes: "Analyzed 120 frames.");

        cache.Save(fingerprint, MomentKind.ShotCut, ShotCutDetector.DetectorVersion, optionsHash, original);
        Assert.True(cache.MeasureBytes() > 0);

        Assert.True(cache.TryLoad(fingerprint, MomentKind.ShotCut, ShotCutDetector.DetectorVersion, optionsHash, out var loaded));
        Assert.NotNull(loaded);
        Assert.True(loaded.FromCache);
        Assert.Equal("media-1", loaded.MediaRef);
        Assert.Equal(MomentKind.ShotCut, loaded.Kind);
        Assert.Equal(ShotCutDetector.DetectorVersion, loaded.DetectorVersion);
        Assert.Equal(2, loaded.Moments.Count);
        Assert.Equal(original.Moments[0], loaded.Moments[0]);
        Assert.Equal(original.Moments[1], loaded.Moments[1]);
    }

    [Fact]
    public void Cache_InvalidatesOnFileEditDetectorVersionKindOrOptionsChange()
    {
        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "cache"));
        var mediaFile = Path.Combine(_tempRoot, "clip.bin");
        var bytes = new byte[200_000];
        bytes[10] = 1;
        File.WriteAllBytes(mediaFile, bytes);

        var originalMtime = File.GetLastWriteTimeUtc(mediaFile);
        var fp1 = MomentAnalysisCache.ComputeFileFingerprint(mediaFile);
        var opt1 = MomentAnalysisCache.ComputeOptionsHash("opt-a");
        var opt2 = MomentAnalysisCache.ComputeOptionsHash("opt-b");

        var result = new MomentDetectionResult("m1", MomentKind.AudioMoment, false, [], "v1", 10);
        cache.Save(fp1, MomentKind.AudioMoment, "v1", opt1, result);

        // Different kind, version, or options must miss.
        Assert.False(cache.TryLoad(fp1, MomentKind.ShotCut, "v1", opt1, out _));
        Assert.False(cache.TryLoad(fp1, MomentKind.AudioMoment, "v2", opt1, out _));
        Assert.False(cache.TryLoad(fp1, MomentKind.AudioMoment, "v1", opt2, out _));

        // In-place rewrite keeping identical length AND restoring mtime must still invalidate via content hash.
        bytes[10] = 99;
        File.WriteAllBytes(mediaFile, bytes);
        File.SetLastWriteTimeUtc(mediaFile, originalMtime);

        var fp2 = MomentAnalysisCache.ComputeFileFingerprint(mediaFile);
        Assert.NotEqual(fp1, fp2);
        Assert.False(cache.TryLoad(fp2, MomentKind.AudioMoment, "v1", opt1, out _));
    }

    [Fact]
    public void Cache_CorruptedJsonReturnsMissWithoutThrowing()
    {
        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "cache"));
        var fp = MomentAnalysisCache.ComputeCompositeFingerprint(["unit-test"]);
        var opt = MomentAnalysisCache.ComputeOptionsHash("default");

        var path = cache.GetCachePath(fp, MomentKind.VisualMatch, "v1", opt);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ corrupted json !!");

        Assert.False(cache.TryLoad(fp, MomentKind.VisualMatch, "v1", opt, out var loaded));
        Assert.Null(loaded);
    }

    [Fact]
    public void Cache_InvalidateAndClearRemoveEntries()
    {
        var cache = new MomentAnalysisCache(Path.Combine(_tempRoot, "cache"));
        var fp1 = MomentAnalysisCache.ComputeCompositeFingerprint(["a"]);
        var fp2 = MomentAnalysisCache.ComputeCompositeFingerprint(["b"]);
        var opt = MomentAnalysisCache.ComputeOptionsHash("default");

        var res = new MomentDetectionResult("m", MomentKind.ShotCut, false, [], "v1", 5);
        cache.Save(fp1, MomentKind.ShotCut, "v1", opt, res);
        cache.Save(fp2, MomentKind.ShotCut, "v1", opt, res);

        Assert.True(cache.Invalidate(fp1, MomentKind.ShotCut, "v1", opt));
        Assert.False(cache.TryLoad(fp1, MomentKind.ShotCut, "v1", opt, out _));
        Assert.True(cache.TryLoad(fp2, MomentKind.ShotCut, "v1", opt, out _));

        cache.Clear();
        Assert.False(cache.TryLoad(fp2, MomentKind.ShotCut, "v1", opt, out _));
        Assert.Equal(0, cache.MeasureBytes());
    }
}
