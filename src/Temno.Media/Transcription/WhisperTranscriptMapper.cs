using Temno.Core.Transcription;
using Temno.Media.Audio;

namespace Temno.Media.Transcription;

/// <summary>Times are seconds relative to the decoded audio window.</summary>
public readonly record struct WhisperMappedToken(string Text, double Start, double End)
{
    public double? DtwTime { get; init; }
}

/// <summary>One Whisper segment plus optional token-level times.</summary>
public sealed class WhisperMappedSegment
{
    public string Text { get; init; } = "";
    public double Start { get; init; }
    public double End { get; init; }
    public IReadOnlyList<WhisperMappedToken> Tokens { get; init; } = [];
}

public static class WhisperTranscriptMapper
{
    public static TranscriptionResult FromSegments(
        IEnumerable<WhisperMappedSegment> segments,
        string? language)
    {
        var result = new TranscriptionResult { Language = language };
        AppendWindow(result, segments, [], 0, 0, double.PositiveInfinity);
        result.Text = string.Join(" ", result.Words.Select(w => w.Text));
        return result;
    }

    internal static void AppendWindow(
        TranscriptionResult result, IEnumerable<WhisperMappedSegment> segments,
        IReadOnlyList<SilenceRange> pauses, double offset, double keepStart, double keepEnd)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var previousEnd = 0.0;
        var pauseIndex = 0;
        foreach (var segment in segments)
        {
            if (!double.IsFinite(segment.Start) || !double.IsFinite(segment.End))
                continue;
            var start = Math.Max(previousEnd, segment.Start);
            var end = segment.End;
            if (end <= start || end <= keepStart || start >= keepEnd)
                continue;
            previousEnd = end;

            var text = TranscriptionSpecials.StripSpecialTokens(segment.Text);
            var words = WordsFromTokens(segment.Tokens, start, end, pauses, ref pauseIndex);
            if (words.Count == 0)
                words = InterpolateWords(text, start, end);

            // Adjacent windows share context. Give the entire word to the window containing its
            // acoustic midpoint, even when its decoder tokens straddle the overlap boundary.
            var first = result.Words.Count;
            foreach (var word in words)
            {
                var mid = (word.Start!.Value + word.End!.Value) / 2;
                if (mid < keepStart || mid >= keepEnd)
                    continue;
                word.Start = offset + Math.Max(keepStart, word.Start.Value);
                word.End = offset + Math.Min(keepEnd, word.End.Value);
                result.Words.Add(word);
            }
            var count = result.Words.Count - first;
            if (count == 0)
                continue;
            result.Segments.Add(new TranscriptionSegment
            {
                Text = count == words.Count && text.Length > 0 ? text
                    : string.Join(" ", result.Words.Skip(first).Select(w => w.Text)),
                Start = offset + Math.Max(keepStart, start),
                End = offset + Math.Min(keepEnd, end),
            });
        }
    }

    public static double CentisecondsToSeconds(long centiseconds) => centiseconds / 100.0;

    public static bool IsSpecialToken(string? text) => TranscriptionSpecials.IsSpecialToken(text);

    private static List<TranscriptionWord> WordsFromTokens(
        IReadOnlyList<WhisperMappedToken> tokens, double segmentStart, double segmentEnd,
        IReadOnlyList<SilenceRange> pauses, ref int pauseIndex)
    {
        var grouped = new List<WhisperMappedToken>();
        foreach (var token in tokens)
        {
            if (IsSpecialToken(token.Text))
                continue;
            var piece = token.Text.Trim().TrimStart('Ġ');
            if (piece.Length == 0)
                continue;
            // Punctuation belongs in the text, but its attention peak can follow a long silence.
            var anchor = token.DtwTime is double t && double.IsFinite(t) && t >= 0
                && piece.Any(char.IsLetterOrDigit) ? token.DtwTime : null;
            if (grouped.Count == 0 || char.IsWhiteSpace(token.Text[0]) || token.Text[0] == 'Ġ')
                grouped.Add(new WhisperMappedToken(piece, token.Start, token.End) { DtwTime = anchor });
            else
            {
                var word = grouped[^1];
                grouped[^1] = word with
                {
                    Text = word.Text + piece,
                    End = token.End > word.End || !double.IsFinite(word.End) ? token.End : word.End,
                    DtwTime = word.DtwTime ?? anchor,
                };
            }
        }

        var words = new List<TranscriptionWord>(grouped.Count);
        if (grouped.Count == 0)
            return words;
        // DTW supplies points. When adjacent words share a peak, divide the time to the next
        // distinct peak between them. Leave room for a word anchored at the segment end.
        var tick = Math.Min(0.01, (segmentEnd - segmentStart) / grouped.Count);
        var starts = new double[grouped.Count + 1];
        starts[^1] = segmentEnd;
        for (var i = 0; i < grouped.Count; i++)
        {
            var word = grouped[i];
            var hint = word.DtwTime ?? word.Start;
            if (!double.IsFinite(hint) || (i > 0 && word.DtwTime is null && hint == 0 && word.End == 0))
                hint = i == 0 ? segmentStart : grouped[i - 1].End;
            starts[i] = Math.Clamp(double.IsFinite(hint) ? hint : segmentStart, segmentStart, segmentEnd - tick);
        }
        for (var first = 0; first < grouped.Count;)
        {
            var after = first + 1;
            while (after < grouped.Count && starts[after] <= starts[first])
                after++;
            var step = (starts[after] - starts[first]) / (after - first);
            for (var i = first + 1; i < after; i++)
                starts[i] = starts[first] + (i - first) * step;
            first = after;
        }

        for (var i = 0; i < grouped.Count; i++)
        {
            var word = grouped[i];
            var start = starts[i];
            var next = starts[i + 1];
            var end = next;
            if (word.DtwTime is null && double.IsFinite(word.End) && word.End > start)
                end = Math.Min(next, word.End);
            if (word.DtwTime.HasValue)
            {
                while (pauseIndex < pauses.Count && pauses[pauseIndex].End <= start)
                    pauseIndex++;
                if (pauseIndex < pauses.Count)
                {
                    var pause = pauses[pauseIndex];
                    if (start < pause.Start)
                        end = Math.Min(end, pause.Start);
                    else if (end > pause.End)
                        start = pause.End;
                }
            }
            words.Add(new TranscriptionWord { Text = word.Text, Start = start, End = end });
        }
        return words;
    }

    private static List<TranscriptionWord> InterpolateWords(string text, double start, double end)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var words = new List<TranscriptionWord>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var t0 = start + (end - start) * i / parts.Length;
            var t1 = start + (end - start) * (i + 1) / parts.Length;
            words.Add(new TranscriptionWord { Text = parts[i], Start = t0, End = t1 });
        }
        return words;
    }
}
