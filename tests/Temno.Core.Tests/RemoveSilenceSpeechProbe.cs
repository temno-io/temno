using System.Diagnostics;
using System.Globalization;
using System.Text;
using Temno.Media.Audio;
using Temno.Media.Transcription;
using Whisper.net;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// A measurement, not a pass/fail test: where remove_silence's cuts fall on real spoken audio, at
/// several recording levels, for the level-only gate and for the speech-gated detector. Three readings
/// of where the speech is: Silero voice activity, the app's own Whisper words, and a plain Whisper pass
/// over whole 30 s windows that uses neither gate. Runs only when TEMNO_SILENCE_PROBE_MEDIA names the
/// files (';'-separated) and TEMNO_SILENCE_PROBE_OUT a report path; TEMNO_SILERO_VAD_MODEL and
/// TEMNO_WHISPER_MODEL name the models.
/// </summary>
public sealed class RemoveSilenceSpeechProbe
{
    private readonly record struct Span(double Start, double End)
    {
        public double Length => End - Start;
        public double Overlap(Span other) => Math.Max(0, Math.Min(End, other.End) - Math.Max(Start, other.Start));
    }

    private static string Ms(double seconds) =>
        double.IsInfinity(seconds) ? "n/a" : (seconds * 1000).ToString("0", CultureInfo.InvariantCulture);

    private static string F(double value, string format = "0.00") => value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Whisper over whole windows, no voice gate and no level gate: word pieces with their times.</summary>
    private static async Task<List<(string Text, Span Span)>> PlainWhisperAsync(float[] samples)
    {
        var pieces = new List<(string, Span)>();
        using var factory = WhisperFactory.FromPath(Environment.GetEnvironmentVariable("TEMNO_WHISPER_MODEL")!);
        const int window = 30 * SilenceDetector.SampleRate;
        for (var from = 0; from < samples.Length; from += window)
        {
            var length = Math.Min(window, samples.Length - from);
            if (length < SilenceDetector.SampleRate / 2) break;
            using var processor = factory.CreateBuilder().WithLanguage("en").WithTokenTimestamps().Build();
            await foreach (var segment in processor.ProcessAsync(samples.AsMemory(from, length)))
            {
                foreach (var token in segment.Tokens)
                {
                    var text = (token.Text ?? "").Trim();
                    if (text.Length == 0 || text.StartsWith('[') || !text.Any(char.IsLetterOrDigit)) continue;
                    var span = new Span(from / (double)SilenceDetector.SampleRate + token.Start / 100.0,
                        from / (double)SilenceDetector.SampleRate + token.End / 100.0);
                    if (span.Length > 0) pieces.Add((text, span));
                }
            }
        }
        return pieces;
    }

