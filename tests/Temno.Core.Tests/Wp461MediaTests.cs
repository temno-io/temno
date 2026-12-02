using System.Diagnostics;
using Temno.Core.IO;
using Temno.Core.Models;
using Temno.Media;
using Temno.Media.Audio;
using Temno.Media.Compositing;
using Temno.Media.Export;
using Temno.Media.Playback;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// WP-461: Media &amp; renderer coverage for Clip.Enabled across preview, export, smart render,
/// audio decoding/mixing, VU metering, nested silence scanning, preroll, and timeline waveforms.
/// </summary>
public sealed class Wp461MediaTests
{
    [Fact]
    public async Task VideoClip_Disabled_OmittedFromResolverRendererAndPreview_EnabledRendersNormally()
    {
        var clip = new Clip
        {
            Id = "v1",
            MediaRef = "v1",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = false,
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 2,
            Height = 2,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        var resolver = Resolver(("v1", "/media/v1.mp4"));
        var source = new RecordingFrameSource(("/media/v1.mp4", [220, 40, 80, 255]));

        Assert.Empty(TimelineFrameResolver.Resolve(timeline, 5, resolver));

        using var renderer = new TimelineFrameRenderer(source, resolver, new CpuCompositor());
        var skipped = new List<TimelineFrameRenderer.SkippedLayer>();
        renderer.LayerSkipped += skipped.Add;
        using var disabledFrame = await renderer.RenderAsync(timeline, 5, 2, 2);
        Assert.Null(disabledFrame);
        Assert.Empty(skipped);
        Assert.Equal(0, source.CallCount);

        using var preview = new PreviewFrameProvider(source, resolver);
        Assert.Null(await preview.GetCompositedFrameAsync(timeline, 5));
        Assert.Null(await preview.GetTopMostFrameAsync(timeline, 5));
        Assert.Empty(await preview.GetLayerFramesAsync(timeline, 5));
        Assert.Equal(0, source.CallCount);

        clip.Enabled = true;
        preview.Invalidate();

        Assert.Single(TimelineFrameResolver.Resolve(timeline, 5, resolver));
        using var enabledFrame = await renderer.RenderAsync(timeline, 5, 2, 2);
        Assert.NotNull(enabledFrame);
        Assert.Equal(new byte[] { 220, 40, 80, 255 }, enabledFrame.Data[..4]);

        using var enabledPreview = await preview.GetCompositedFrameAsync(timeline, 5);
        Assert.NotNull(enabledPreview);
        Assert.Equal(new byte[] { 220, 40, 80, 255 }, enabledPreview.Data[..4]);
    }

    [Fact]
    public async Task VideoClip_DisabledOnTopTrack_RevealsLowerTrackAndDoesNotEmitOfflineDiagnostics()
    {
        var disabledTop = new Clip
        {
            Id = "top-offline",
            MediaRef = "missing",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = false,
        };
        var enabledBottom = new Clip
        {
            Id = "bottom",
            MediaRef = "bottom",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = true,
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 2,
            Height = 2,
            Tracks =
            [
                new Track { Type = ClipType.video, Clips = [disabledTop] },
                new Track { Type = ClipType.video, Clips = [enabledBottom] },
            ],
        };
        // "missing" intentionally omitted from resolver to confirm disabled offline clips are silent.
        var resolver = Resolver(("bottom", "/media/bottom.mp4"));
        var source = new RecordingFrameSource(("/media/bottom.mp4", [20, 180, 90, 255]));
        using var renderer = new TimelineFrameRenderer(source, resolver, new CpuCompositor());
        var skipped = new List<TimelineFrameRenderer.SkippedLayer>();
        renderer.LayerSkipped += skipped.Add;

        using var frame = await renderer.RenderAsync(timeline, 10, 2, 2);

        Assert.NotNull(frame);
        Assert.Equal(new byte[] { 20, 180, 90, 255 }, frame.Data[..4]);
        Assert.Empty(skipped);
    }

    [Fact]
    public async Task FadedClip_DisabledAtZeroOpacityFrame_ReturnsNullRatherThanOpaqueBlack()
    {
        var clip = new Clip
        {
            Id = "faded",
            MediaRef = "v1",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 30,
            FadeInFrames = 10,
            Enabled = false,
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 2,
            Height = 2,
            Tracks = [new Track { Type = ClipType.video, Clips = [clip] }],
        };
        var resolver = Resolver(("v1", "/media/v1.mp4"));
        var source = new RecordingFrameSource(("/media/v1.mp4", [200, 200, 200, 255]));
        using var renderer = new TimelineFrameRenderer(source, resolver, new CpuCompositor());

        using var disabledAt0 = await renderer.RenderAsync(timeline, 0, 2, 2);
        Assert.Null(disabledAt0);

        clip.Enabled = true;
        using var enabledAt0 = await renderer.RenderAsync(timeline, 0, 2, 2);
        Assert.NotNull(enabledAt0);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, enabledAt0.Data[..4]);
    }

    [Fact]
    public async Task TextClip_Disabled_ProducesZeroPixels_EnabledDrawsOverCanvas()
    {
        var textClip = new Clip
        {
            Id = "t1",
            MediaType = ClipType.text,
            SourceClipType = ClipType.text,
            TextContent = "HELLO",
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = false,
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 64,
            Height = 32,
            Tracks = [new Track { Type = ClipType.video, Clips = [textClip] }],
        };
        using var renderer = new TimelineFrameRenderer(
            new RecordingFrameSource(), compositor: new CpuCompositor());

        using var disabled = await renderer.RenderAsync(timeline, 5, 64, 32);
        Assert.Null(disabled);

        textClip.Enabled = true;
        using var enabled = await renderer.RenderAsync(timeline, 5, 64, 32);
        Assert.NotNull(enabled);
        Assert.True(HasNonBlackPixel(enabled.Data), "Enabled text clip should draw visible pixels.");
    }

