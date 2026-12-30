using Temno.Core.Export;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media.Export;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ExportRecoveryIdentityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("temno_identity_").FullName;
    private readonly ExportPreset _preset = new("Original", VideoCodec.H265, ExportResolution.R4k, 60);
    private readonly ExportRange _range = new(5, 55);
    private readonly MediaManifest _manifest = new();
    private readonly Timeline _parent = new() { Fps = 60 };
    private readonly Timeline _child = new() { Fps = 60 };
    private readonly Clip _picture = new() { MediaRef = "v", DurationFrames = 60 };
    private readonly Clip _sound = new() { MediaRef = "a", MediaType = ClipType.audio, DurationFrames = 60 };

    public ExportRecoveryIdentityTests()
    {
        _child.Tracks = [new Track { Clips = [_picture] }, new Track { Type = ClipType.audio, Clips = [_sound] }];
        _parent.Tracks = [new Track
        {
            Clips = [new Clip { MediaRef = _child.Id, MediaType = ClipType.sequence, DurationFrames = 60 }],
        }];
        foreach (var clip in new[] { _picture, _sound })
        {
            var path = Path.Combine(_root, clip.MediaRef + ".mp4");
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            _manifest.Entries.Add(new MediaManifestEntry
            {
                Id = clip.MediaRef, Type = clip.MediaType, Source = MediaSource.External(path),
            });
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task<string> Capture(ExportRange? range = null, ExternalMediaAccess? access = null, CancellationToken ct = default)
        => ExportRecoveryIdentity.CaptureAsync(_parent, _preset, range ?? _range,
            new MediaResolver(() => _manifest, () => null, access), id => id == _child.Id ? _child : null, ct);

    [Fact]
    public async Task ReopenAndChangeAudioSettings_PreservesIdentity()
    {
        var package = Path.Combine(_root, "saved.temno");
        _picture.Effects = [new Effect
        {
            Type = "color.exposure", Params = new() { ["value"] = new() { Value = 1 }, ["extra"] = new() { Value = 2 } },
        }];
        var before = await Capture();
        ProjectPackage.Write(package, new ProjectFile { Timelines = [_parent, _child], ActiveTimelineId = _parent.Id }, _manifest);
        var reopened = ProjectPackage.Read(package);
        var timelines = reopened.ProjectFile.Timelines;
        var effect = timelines[1].Tracks[0].Clips[0].Effects!.Single();
        effect.Params = effect.Params.Reverse().ToDictionary();
        var renamed = new ExportPreset("Renamed", VideoCodec.H265, ExportResolution.R4k, 60)
        {
            Audio = new ExportAudioSettings { SampleRate = 44100, Channels = 1, BitrateKbps = 192, TargetLufs = -16, Limiter = false },
        };
        var resolver = new MediaResolver(() => reopened.Manifest!, () => package);
        Assert.Equal(before, await ExportRecoveryIdentity.CaptureAsync(timelines[0], renamed, _range, resolver,
            id => timelines.Single(t => t.Id == id), CancellationToken.None));
    }

    [Fact]
    public async Task NestedPictureOrMixEdit_ChangesIdentity()
    {
        var original = await Capture();
        _picture.Transform.Rotation = 3;
        Assert.NotEqual(original, await Capture());
        _picture.Transform.Rotation = 0;
        _sound.Volume = 0.5;
        Assert.NotEqual(original, await Capture());
        _sound.Volume = 1;
        Assert.Equal(original, await Capture());
        _child.Tracks[1].Muted = true;
        Assert.NotEqual(original, await Capture());
    }

    [Fact]
    public async Task SameCountDifferentRange_FractionalTimingAndDifferentVideoSettings_ChangeIdentity()
    {
        var original = await Capture();
        Assert.NotEqual(original, await Capture(new ExportRange(6, 56)));
        _parent.Rate = new FrameRate(60000, 1001);
        Assert.NotEqual(original, await Capture());
        _parent.Fps = 60;
        _preset.CustomFps = 30;
        Assert.NotEqual(original, await Capture());
        _preset.CustomFps = null;
        _preset.BitrateMbps = 40;
        Assert.NotEqual(original, await Capture());
    }

    [Theory]
    [InlineData("v.mp4")]
    [InlineData("a.mp4")]
    [InlineData("look.cube")]
    public async Task SamePathSizeAndTimestamp_ChangedBytesInvalidateIdentity(string name)
    {
        var path = Path.Combine(_root, name);
        if (name.EndsWith(".cube", StringComparison.Ordinal))
            _picture.Effects = [new Effect { Type = "color.lut", Params = new() { ["path"] = new() { String = path } } }];
        var data = new byte[2 * 1024 * 1024];
        File.WriteAllBytes(path, data);
        var timestamp = File.GetLastWriteTimeUtc(path);
        var original = await Capture();
        data[712345] = 1;
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.NotEqual(original, await Capture());
    }

    [Fact]
    public async Task GrantLossMissingMediaAndCancellation_RefuseToMintIdentity()
    {
        var blocked = ExternalMediaAccess.Restricted(() => null, []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture(access: blocked));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Capture(ct: new CancellationToken(true)));
        File.Delete(Path.Combine(_root, "a.mp4"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Capture());
        _parent.Tracks[0].Clips[0].MediaRef = "missing-sequence";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture());
    }
}
