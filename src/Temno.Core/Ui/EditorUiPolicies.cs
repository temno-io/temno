using System.Globalization;
using System.Text;
using Temno.Core.Account;
using Temno.Core.Agent;
using Temno.Core.Models;
using Temno.Environments;

namespace Temno.Core.Ui;

/// <summary>Human-readable labels, accessible names, and tooltips for effect-stack parameter controls.</summary>
public static class EffectParameterLabels
{
    public static string Format(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return "Parameter";

        return key switch
        {
            "ev" => "EV",
            "amount" => "Amount",
            "radius" => "Radius",
            "angle" => "Angle",
            "size" => "Size",
            "intensity" => "Intensity",
            "temperature" => "Temperature",
            "tint" => "Tint",
            "highlights" => "Highlights",
            "shadows" => "Shadows",
            "blacks" => "Blacks",
            "whites" => "Whites",
            "midpoint" => "Midpoint",
            "roundness" => "Roundness",
            "feather" => "Feather",
            "threshold" => "Threshold",
            "warmth" => "Warmth",
            "clarity" => "Clarity",
            "dehaze" => "Dehaze",
            "keyHue" => "Key hue",
            "tolerance" => "Tolerance",
            "softness" => "Softness",
            "spill" => "Spill",
            "lift_x" => "Lift X",
            "lift_y" => "Lift Y",
            "lift_m" => "Lift master",
            "gamma_x" => "Gamma X",
            "gamma_y" => "Gamma Y",
            "gamma_m" => "Gamma master",
            "gain_x" => "Gain X",
            "gain_y" => "Gain Y",
            "gain_m" => "Gain master",
            _ => SplitIdentifier(key),
        };
    }

    public static string SliderAccessibleName(string effectDisplayName, string paramKey)
        => $"{effectDisplayName} {Format(paramKey)}";

    public static string FieldAccessibleName(string effectDisplayName, string paramKey)
        => $"{effectDisplayName} {Format(paramKey)} value";

    public static string SliderTooltip(string effectDisplayName, string paramKey, double min, double max)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{effectDisplayName} — {Format(paramKey)} ({min:0.##} to {max:0.##})");

    private static string SplitIdentifier(string key)
    {
        var sb = new StringBuilder(key.Length + 4);
        var startOfWord = true;
        for (var i = 0; i < key.Length; i++)
        {
            var ch = key[i];
            if (ch is '_' or '-' or '.')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
                startOfWord = true;
                continue;
            }

            if (char.IsUpper(ch) && sb.Length > 0 && sb[^1] != ' ' && !char.IsUpper(key[i - 1]))
                sb.Append(' ');

            sb.Append(sb.Length == 0 ? char.ToUpperInvariant(ch) : startOfWord ? char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch));
            startOfWord = false;
        }
        return sb.Length > 0 ? sb.ToString() : "Parameter";
    }
}

/// <summary>Inspector retiming visibility and target filtering for clip selections.</summary>
public static class InspectorRetimingPolicy
{
    public static bool CanShowSpeed(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return clips.Count > 0 && !clips.Any(c => c.IsAdjustmentLayer) && clips.Any(c => c.SupportsRetiming);
    }

    public static IReadOnlyList<Clip> FilterRetimable(IReadOnlyList<Clip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return clips.Where(c => c.SupportsRetiming).ToList();
    }

    public static IReadOnlyList<string> ResolveSpeedTargets(IReadOnlyList<string> candidateIds, Func<string, Clip?> findClip)
    {
        ArgumentNullException.ThrowIfNull(candidateIds);
        ArgumentNullException.ThrowIfNull(findClip);
        var targets = new List<string>(candidateIds.Count);
        foreach (var id in candidateIds)
        {
            if (findClip(id) is { SupportsRetiming: true })
                targets.Add(id);
        }
        return targets;
    }
}

/// <summary>
/// Thresholds and message composition for turning very long chat pastes into attachment chips
/// so wrapped WinUI text controls stay responsive and never paint blank at the caret.
/// </summary>
public static class LargeDraftPolicy
{
    /// <summary>50 KB UTF-8 ceiling kept well below WinUI TextBox's wrapped-line paint limit.</summary>
    public const int MaxInlineUtf8Bytes = 50 * 1024;

    /// <summary>Line-count ceiling for short-line pastes that can still produce thousands of rows.</summary>
    public const int MaxInlineLines = 1_000;

    public sealed record PastedTextDraft(Guid Id, string Text, int Utf8ByteCount, int LineCount);

    public static bool ShouldAttachAsChip(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        var normalized = text.ReplaceLineEndings("\n");
        if (Encoding.UTF8.GetByteCount(normalized) > MaxInlineUtf8Bytes)
            return true;
        return CountLines(normalized) > MaxInlineLines;
    }

