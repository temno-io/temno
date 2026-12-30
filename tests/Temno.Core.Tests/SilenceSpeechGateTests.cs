using Temno.Media.Audio;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// remove_silence must not cut speech. The level-only gate did on quiet recordings, so a cell the voice
/// model calls speech is never quiet, and the quiet level comes from the recording's own speech.
/// </summary>
public sealed class SilenceSpeechGateTests
{
    private const int Rate = SilenceDetector.SampleRate;
    private const int Cell = 512;
    private const double Block = 32 * SilenceDetector.CellDurationSeconds; // 1.024 s
    private const double Pad = SilenceDetectionOptions.DefaultSpeechPaddingSeconds;

    private static float[] Tone(double seconds, double db)
    {
        var amplitude = (float)Math.Pow(10, db / 20);
        var samples = new float[(int)Math.Round(seconds * Rate)];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = amplitude * (float)Math.Sin(2 * Math.PI * 440.0 * i / Rate);
        return samples;
    }

    private static float[] Concat(params float[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>One flag per cell: true for the blocks named speech.</summary>
    private static bool[] Cells(params bool[] blocks) =>
        blocks.SelectMany(speech => Enumerable.Repeat(speech, 32)).ToArray();

    [Fact]
    public void Speech_cells_are_never_quiet_however_low_their_level()
    {
        // Talking at -40 dBFS around a second of nothing: the level gate hears one long silence.
        var samples = Concat(Tone(Block, -40), new float[32 * Cell], Tone(Block, -40));

        var levelOnly = Assert.Single(SilenceDetector.AnalyzeSamples(samples, Rate));
        Assert.Equal(0.0, levelOnly.Start, 9);
        Assert.Equal(3 * Block, levelOnly.End, 9);

        var gated = Assert.Single(SilenceDetector.AnalyzeSamples(samples, Rate, null, Cells(true, false, true)));
        Assert.Equal(Block + Pad, gated.Start, 9);
        Assert.Equal(2 * Block - Pad, gated.End, 9);
    }

    [Theory]
    [InlineData(-20.0, -32.0)]  // 12 dB under the speech
    [InlineData(-5.0, -22.0)]   // never louder than -22
    [InlineData(-35.0, -40.0)]  // never quieter than -40
    public void The_quiet_level_sits_12_dB_under_the_median_speech_peak(double speechDb, double expected)
    {
        double[] peaks = [speechDb + 10, speechDb, speechDb - 10, -50, -50];
        bool[] speech = [true, true, true, false, false];

        Assert.Equal(expected, SilenceDetector.QuietFloorDb(peaks, speech), 9);
    }

    [Fact]
    public void With_no_speech_heard_the_quiet_level_is_the_fixed_one()
    {
        Assert.Equal(SilenceDetector.DefaultThresholdDb,
            SilenceDetector.QuietFloorDb([-10, -45], [false, false]), 9);
    }

    [Fact]
    public void Room_tone_well_under_loud_speech_is_dead_air_though_it_is_over_the_fixed_level()
    {
        // Speech at -6 dBFS, a pause holding room tone at -25 dBFS: over -28, under the derived -22.
        var samples = Concat(Tone(Block, -6), Tone(Block, -25), Tone(Block, -6));

        Assert.Empty(SilenceDetector.AnalyzeSamples(samples, Rate));
        var cut = Assert.Single(SilenceDetector.AnalyzeSamples(samples, Rate, null, Cells(true, false, true)));
        Assert.Equal(Block + Pad, cut.Start, 9);
        Assert.Equal(2 * Block - Pad, cut.End, 9);
    }

    [Fact]
    public void A_sound_close_to_quiet_speech_is_kept()
    {
        // Speech at -30 dBFS, a non-speech sound at -38 dBFS: 8 dB under the speech, over the -40 limit.
        var samples = Concat(Tone(Block, -30), Tone(Block, -38), Tone(Block, -30));

        Assert.Empty(SilenceDetector.AnalyzeSamples(samples, Rate, null, Cells(true, false, true)));
    }

    [Fact]
    public void A_stated_threshold_replaces_the_derived_level_and_speech_stays_protected()
    {
        var samples = Concat(Tone(Block, -30), Tone(Block, -38), Tone(Block, -30));
        var options = new SilenceDetectionOptions { ThresholdDb = -20 };

        var cut = Assert.Single(SilenceDetector.AnalyzeSamples(samples, Rate, options, Cells(true, false, true)));
        Assert.Equal(Block + Pad, cut.Start, 9);
        Assert.Equal(2 * Block - Pad, cut.End, 9);
    }

    [Fact]
    public void Speech_cells_of_the_wrong_length_are_refused()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            SilenceDetector.AnalyzeSamples(new float[10 * Cell], Rate, null, new bool[9]));
        Assert.Contains("Expected 10 speech cells", error.Message);
    }