    [Fact]
    public async Task Transition_WithDisabledSide_BypassesBlendRevealsLowerTrackAndKeepsEnabledSide()
    {
        var clipA = new Clip
        {
            Id = "a",
            MediaRef = "a",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = false,
        };
        var clipB = new Clip
        {
            Id = "b",
            MediaRef = "b",
            MediaType = ClipType.video,
            StartFrame = 30,
            DurationFrames = 30,
            Enabled = true,
        };
        var background = new Clip
        {
            Id = "bg",
            MediaRef = "bg",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 60,
            Enabled = true,
        };
        var timeline = new Timeline
        {
            Fps = 30,
            Width = 2,
            Height = 2,
            Tracks =
            [
                new Track { Type = ClipType.video, Clips = [clipA, clipB] },
                new Track { Type = ClipType.video, Clips = [background] },
            ],
            Transitions =
            [
                new Transition
                {
                    Id = "tr1",
                    Type = TransitionType.CrossDissolve,
                    DurationFrames = 10, // active frames [25, 35)
                    ClipIdA = "a",
                    ClipIdB = "b",
                },
            ],
        };
        var resolver = Resolver(
            ("a", "/media/a.mp4"),
            ("b", "/media/b.mp4"),
            ("bg", "/media/bg.mp4"));
        var source = new RecordingFrameSource(
            ("/media/a.mp4", [240, 0, 0, 255]),
            ("/media/b.mp4", [0, 0, 240, 255]),
            ("/media/bg.mp4", [0, 200, 0, 255]));
        using var renderer = new TimelineFrameRenderer(source, resolver, new CpuCompositor());

        // Frame 27 is inside the transition window during disabled clipA's span: must show pure green bg.
        using var duringA = await renderer.RenderAsync(timeline, 27, 2, 2);
        Assert.NotNull(duringA);
        Assert.Equal(new byte[] { 0, 200, 0, 255 }, duringA.Data[..4]);

        // Frame 32 is inside the transition window during enabled clipB's span: must show pure blue clipB.
        using var duringB = await renderer.RenderAsync(timeline, 32, 2, 2);
        Assert.NotNull(duringB);
        Assert.Equal(new byte[] { 0, 0, 240, 255 }, duringB.Data[..4]);

        // Re-enable clipA: frame 30 (midpoint of CrossDissolve) blends red + blue, not pure green or pure blue.
        clipA.Enabled = true;
        using var blended = await renderer.RenderAsync(timeline, 30, 2, 2);
        Assert.NotNull(blended);
        Assert.True(blended.Data[0] > 60 && blended.Data[2] > 60, "Enabled transition should blend A and B.");
    }

    [Fact]
    public async Task NestedSequenceVideo_DisabledCarrierOrDisabledInnerClip_RendersZeroPixels()
    {
        var innerClip = new Clip
        {
            Id = "inner-v",
            MediaRef = "inner-v",
            MediaType = ClipType.video,
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = true,
        };
        var nested = new Timeline
        {
            Id = "T-NEST",
            Fps = 30,
            Width = 2,
            Height = 2,
            Tracks = [new Track { Type = ClipType.video, Clips = [innerClip] }],
        };
        var carrier = new Clip
        {
            Id = "carrier",
            MediaRef = nested.Id,
            MediaType = ClipType.sequence,
            SourceClipType = ClipType.sequence,
            StartFrame = 0,
            DurationFrames = 30,
            Enabled = false,
        };
        var parent = new Timeline
        {
            Id = "T-MAIN",
            Fps = 30,
            Width = 2,
            Height = 2,
            Tracks = [new Track { Type = ClipType.video, Clips = [carrier] }],
        };
        var resolver = Resolver(("inner-v", "/media/inner.mp4"));
        var source = new RecordingFrameSource(("/media/inner.mp4", [100, 150, 200, 255]));
        using var renderer = new TimelineFrameRenderer(
            source, resolver, new CpuCompositor(), timelineLookup: id => id == nested.Id ? nested : null);

        // Disabled carrier => null, zero decodes.
        Assert.Null(await renderer.RenderAsync(parent, 5, 2, 2));
        Assert.Equal(0, source.CallCount);

        // Enabled carrier, disabled inner clip => null, zero decodes.
        carrier.Enabled = true;
        innerClip.Enabled = false;
        Assert.Null(await renderer.RenderAsync(parent, 5, 2, 2));
        Assert.Equal(0, source.CallCount);

        // Both enabled => renders inner clip pixels.
        innerClip.Enabled = true;
        using var rendered = await renderer.RenderAsync(parent, 5, 2, 2);
        Assert.NotNull(rendered);
        Assert.Equal(new byte[] { 100, 150, 200, 255 }, rendered.Data[..4]);
    }

    [Fact]
    public async Task SmartRenderAnalyzer_NeverCopiesDisabledClip_AndIgnoresDisabledTextOrTransitions()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var clipPath = Path.Combine(tempDir, "clip.mp4");
            File.WriteAllBytes(clipPath, []);