    [Fact]
    public async Task Measure()
    {
        var media = Environment.GetEnvironmentVariable("TEMNO_SILENCE_PROBE_MEDIA");
        var output = Environment.GetEnvironmentVariable("TEMNO_SILENCE_PROBE_OUT");
        if (string.IsNullOrWhiteSpace(media) || string.IsNullOrWhiteSpace(output))
            return;

        using var vad = SileroVoiceActivityDetector.Open();
        Assert.NotNull(vad);
        var report = new StringBuilder();
        var detail = new StringBuilder();
        report.AppendLine(string.Join('\t',
            "file", "seconds", "gainDb", "speechMedianPeakDb", "speechSec", "detector", "quietLevelDb", "cuts", "cutSec",
            "speechInCutsMs", "appWordsCut", "appWords", "plainPiecesCut", "plainPieces",
            "minKeptAfterSpeechMs", "minKeptBeforeSpeechMs", "vadMs"));
        var options = new SilenceDetectionOptions();
        const int rate = SilenceDetector.SampleRate;

        foreach (var path in media.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var samples = (await new FfmpegAudioSource().ReadAudioAsync(path, rate, 1)).Samples;
            var words = (await new WhisperNetTranscriptionProvider().TranscribeAsync(path, "en")).Words
                .Where(w => w.Start is double s && w.End is double e && e > s && !string.IsNullOrWhiteSpace(w.Text))
                .Select(w => (Text: w.Text.Trim(), Span: new Span(w.Start!.Value, w.End!.Value)))
                .ToList();
            var pieces = await PlainWhisperAsync(samples);

            foreach (var gainDb in new[] { 0, -6, -12, -18, -24 })
            {
                var gain = (float)Math.Pow(10, gainDb / 20.0);
                var scaled = Array.ConvertAll(samples, s => s * gain);
                var clock = Stopwatch.StartNew();
                var speech = SilenceDetector.SpeechCells(scaled)!;
                var vadMs = clock.ElapsedMilliseconds;

                // Speech islands as spans, and the median speech-cell peak (what the quiet level is taken from).
                var islands = new List<Span>();
                var speechPeaks = new List<double>();
                for (var c = 0; c < speech.Length; c++)
                {
                    if (!speech[c]) continue;
                    var peak = 0f;
                    for (var i = c * 512; i < Math.Min(scaled.Length, (c + 1) * 512); i++)
                        peak = Math.Max(peak, Math.Abs(scaled[i]));
                    speechPeaks.Add(20 * Math.Log10(Math.Max(peak, 1e-6f)));
                    var start = c * 512 / (double)rate;
                    if (islands.Count > 0 && Math.Abs(islands[^1].End - start) < 1e-9)
                        islands[^1] = islands[^1] with { End = start + 512.0 / rate };
                    else
                        islands.Add(new Span(start, start + 512.0 / rate));
                }
                speechPeaks.Sort();
                var median = speechPeaks.Count == 0 ? double.NaN : speechPeaks[speechPeaks.Count - 1 - speechPeaks.Count / 2];

                foreach (var gated in new[] { false, true })
                {
                    // The tool's own rounding to 30 fps frames, so the cuts are the ones a timeline gets.
                    var cuts = SilenceDetector.AnalyzeSamples(scaled, rate, options, gated ? speech : null)
                        .Select(r => new Span(
                            Math.Round(r.Start * 30, MidpointRounding.AwayFromZero) / 30,
                            Math.Round(r.End * 30, MidpointRounding.AwayFromZero) / 30))
                        .Where(c => c.Length > 0)
                        .ToList();
                    double minTail = double.PositiveInfinity, minHead = double.PositiveInfinity;
                    foreach (var cut in cuts)
                    {
                        // Quiet kept between the last speech before the cut and the cut, and after it.
                        minTail = Math.Min(minTail, islands.Where(i => i.End <= cut.Start + 1e-9)
                            .Select(i => cut.Start - i.End).DefaultIfEmpty(double.PositiveInfinity).Min());
                        minHead = Math.Min(minHead, islands.Where(i => i.Start >= cut.End - 1e-9)
                            .Select(i => i.Start - cut.End).DefaultIfEmpty(double.PositiveInfinity).Min());
                    }
                    // A word or piece is "cut" when a cut takes at least 60 ms and a quarter of it.
                    bool IsCut(Span s) => cuts.Any(c => c.Overlap(s) >= Math.Max(0.06, s.Length / 4));
                    var wordsCut = words.Where(w => IsCut(w.Span)).ToList();
                    var piecesCut = pieces.Where(p => IsCut(p.Span)).ToList();
                    var name = gated ? "speech-gated" : "level-only";
                    var levelDb = gated
                        ? (double.IsNaN(median) ? SilenceDetector.DefaultThresholdDb
                            : Math.Clamp(median - SilenceDetector.SpeechGapDb,
                                SilenceDetector.QuietestQuietFloorDb, SilenceDetector.LoudestQuietFloorDb))
                        : SilenceDetector.DefaultThresholdDb;
                    report.AppendLine(string.Join('\t',
                        Path.GetFileName(path), F(samples.Length / (double)rate, "0.0"), gainDb.ToString(CultureInfo.InvariantCulture),
                        double.IsNaN(median) ? "n/a" : F(median, "0.0"), F(islands.Sum(i => i.Length)),
                        name, F(levelDb, "0.0"), cuts.Count.ToString(CultureInfo.InvariantCulture), F(cuts.Sum(c => c.Length)),
                        Ms(cuts.Sum(c => islands.Sum(c.Overlap))),
                        wordsCut.Count.ToString(CultureInfo.InvariantCulture), words.Count.ToString(CultureInfo.InvariantCulture),
                        piecesCut.Count.ToString(CultureInfo.InvariantCulture), pieces.Count.ToString(CultureInfo.InvariantCulture),
                        Ms(minTail), Ms(minHead), vadMs.ToString(CultureInfo.InvariantCulture)));

                    if (!gated && gainDb != 0) continue;
                    detail.AppendLine($"== {Path.GetFileName(path)} gain {gainDb} dB, {name}, quiet level {F(levelDb, "0.0")} dBFS");
                    foreach (var cut in cuts)
                    {
                        var peak = 0f;
                        for (var i = (int)(cut.Start * rate); i < Math.Min(scaled.Length, (int)(cut.End * rate)); i++)
                            peak = Math.Max(peak, Math.Abs(scaled[i]));
                        var hitWords = words.Where(w => cut.Overlap(w.Span) >= Math.Max(0.06, w.Span.Length / 4))
                            .Select(w => $"{w.Text}[{F(w.Span.Start)}-{F(w.Span.End)}]");
                        var hitPieces = pieces.Where(p => cut.Overlap(p.Span) >= Math.Max(0.06, p.Span.Length / 4))
                            .Select(p => $"{p.Text}[{F(p.Span.Start)}-{F(p.Span.End)}]");
                        detail.AppendLine($"  cut {F(cut.Start)}-{F(cut.End)} peak {F(20 * Math.Log10(Math.Max(peak, 1e-6f)), "0.0")} dBFS"
                            + $" | app words: {string.Join(' ', hitWords)} | plain pieces: {string.Join(' ', hitPieces)}");
                        if (gated)
                        {
                            var near = new Span(cut.Start - 1, cut.End + 1);
                            detail.AppendLine("      speech heard: " + string.Join(' ', islands.Where(i => i.Overlap(near) > 0)
                                .Select(i => $"[{F(i.Start)}-{F(i.End)}]"))
                                + " | app words nearby: " + string.Join(' ', words.Where(w => w.Span.Overlap(near) > 0)
                                    .Select(w => $"{w.Text}[{F(w.Span.Start)}-{F(w.Span.End)}]")));
                        }
                    }
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, report.ToString());
        await File.WriteAllTextAsync(Path.ChangeExtension(output, ".cuts.log"), detail.ToString());
    }
}
