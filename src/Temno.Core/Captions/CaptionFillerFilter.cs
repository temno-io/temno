namespace Temno.Core.Captions;

/// <summary>Match whole hesitation tokens only. Contextual edits belong to Agent Mode.</summary>
internal static class CaptionFillerFilter
{
    private static readonly HashSet<string> Hesitations = new(StringComparer.OrdinalIgnoreCase)
    {
        "um", "uh", "uh-huh", "er", "erm", "ah", "hmm", "mm",
    };

    internal static bool IsFiller(string text)
    {
        var token = text.AsSpan().Trim();
        while (!token.IsEmpty && char.IsPunctuation(token[0])) token = token[1..];
        while (!token.IsEmpty && char.IsPunctuation(token[^1])) token = token[..^1];
        return Hesitations.Contains(token.ToString());
    }

    internal static string FilterText(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(t => !IsFiller(t)));
}