            var clip = new Clip
            {
                Id = "v1",
                MediaRef = "v1",
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 60,
                Enabled = false,
            };
            var disabledText = new Clip
            {
                Id = "txt",
                MediaType = ClipType.text,
                SourceClipType = ClipType.text,
                TextContent = "Title",
                StartFrame = 0,
                DurationFrames = 60,
                Enabled = false,
            };
            var timeline = new Timeline
            {
                Fps = 30,
                Width = 1920,
                Height = 1080,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [disabledText] },
                    new Track { Type = ClipType.video, Clips = [clip] },
                ],
            };
            var resolver = Resolver(("v1", clipPath));
            var probe = new StubVideoStreamProbe(CreateMatchingStreamInfo());
            var analyzer = new SmartRenderAnalyzer(probe, resolver);

            // Disabled video clip must NEVER stream-copy.
            var disabledPlan = await analyzer.AnalyzeAsync(timeline, VideoCodec.H264, 1920, 1080, 60);
            Assert.False(disabledPlan.HasCopySegments);
            Assert.All(disabledPlan.Segments, s => Assert.Equal(SmartRenderSegmentKind.Encode, s.Kind));

            // Enable video clip while text clip stays disabled: smart render sees clean copy segment.
            clip.Enabled = true;
            var withDisabledText = await analyzer.AnalyzeAsync(timeline, VideoCodec.H264, 1920, 1080, 60);
            Assert.True(withDisabledText.HasCopySegments);

            // Enable text clip: smart render must fall back to Encode.
            disabledText.Enabled = true;
            var withEnabledText = await analyzer.AnalyzeAsync(timeline, VideoCodec.H264, 1920, 1080, 60);
            Assert.False(withEnabledText.HasCopySegments);

            // Transition with a disabled predecessor must not mark enabled ClipB frames as "transition active".
            disabledText.Enabled = false;
            var disabledPrev = new Clip
            {
                Id = "v0",
                MediaRef = "v1",
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 30,
                Enabled = false,
            };
            clip.StartFrame = 30;
            clip.DurationFrames = 60;
            timeline.Tracks[1].Clips = [disabledPrev, clip];
            timeline.Transitions =
            [
                new Transition
                {
                    Id = "tr-disabled-a",
                    Type = TransitionType.CrossDissolve,
                    DurationFrames = 20, // overlaps [20, 40), first 10 frames of clip at [30, 40)
                    ClipIdA = disabledPrev.Id,
                    ClipIdB = clip.Id,
                },
            ];
            var withDisabledTransition = await analyzer.AnalyzeAsync(timeline, VideoCodec.H264, 1920, 1080, 90);
            var copySeg = Assert.Single(withDisabledTransition.Segments, s => s.Kind == SmartRenderSegmentKind.Copy);
            Assert.Equal(30, copySeg.StartFrame);
            Assert.Equal(60, copySeg.FrameCount);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task AudioDecoderAndMixer_DisabledClip_ProducesZeroPcmAndZeroDiagnostics()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var audioPath = Path.Combine(tempDir, "voice.wav");
            File.WriteAllBytes(audioPath, [1, 2, 3, 4]);

            var disabledClip = new Clip
            {
                Id = "a-disabled",
                MediaRef = "a-disabled",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 10,
                Volume = 1.0,
                Enabled = false,
            };
            var offlineDisabled = new Clip
            {
                Id = "a-offline-disabled",
                MediaRef = "missing-audio",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 10,
                DurationFrames = 10,
                Volume = 1.0,
                Enabled = false,
            };
            var timeline = new Timeline
            {
                Fps = 10,
                Tracks = [new Track { Type = ClipType.audio, Clips = [disabledClip, offlineDisabled] }],
            };

            var source = new RecordingAudioSource(0.75f);
            var decoder = new TimelineAudioDecoder(source);
            var decoded = await decoder.DecodeAsync(
                timeline,
                id => id == "a-disabled" ? audioPath : null,
                sampleRate: 100,
                channelCount: 2);

            Assert.Empty(decoded.Segments);
            Assert.Empty(decoded.Diagnostics);
            Assert.Equal(0, source.CallCount);

            var program = decoded.Mix(timeline);
            Assert.All(program.Samples, s => Assert.Equal(0f, s));

            // Defensive AudioMixer & TimelineExporter.MixAudioChunk guard even if a caller passes a disabled segment directly.
            var directSegment = new AudioClipSegment(disabledClip, Enumerable.Repeat(0.75f, 200).ToArray());
            var directMixed = AudioMixer.Mix([directSegment], 0, 10, timeline.Rate, 100, 2);
            Assert.All(directMixed, s => Assert.Equal(0f, s));
            var exportChunk = TimelineExporter.MixAudioChunk([directSegment], 0, 10, timeline.Rate, 100, 2);
            Assert.All(exportChunk, s => Assert.Equal(0f, s));

            // Re-enabling decodes and mixes non-zero PCM.
            disabledClip.Enabled = true;
            var enabledDecoded = await decoder.DecodeAsync(
                timeline,
                id => id == "a-disabled" ? audioPath : null,
                sampleRate: 100,
                channelCount: 2);
            Assert.Single(enabledDecoded.Segments);
            Assert.Empty(enabledDecoded.Diagnostics);
            var enabledProgram = enabledDecoded.Mix(timeline);
            Assert.Contains(enabledProgram.Samples, s => Math.Abs(s) > 0.5f);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task AudioDecoder_LinkedNestedCarrier_DisabledAudioCarrierSilencesGroup()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var audioPath = Path.Combine(tempDir, "inner.wav");
            File.WriteAllBytes(audioPath, [1, 2, 3, 4]);

            var nested = new Timeline
            {
                Id = "T-NEST",
                Fps = 10,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.audio,
                        Clips =
                        [
                            new Clip
                            {
                                Id = "inner-a",
                                MediaRef = "inner-a",
                                MediaType = ClipType.audio,
                                SourceClipType = ClipType.audio,
                                StartFrame = 0,
                                DurationFrames = 10,
                                Volume = 1.0,
                            },
                        ],
                    },
                ],
            };
            var videoCarrier = new Clip
            {
                Id = "c-video",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "grp1",
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = true,
            };
            var audioCarrier = new Clip
            {
                Id = "c-audio",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "grp1",
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = false,
            };
            var parent = new Timeline
            {
                Id = "T-MAIN",
                Fps = 10,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [videoCarrier] },
                    new Track { Type = ClipType.audio, Clips = [audioCarrier] },
                ],
            };

            var source = new RecordingAudioSource(0.8f);
            var decoder = new TimelineAudioDecoder(source);
            var decoded = await decoder.DecodeAsync(
                parent,
                id => id == "inner-a" ? audioPath : null,
                sampleRate: 100,
                channelCount: 2,
                timelineLookup: id => id == nested.Id ? nested : null);

            Assert.Empty(decoded.Segments);
            Assert.Equal(0, source.CallCount);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task AudioDecoder_NestedSequence_DisabledCarrierOrDisabledInnerClip_ProducesSilence()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var audioPath = Path.Combine(tempDir, "inner.wav");
            File.WriteAllBytes(audioPath, [1, 2, 3, 4]);

            var innerDisabled = new Clip
            {
                Id = "inner-off",
                MediaRef = "inner-a",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 10,
                Volume = 1.0,
                Enabled = true,
            };
            var nested = new Timeline
            {
                Id = "T-NEST-SINGLE",
                Fps = 10,
                Tracks = [new Track { Type = ClipType.audio, Clips = [innerDisabled] }],
            };
            var carrier = new Clip
            {
                Id = "carrier-only",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = false,
            };
            var parent = new Timeline
            {
                Id = "T-MAIN-SINGLE",
                Fps = 10,
                Tracks = [new Track { Type = ClipType.video, Clips = [carrier] }],
            };

            var source = new RecordingAudioSource(0.7f);
            var decoder = new TimelineAudioDecoder(source);

            // Disabled carrier => silent, zero decodes.
            var disabledCarrier = await decoder.DecodeAsync(
                parent, id => id == "inner-a" ? audioPath : null, sampleRate: 100, channelCount: 2,
                timelineLookup: id => id == nested.Id ? nested : null);
            Assert.Empty(disabledCarrier.Segments);
            Assert.Equal(0, source.CallCount);

            // Enabled carrier, disabled inner clip => silent, zero decodes.
            carrier.Enabled = true;
            innerDisabled.Enabled = false;
            var disabledInner = await decoder.DecodeAsync(
                parent, id => id == "inner-a" ? audioPath : null, sampleRate: 100, channelCount: 2,
                timelineLookup: id => id == nested.Id ? nested : null);
            Assert.Empty(disabledInner.Segments);
            Assert.Equal(0, source.CallCount);

            // Both enabled => audible non-zero PCM.
            innerDisabled.Enabled = true;
            var bothEnabled = await decoder.DecodeAsync(
                parent, id => id == "inner-a" ? audioPath : null, sampleRate: 100, channelCount: 2,
                timelineLookup: id => id == nested.Id ? nested : null);
            Assert.Single(bothEnabled.Segments);
            Assert.Contains(bothEnabled.Mix(parent).Samples, s => Math.Abs(s) > 0.5f);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task LevelSampler_NestedSilenceScanner_Preroll_AndWaveformSampler_RespectEnabledSemantics()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var audioPath = Path.Combine(tempDir, "audio.wav");
            var videoPath = Path.Combine(tempDir, "video.mp4");
            File.WriteAllBytes(audioPath, [1, 2, 3, 4]);
            File.WriteAllBytes(videoPath, [1, 2, 3, 4]);

            // 1. TimelineAudioLevelSampler: disabled audio clip meters (0, 0) without decoding.
            var audioClip = new Clip
            {
                Id = "a1",
                MediaRef = "a1",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 30,
                Volume = 1.0,
                Enabled = false,
            };
            var audioTimeline = new Timeline
            {
                Fps = 30,
                Tracks = [new Track { Type = ClipType.audio, Clips = [audioClip] }],
            };
            var audioSource = new RecordingAudioSource(0.6f);
            var sampler = new TimelineAudioLevelSampler(audioSource);

            var disabledPeak = await sampler.SampleAsync(
                audioTimeline, id => id == "a1" ? audioPath : null, frame: 5, active: true, force: true);
            Assert.Equal((0f, 0f), disabledPeak);
            Assert.Equal(0, audioSource.CallCount);

            audioClip.Enabled = true;
            var enabledPeak = await sampler.SampleAsync(
                audioTimeline, id => id == "a1" ? audioPath : null, frame: 5, active: true, force: true);
            Assert.True(enabledPeak.Left > 0.5f && enabledPeak.Right > 0.5f);

            // 2. WaveformSampler: MUST still sample peaks for disabled clips so dimmed timeline waveforms draw.
            audioClip.Enabled = false;
            var envelope = new WaveformEnvelope(Enumerable.Repeat(0.8f, 200).ToArray(), 200);
            var columns = WaveformSampler.SampleVisibleColumns(
                audioClip, fps: 30, envelope, pixelsPerFrame: 2.0, visibleStartContentX: 0, visibleEndContentX: 60, columnCount: 8);
            Assert.All(columns, p => Assert.True(p > 0.7f));

            // 3. NestedSilenceScanner: skips disabled carriers and disabled inner clips.
            var innerAudio = new Clip
            {
                Id = "inner-a",
                MediaRef = "inner-a",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 60,
                Enabled = true,
            };
            var nested = new Timeline
            {
                Id = "T-NEST",
                Fps = 30,
                Tracks = [new Track { Type = ClipType.audio, Clips = [innerAudio] }],
            };
            var carrier = new Clip
            {
                Id = "carrier",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                StartFrame = 0,
                DurationFrames = 60,
                Enabled = false,
            };
            var nestedParent = new Timeline
            {
                Id = "T-PARENT",
                Fps = 30,
                Tracks = [new Track { Type = ClipType.video, Clips = [carrier] }],
            };

            Assert.Empty(NestedSilenceScanner.Plan(nestedParent, id => id == nested.Id ? nested : null, _ => audioPath));
            carrier.Enabled = true;
            innerAudio.Enabled = false;
            Assert.Empty(NestedSilenceScanner.Plan(nestedParent, id => id == nested.Id ? nested : null, _ => audioPath));
            innerAudio.Enabled = true;
            Assert.Single(NestedSilenceScanner.Plan(nestedParent, id => id == nested.Id ? nested : null, _ => audioPath));

            // 4. PlaybackPreroll: skips disabled clips and disabled transition leads.
            var disabledUpcoming = new Clip
            {
                Id = "v-disabled",
                MediaRef = "v-disabled",
                MediaType = ClipType.video,
                StartFrame = 10,
                DurationFrames = 30,
                Enabled = false,
            };
            var enabledUpcoming = new Clip
            {
                Id = "v-enabled",
                MediaRef = "v-enabled",
                MediaType = ClipType.video,
                StartFrame = 40,
                DurationFrames = 30,
                Enabled = true,
            };
            var prerollTimeline = new Timeline
            {
                Fps = 30,
                Tracks = [new Track { Type = ClipType.video, Clips = [disabledUpcoming, enabledUpcoming] }],
                Transitions =
                [
                    new Transition
                    {
                        Id = "tr",
                        Type = TransitionType.CrossDissolve,
                        DurationFrames = 20,
                        ClipIdA = disabledUpcoming.Id,
                        ClipIdB = enabledUpcoming.Id,
                    },
                ],
            };
            var resolver = Resolver(("v-disabled", videoPath), ("v-enabled", videoPath));
            var targets = PlaybackPreroll.Plan(prerollTimeline, frame: 0, lookaheadFrames: 50, resolver);
            var singleTarget = Assert.Single(targets);
            // Only enabledUpcoming is planned, and at frame 40 (no transition lead while clipA is disabled).
            Assert.Equal(40, singleTarget.NeededAtFrame);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task ExportAsync_AllAudioDisabled_ExportsVideoOnlyAndDisabledVideoSegmentRendersBlack()
    {
        if (!IsFfmpegAvailable()) return;

        var tempDir = CreateTempDirectory();
        try
        {
            var tonePath = Path.Combine(tempDir, "tone.wav");
            var outputPath = Path.Combine(tempDir, "export-disabled.mp4");
            await RunFfmpegAsync($"-y -f lavfi -i sine=frequency=880:sample_rate=48000:duration=1 -ac 2 -c:a pcm_f32le \"{tonePath}\"");

            var enabledVideo = new Clip
            {
                Id = "v-on",
                MediaRef = "v-on",
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = true,
            };
            var disabledVideo = new Clip
            {
                Id = "v-off",
                MediaRef = "v-off",
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 10,
                DurationFrames = 10,
                Enabled = false,
            };
            var disabledAudio = new Clip
            {
                Id = "a-off",
                MediaRef = "tone",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 20,
                Volume = 1.0,
                Enabled = false,
            };
            var timeline = new Timeline
            {
                Fps = 10,
                Width = 64,
                Height = 64,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [enabledVideo, disabledVideo] },
                    new Track { Type = ClipType.audio, Clips = [disabledAudio] },
                ],
            };
            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "v-on", Type = ClipType.video, Source = MediaSource.External(tonePath) },
                    new MediaManifestEntry { Id = "v-off", Type = ClipType.video, Source = MediaSource.External(tonePath) },
                    new MediaManifestEntry { Id = "tone", Type = ClipType.audio, Source = MediaSource.External(tonePath) },
                ],
            };
            var resolver = new MediaResolver(() => manifest, () => null);
            var frameSource = new SolidColorFrameSource(64, 64, [235, 30, 30, 255]);
            using var exporter = new TimelineExporter(new CpuCompositor(), frameSource, resolver)
            {
                DisableSmartRender = true,
            };

            await exporter.ExportAsync(timeline, new ExportPreset("test"), outputPath);

            var probe = await new FfmpegMediaProbe().ProbeAsync(outputPath);
            Assert.True(probe.HasVideo);
            Assert.False(probe.HasAudio, "All audio clips were disabled, so export must omit the audio stream.");
            Assert.Empty(exporter.LastVideoDiagnostics);
            Assert.Empty(exporter.LastAudioDiagnostics);

            // Decode exported frames: first half (enabled clip) is red, second half (disabled clip) is black.
            var frameProbeSource = new FfmpegFrameSource();
            using var firstHalf = await frameProbeSource.GetFrameAsync(outputPath, 0.3);
            using var secondHalf = await frameProbeSource.GetFrameAsync(outputPath, 1.5);
            Assert.True(MeanChannel(firstHalf, 0) > 150, "Enabled clip frames must export red pixels.");
            Assert.True(MeanChannel(secondHalf, 0) < 20 && MeanChannel(secondHalf, 1) < 20 && MeanChannel(secondHalf, 2) < 20,
                "Disabled clip frames must export black (zero clip pixels).");
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task ExportAsync_MixedEnabledAndDisabledAudio_MuxesOnlyEnabledClipAudio()
    {
        if (!IsFfmpegAvailable()) return;

        var tempDir = CreateTempDirectory();
        try
        {
            var tonePath = Path.Combine(tempDir, "tone.wav");
            var outputPath = Path.Combine(tempDir, "export-mixed-audio.mp4");
            await RunFfmpegAsync($"-y -f lavfi -i sine=frequency=880:sample_rate=48000:duration=2 -ac 2 -c:a pcm_f32le \"{tonePath}\"");

            var video = new Clip
            {
                Id = "v1",
                MediaRef = "v1",
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 20,
                Enabled = true,
            };
            var disabledAudio = new Clip
            {
                Id = "a-off",
                MediaRef = "tone",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 10,
                Volume = 1.0,
                Enabled = false,
            };
            var enabledAudio = new Clip
            {
                Id = "a-on",
                MediaRef = "tone",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 10,
                DurationFrames = 10,
                Volume = 1.0,
                Enabled = true,
            };
            var timeline = new Timeline
            {
                Fps = 10,
                Width = 64,
                Height = 64,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [video] },
                    new Track { Type = ClipType.audio, Clips = [disabledAudio, enabledAudio] },
                ],
            };
            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "v1", Type = ClipType.video, Source = MediaSource.External(tonePath) },
                    new MediaManifestEntry { Id = "tone", Type = ClipType.audio, Source = MediaSource.External(tonePath) },
                ],
            };
            var resolver = new MediaResolver(() => manifest, () => null);
            using var exporter = new TimelineExporter(
                new CpuCompositor(), new SolidColorFrameSource(64, 64, [40, 120, 200, 255]), resolver)
            {
                DisableSmartRender = true,
            };

            await exporter.ExportAsync(timeline, new ExportPreset("test"), outputPath);

            var probe = await new FfmpegMediaProbe().ProbeAsync(outputPath);
            Assert.True(probe.HasVideo);
            Assert.True(probe.HasAudio);

            var decoded = await new FfmpegAudioSource().ReadAudioAsync(outputPath, 48_000, 2);
            var firstHalfPeak = Peak(decoded.Samples, 0.15, 0.75, decoded.ChannelCount, decoded.SampleRate);
            var secondHalfPeak = Peak(decoded.Samples, 1.25, 1.85, decoded.ChannelCount, decoded.SampleRate);
            Assert.True(secondHalfPeak > 0.05f, "Enabled second audio clip should be audible in export.");
            Assert.True(firstHalfPeak < secondHalfPeak * 0.05f, "Disabled first audio clip must export as silence.");
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task ExportAsync_NestedSequenceAudioCarrierWithAllChildAudioDisabled_ExportsVideoOnly_AndStillFailsOnOfflineChildAudio()
    {
        if (!IsFfmpegAvailable()) return;

        var tempDir = CreateTempDirectory();
        try
        {
            var tonePath = Path.Combine(tempDir, "tone.wav");
            var missingAudioPath = Path.Combine(tempDir, "missing-tone.wav");
            var videoOnlyOutput = Path.Combine(tempDir, "nested-disabled-audio.mp4");
            var offlineOutput = Path.Combine(tempDir, "nested-offline-audio.mp4");
            await RunFfmpegAsync($"-y -f lavfi -i sine=frequency=880:sample_rate=48000:duration=1 -ac 2 -c:a pcm_f32le \"{tonePath}\"");

            var childVideo = new Clip
            {
                Id = "child-v",
                MediaRef = "child-v",
                MediaType = ClipType.video,
                SourceClipType = ClipType.video,
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = true,
            };
            var childAudio = new Clip
            {
                Id = "child-a",
                MediaRef = "child-a",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 10,
                Volume = 1.0,
                Enabled = false,
            };
            var nested = new Timeline
            {
                Id = "T-NEST-EXPORT",
                Fps = 10,
                Width = 64,
                Height = 64,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [childVideo] },
                    new Track { Type = ClipType.audio, Clips = [childAudio] },
                ],
            };
            var videoCarrier = new Clip
            {
                Id = "parent-v-carrier",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "grp-nest",
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = true,
            };
            var audioCarrier = new Clip
            {
                Id = "parent-a-carrier",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "grp-nest",
                StartFrame = 0,
                DurationFrames = 10,
                Enabled = true,
            };
            var parent = new Timeline
            {
                Id = "T-PARENT-EXPORT",
                Fps = 10,
                Width = 64,
                Height = 64,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [videoCarrier] },
                    new Track { Type = ClipType.audio, Clips = [audioCarrier] },
                ],
            };

            var manifest = new MediaManifest
            {
                Entries =
                [
                    new MediaManifestEntry { Id = "child-v", Type = ClipType.video, Source = MediaSource.External(tonePath) },
                    new MediaManifestEntry { Id = "child-a", Type = ClipType.audio, Source = MediaSource.External(missingAudioPath) },
                ],
            };
            var resolver = new MediaResolver(() => manifest, () => null);
            using var exporter = new TimelineExporter(
                new CpuCompositor(),
                new SolidColorFrameSource(64, 64, [20, 180, 90, 255]),
                resolver,
                timelineLookup: id => id == nested.Id ? nested : null)
            {
                DisableSmartRender = true,
            };

            // Enabled parent audio-lane sequence carrier whose child audio is disabled must export video-only.
            await exporter.ExportAsync(parent, new ExportPreset("test"), videoOnlyOutput);

            var probe = await new FfmpegMediaProbe().ProbeAsync(videoOnlyOutput);
            Assert.True(probe.HasVideo);
            Assert.False(probe.HasAudio, "All child audio clips are disabled, so export must omit the audio stream.");
            Assert.Empty(exporter.LastVideoDiagnostics);
            Assert.Empty(exporter.LastAudioDiagnostics);

            // Re-enabling the offline child audio clip must still fail loudly instead of silently exporting silence.
            childAudio.Enabled = true;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => exporter.ExportAsync(parent, new ExportPreset("test"), offlineOutput));
            Assert.Contains("Audio export has no usable source audio", ex.Message);
            Assert.Contains(exporter.LastAudioDiagnostics, d => d.Reason.Contains("offline", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public async Task LinkedNestedCarrier_DisabledAudioCarrier_SilencesLevelSamplerAndNestedSilenceScanner()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var audioPath = Path.Combine(tempDir, "inner.wav");
            File.WriteAllBytes(audioPath, [1, 2, 3, 4]);

            var innerAudio = new Clip
            {
                Id = "inner-a",
                MediaRef = "inner-a",
                MediaType = ClipType.audio,
                SourceClipType = ClipType.audio,
                StartFrame = 0,
                DurationFrames = 60,
                Volume = 1.0,
                Enabled = true,
            };
            var nested = new Timeline
            {
                Id = "T-NEST-LINKED",
                Fps = 30,
                Tracks = [new Track { Type = ClipType.audio, Clips = [innerAudio] }],
            };
            var videoCarrier = new Clip
            {
                Id = "c-vid",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "grp-linked",
                StartFrame = 0,
                DurationFrames = 60,
                Volume = 1.0,
                Enabled = true,
            };
            var audioCarrier = new Clip
            {
                Id = "c-aud",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "grp-linked",
                StartFrame = 0,
                DurationFrames = 60,
                Volume = 0.5,
                Enabled = false,
            };
            var parent = new Timeline
            {
                Id = "T-PARENT-LINKED",
                Fps = 30,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [videoCarrier] },
                    new Track { Type = ClipType.audio, Clips = [audioCarrier] },
                ],
            };
            Func<string, Timeline?> lookup = id => id == nested.Id ? nested : null;
            Func<string, string?> resolve = id => id == "inner-a" ? audioPath : null;

            // Disabled audio-lane carrier still owns the link group: both VU meter and silence scanner must treat it as silent.
            var audioSource = new RecordingAudioSource(0.8f);
            var sampler = new TimelineAudioLevelSampler(audioSource);
            var disabledPeak = await sampler.SampleAsync(
                parent, resolve, frame: 5, active: true, force: true, timelineLookup: lookup);
            Assert.Equal((0f, 0f), disabledPeak);
            Assert.Equal(0, audioSource.CallCount);
            Assert.Empty(NestedSilenceScanner.Plan(parent, lookup, resolve));

            // Depth-2 parity: outer carrier enabled, inner linked audio carrier disabled => silent in both meter and scanner.
            var midVideoCarrier = new Clip
            {
                Id = "mid-vid",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "mid-grp",
                StartFrame = 0,
                DurationFrames = 60,
                Enabled = true,
            };
            var midAudioCarrier = new Clip
            {
                Id = "mid-aud",
                MediaRef = nested.Id,
                MediaType = ClipType.sequence,
                SourceClipType = ClipType.sequence,
                LinkGroupId = "mid-grp",
                StartFrame = 0,
                DurationFrames = 60,
                Enabled = false,
            };
            var mid = new Timeline
            {
                Id = "T-MID-LINKED",
                Fps = 30,
                Tracks =
                [
                    new Track { Type = ClipType.video, Clips = [midVideoCarrier] },
                    new Track { Type = ClipType.audio, Clips = [midAudioCarrier] },
                ],
            };
            var outer = new Timeline
            {
                Id = "T-OUTER-LINKED",
                Fps = 30,
                Tracks =
                [
                    new Track
                    {
                        Type = ClipType.video,
                        Clips =
                        [
                            new Clip
                            {
                                Id = "outer-carrier",
                                MediaRef = mid.Id,
                                MediaType = ClipType.sequence,
                                SourceClipType = ClipType.sequence,
                                StartFrame = 0,
                                DurationFrames = 60,
                                Enabled = true,
                            },
                        ],
                    },
                ],
            };
            Func<string, Timeline?> deepLookup = id => id == mid.Id ? mid : id == nested.Id ? nested : null;
            var deepPeak = await sampler.SampleAsync(
                outer, resolve, frame: 5, active: true, force: true, timelineLookup: deepLookup);
            Assert.Equal((0f, 0f), deepPeak);
            Assert.Equal(0, audioSource.CallCount);
            Assert.Empty(NestedSilenceScanner.Plan(outer, deepLookup, resolve));

            // Re-enable the audio-lane carrier: audio carrier speaks (volume 0.5 -> ~0.4 peak, not 0.8), and planner emits 1 entry on track 1.
            audioCarrier.Enabled = true;
            var enabledPeak = await sampler.SampleAsync(
                parent, resolve, frame: 5, active: true, force: true, timelineLookup: lookup);
            Assert.InRange(enabledPeak.Left, 0.35f, 0.45f);
            Assert.InRange(enabledPeak.Right, 0.35f, 0.45f);
            var planned = Assert.Single(NestedSilenceScanner.Plan(parent, lookup, resolve));
            Assert.Equal(1, planned.ParentTrackIndex);
            Assert.Equal(audioCarrier.Id, planned.CarrierClipId);
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    private static MediaResolver Resolver(params (string Id, string Path)[] entries)
    {
        var manifest = new MediaManifest
        {
            Entries = entries.Select(e => new MediaManifestEntry
            {
                Id = e.Id,
                Source = MediaSource.External(e.Path),
            }).ToList(),
        };
        return new MediaResolver(() => manifest, () => null);
    }

    private static bool HasNonBlackPixel(byte[] data)
    {
        for (var i = 0; i + 3 < data.Length; i += 4)
        {
            if (data[i] > 0 || data[i + 1] > 0 || data[i + 2] > 0)
                return true;
        }
        return false;
    }

    private static double MeanChannel(VideoFrame frame, int channel)
    {
        long sum = 0;
        var count = frame.Width * frame.Height;
        for (var i = channel; i < count * 4; i += 4)
            sum += frame.Data[i];
        return count == 0 ? 0 : (double)sum / count;
    }

    private static float Peak(float[] interleaved, double startSec, double endSec, int channels, int sampleRate)
    {
        var s0 = Math.Max(0, (int)(startSec * sampleRate) * channels);
        var s1 = Math.Min(interleaved.Length, (int)(endSec * sampleRate) * channels);
        var peak = 0f;
        for (var i = s0; i < s1; i++)
            peak = Math.Max(peak, Math.Abs(interleaved[i]));
        return peak;
    }

    private static VideoStreamInfo CreateMatchingStreamInfo()
    {
        IReadOnlyList<double> keyframes = [0.0, 1.0, 2.0];
        return new(
            CodecName: "h264",
            Profile: "High",
            Width: 1920,
            Height: 1080,
            PixelFormat: "yuv420p",
            FrameRate: 30.0,
            ColorPrimaries: "bt709",
            ColorTransfer: "bt709",
            ColorSpace: "bt709",
            ColorRange: "tv",
            KeyframeSeconds: keyframes,
            Packets: SmartRenderPacketTables.ClosedGops(keyframes, endSeconds: 3.0, fps: 30, bFrames: 0),
            ContainerFormat: "mov,mp4,m4a,3gp,3g2,mj2");
    }

    private static bool IsFfmpegAvailable()
    {
        try
        {
            var path = FFmpegResolver.GetFFmpegPath();
            return !string.IsNullOrWhiteSpace(path);
        }
        catch
        {
            return false;
        }
    }

    private static async Task RunFfmpegAsync(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FFmpegResolver.GetFFmpegPath(),
            Arguments = arguments,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg failed ({proc.ExitCode}): {stderr}");
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"temno_wp461_media_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class RecordingFrameSource(params (string Path, byte[] Rgba)[] map) : IFrameSource
    {
        private readonly Dictionary<string, byte[]> _colors = map.ToDictionary(x => x.Path, x => x.Rgba, StringComparer.OrdinalIgnoreCase);

        public int CallCount { get; private set; }

        public Task<VideoFrame> GetFrameAsync(string mediaPath, double sourceSeconds, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (!_colors.TryGetValue(mediaPath, out var rgba))
                throw new FileNotFoundException("Not found", mediaPath);
            var data = new byte[2 * 2 * 4];
            for (var i = 0; i < data.Length; i += 4)
            {
                data[i] = rgba[0];
                data[i + 1] = rgba[1];
                data[i + 2] = rgba[2];
                data[i + 3] = rgba[3];
            }
            return Task.FromResult(new VideoFrame(2, 2, data, "rgba"));
        }
    }

    private sealed class SolidColorFrameSource(int width, int height, byte[] rgba) : IFrameSource
    {
        public Task<VideoFrame> GetFrameAsync(string mediaPath, double sourceSeconds, CancellationToken cancellationToken = default)
        {
            var data = new byte[width * height * 4];
            for (var i = 0; i < data.Length; i += 4)
            {
                data[i] = rgba[0];
                data[i + 1] = rgba[1];
                data[i + 2] = rgba[2];
                data[i + 3] = rgba[3];
            }
            return Task.FromResult(new VideoFrame(width, height, data, "rgba"));
        }
    }

    private sealed class RecordingAudioSource(float constantValue) : IAudioSource
    {
        public int CallCount { get; private set; }

        public Task<AudioBuffer> ReadAudioAsync(
            string mediaPath,
            int sampleRate = 48_000,
            int channelCount = 2,
            double startSeconds = 0,
            double? durationSeconds = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            var seconds = durationSeconds ?? 1.0;
            var sampleFrames = Math.Max(1, (int)Math.Round(seconds * sampleRate, MidpointRounding.AwayFromZero));
            var samples = Enumerable.Repeat(constantValue, sampleFrames * channelCount).ToArray();
            return Task.FromResult(new AudioBuffer(samples, sampleRate, channelCount));
        }
    }

    private sealed class StubVideoStreamProbe(VideoStreamInfo info) : IVideoStreamProbe
    {
        public Task<VideoStreamInfo> ProbeAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(info);
    }
}