    [Theory]
    [InlineData(-40.0, 25.0)]   // raised until the loud cells reach -12 dBFS
    [InlineData(-6.0, 1.0)]     // never lowered
    [InlineData(-80.0, 100.0)]  // never raised more than 40 dB
    public void The_voice_model_listens_at_a_normal_level(double toneDb, double expectedGain)
    {
        Assert.Equal(expectedGain, SilenceDetector.ListeningGain(Tone(Block, toneDb), Cell), 2);
    }

    [Fact]
    public void Digital_silence_is_not_raised()
    {
        Assert.Equal(1f, SilenceDetector.ListeningGain(new float[4 * Cell], Cell));
        Assert.Equal(1f, SilenceDetector.ListeningGain([], Cell));
    }

    /// <summary>Runs where the pinned voice model is present (TEMNO_SILERO_VAD_MODEL, or beside the tests).</summary>
    private sealed class VoiceModelFactAttribute : FactAttribute
    {
        public VoiceModelFactAttribute()
        {
            if (!File.Exists(SileroVadModelStore.ModelPath))
                Skip = "Set TEMNO_SILERO_VAD_MODEL to the pinned silero_vad.onnx.";
        }
    }

    private sealed class Recording(float[] samples) : IAudioSource
    {
        public Task<AudioBuffer> ReadAudioAsync(string path, int sampleRate, int channelCount,
            double startSeconds = 0, double? durationSeconds = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AudioBuffer(samples, Rate, channelCount: 1));
    }

    [VoiceModelFact]
    public async Task A_spoken_line_recorded_24_dB_quieter_is_not_cut()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "spoken-line.flac");
        var samples = (await new FfmpegAudioSource().ReadAudioAsync(path, Rate, 1)).Samples;
        var quiet = Array.ConvertAll(samples, s => s * (float)Math.Pow(10, -24 / 20.0));

        // The level gate takes most of the line; that was the defect.
        Assert.True(SilenceDetector.AnalyzeSamples(quiet, Rate).Sum(r => r.End - r.Start) > 2.0);

        Assert.Empty(await new SilenceDetector(new Recording(quiet)).DetectAsync(path));
        Assert.Empty(await new SilenceDetector(new Recording(samples)).DetectAsync(path));
        // The same words are heard at both levels.
        Assert.Equal(SilenceDetector.SpeechCells(samples), SilenceDetector.SpeechCells(quiet));
    }

    [VoiceModelFact]
    public async Task A_pause_between_two_spoken_lines_is_cut_and_the_lines_are_kept()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "spoken-line.flac");
        var line = (await new FfmpegAudioSource().ReadAudioAsync(path, Rate, 1)).Samples;
        var samples = Concat(line, new float[2 * Rate], line);
        var lineSeconds = line.Length / (double)Rate;

        foreach (var gainDb in new[] { 0, -24 })
        {
            var scaled = Array.ConvertAll(samples, s => s * (float)Math.Pow(10, gainDb / 20.0));
            var cut = Assert.Single(await new SilenceDetector(new Recording(scaled)).DetectAsync(path));
            // The cut sits inside the pause, with the pad kept after the first line and before the second.
            Assert.InRange(cut.Start, lineSeconds - 0.4 + Pad, lineSeconds + 0.1 + Pad);
            Assert.InRange(cut.End, lineSeconds + 2 - 0.1 - Pad, lineSeconds + 2 + 0.4 - Pad);
        }
    }
}