    public static PastedTextDraft CreateAttachment(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalized = text.ReplaceLineEndings("\n");
        return new PastedTextDraft(
            Guid.NewGuid(),
            normalized,
            Encoding.UTF8.GetByteCount(normalized),
            CountLines(normalized));
    }

    public static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                lines++;
        }
        return lines;
    }

    public static string FormatSizeSummary(int utf8Bytes, int lineCount)
    {
        var size = utf8Bytes >= 1024 * 1024
            ? string.Create(CultureInfo.InvariantCulture, $"{utf8Bytes / (1024.0 * 1024.0):0.#} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Round(utf8Bytes / 1024.0, MidpointRounding.AwayFromZero)):N0} KB");
        var lines = lineCount == 1
            ? "1 line"
            : string.Create(CultureInfo.InvariantCulture, $"{lineCount:N0} lines");
        return $"{size} · {lines}";
    }

    public static string ComposeMessage(string? inlineDraft, IReadOnlyList<PastedTextDraft>? attachments)
    {
        var inline = (inlineDraft ?? "").ReplaceLineEndings("\n").Trim();
        if (attachments is not { Count: > 0 })
            return inline;

        if (inline.Length == 0 && attachments.Count == 1)
            return attachments[0].Text;

        var parts = new List<string>(attachments.Count + 1);
        if (inline.Length > 0)
            parts.Add(inline);
        foreach (var attachment in attachments)
        {
            if (!string.IsNullOrEmpty(attachment.Text))
                parts.Add(attachment.Text);
        }
        return string.Join("\n\n", parts);
    }
}

/// <summary>Live hosted credit balance line reflecting active holds and post-settlement availability.</summary>
public static class HostedBalanceLine
{
    public static string Format(
        CreditBalance? balance,
        string? balanceError,
        HostedChatMetadata? hosted,
        (long Low, long High)? draftEstimate)
    {
        var activeHold = hosted is { Terminal: not true, TurnId.Length: > 0, HoldCredits: > 0 }
            ? hosted.HoldCredits.Value
            : 0L;

        string balanceText;
        if (balance is { } credits)
        {
            long available;
            long reserved;
            if (credits.Reserved > 0)
            {
                available = credits.Available;
                reserved = credits.Reserved;
            }
            else if (activeHold > 0 && !credits.OwnerTesting)
            {
                reserved = Math.Min(credits.Available, activeHold);
                available = Math.Max(0, credits.Available - reserved);
            }
            else
            {
                available = credits.Available;
                reserved = 0;
            }

            balanceText = reserved > 0
                ? $"{HostedApiErrors.Credits(available)} credits available ({HostedApiErrors.Credits(reserved)} held)."
                : $"{HostedApiErrors.Credits(available)} credits available.";
        }
        else
        {
            balanceText = balanceError ?? "Balance not loaded yet.";
        }

        if (activeHold == 0 && draftEstimate is { } estimate)
            return $"Est. {HostedEstimate.Range(estimate.Low, estimate.High)} credits. {balanceText}";

        return balanceText;
    }
}

/// <summary>Responsive height budget for the Generation composer inside the Media pane.</summary>
public static class GenerationComposerLayout
{
    public static double ComputeMaxHeight(
        double paneHeight,
        double siblingHeight,
        double reservedLibraryHeight,
        double defaultMaxHeight = 320,
        double minHeight = 140)
    {
        if (!double.IsFinite(paneHeight) || paneHeight <= 0)
            return defaultMaxHeight;

        var safePane = Math.Max(0, Math.Floor(paneHeight));
        var safeSibling = double.IsFinite(siblingHeight) ? Math.Max(0, siblingHeight) : 0;
        var safeLibrary = double.IsFinite(reservedLibraryHeight) ? Math.Max(0, reservedLibraryHeight) : 0;
        var available = Math.Floor(safePane - safeSibling - safeLibrary);
        var floor = Math.Min(minHeight, safePane);
        var ceiling = Math.Min(defaultMaxHeight, safePane);
        if (floor > ceiling)
            return ceiling;
        return Math.Clamp(available, floor, ceiling);
    }
}

/// <summary>Formats the editor OS window title with a Development suffix on non-production builds.</summary>
public static class EditorWindowTitle
{
    public const string DevelopmentSuffix = " — Development";

    public static string Format(string? projectLabel, TemnoEnvironment environment)
    {
        var label = string.IsNullOrWhiteSpace(projectLabel) ? "Temno" : projectLabel.Trim();
        if (environment == TemnoEnvironment.Production)
            return label;
        return label.EndsWith(DevelopmentSuffix, StringComparison.Ordinal)
            ? label
            : label + DevelopmentSuffix;
    }
}
