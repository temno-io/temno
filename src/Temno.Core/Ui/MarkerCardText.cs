namespace Temno.Core.Ui;

/// <summary>
/// Names shared by the moment marker writers and text shown by Index → Markers. A detected
/// marker's name, kind, score and note can repeat each other (the MCP writer puts
/// <c>Dissolve · 96% · clip</c> in the note of a marker already named <c>Dissolve</c>, with kind
/// <c>shot_cut</c> and score <c>0.96</c>), so the card hides what another part of it already shows.
/// </summary>
public static class MarkerCardText
{
    /// <summary>The separator the marker writers and the card both use between parts.</summary>
    public const string Separator = " · ";

    private static readonly char[] TimecodeSeparators = [':', ';'];

    /// <summary>Use the timeline header label for a track, or the plain name for a mix or a file.</summary>
    public static string AudioMomentName(string? trackLabel)
        => string.IsNullOrEmpty(trackLabel) ? "Audio moment" : $"Audio moment ({trackLabel})";

    /// <summary>
    /// The kind label for the card's second line, or null when there is none to show: a manual
    /// marker has no kind, and a name that already begins with the kind ("Shot cut",
    /// "Audio moment (A1)", "Visual match") would only repeat it.
    /// </summary>
    public static string? KindLabel(string? name, string? kindDisplayName)
    {
        var kind = kindDisplayName?.Trim();
        if (string.IsNullOrEmpty(kind))
            return null;
        var trimmed = name?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.StartsWith(kind, StringComparison.OrdinalIgnoreCase))
            return null;
        return kind;
    }

    /// <summary>
    /// The note with every <see cref="Separator"/>-delimited part removed that repeats something the
    /// card already shows (the name, a kind label, the score text), and repeated parts collapsed.
    /// Returns null when nothing is left. A note with no separator is kept whole unless it repeats.
    /// </summary>
    public static string? DistinctNote(string? note, params string?[] shownElsewhere)
    {
        if (string.IsNullOrWhiteSpace(note))
            return null;

        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in shownElsewhere)
        {
            var t = value?.Trim();
            if (!string.IsNullOrEmpty(t))
                shown.Add(t);
        }

        var kept = new List<string>();
        foreach (var line in note.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var parts = new List<string>();
            foreach (var raw in line.Split('·'))
            {
                var part = raw.Trim();
                if (part.Length == 0 || shown.Contains(part))
                    continue;
                if (parts.Exists(p => string.Equals(p, part, StringComparison.OrdinalIgnoreCase)))
                    continue;
                parts.Add(part);
            }
            if (parts.Count > 0)
                kept.Add(string.Join(Separator, parts));
        }

        return kept.Count == 0 ? null : string.Join(" ", kept);
    }

    /// <summary>
    /// A range as <c>start – end</c>, with the end shortened to the fields that differ from the start
    /// (always at least seconds and frames): <c>00:00:06:20 – 07:03</c>,
    /// <c>00:00:59:20 – 01:00:03</c>. A point marker (no end, or an end not after the start) is the
    /// start alone. Separators, including a drop-frame <c>;</c>, are kept as written.
    /// </summary>
    public static string FormatRange(string start, string? end)
    {
        if (string.IsNullOrEmpty(end) || string.Equals(start, end, StringComparison.Ordinal))
            return start;
        return $"{start} – {CompactEnd(start, end)}";
    }

    /// <summary>The end timecode with the leading fields it shares with the start removed.</summary>
    public static string CompactEnd(string start, string end)
    {
        var startFields = start.Split(TimecodeSeparators);
        var endFields = end.Split(TimecodeSeparators);
        if (startFields.Length != endFields.Length || endFields.Length < 2)
            return end;

        var keepFrom = endFields.Length - 2;
        for (var i = 0; i < endFields.Length - 2; i++)
        {
            if (!string.Equals(startFields[i], endFields[i], StringComparison.Ordinal))
            {
                keepFrom = i;
                break;
            }
        }

        // Walk the end text to the start of field keepFrom so its own separators survive.
        var offset = 0;
        for (var field = 0; field < keepFrom; field++)
            offset = end.IndexOfAny(TimecodeSeparators, offset) + 1;
        return end[offset..];
    }
}
