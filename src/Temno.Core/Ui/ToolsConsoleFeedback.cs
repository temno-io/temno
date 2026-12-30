namespace Temno.Core.Ui;

/// <summary>Presentation tone for one Agent → Tools console response.</summary>
public enum ToolsResultSeverity
{
    Success,
    Notice,
    Error,
}

/// <summary>
/// Pure UI presentation decision for a Tools console result. Keeps the MCP wire contract
/// (<c>IsError = true</c>) untouched for external agents while distinguishing intentional
/// editor guards from broken commands in the desktop Tools console.
/// </summary>
public sealed record ToolsResultDisplay(
    ToolsResultSeverity Severity,
    string BubbleText,
    bool ShowBanner,
    string? BannerTitle,
    string? BannerMessage);

public static class ToolsConsoleFeedback
{
    public const string ToolErrorTitle = "Tool command error";
    public const string SyntaxHint = "Try help, or check the tool name and JSON arguments.";

    public static ToolsResultDisplay Classify(string? toolName, bool isError, string? rawBody)
    {
        var body = (rawBody ?? "").Trim();
        if (!isError)
            return new ToolsResultDisplay(ToolsResultSeverity.Success, body, ShowBanner: false, null, null);

        var cleaned = StripLeadingErrorPrefix(body);

        if (IsIntentionalGuardNotice(toolName, cleaned))
            return new ToolsResultDisplay(ToolsResultSeverity.Notice, cleaned, ShowBanner: false, null, null);

        var bubble = string.IsNullOrEmpty(cleaned) ? "Error" : cleaned;
        var cause = bubble.Length > 280 ? bubble[..280] + "…" : bubble;
        var bannerMsg = LooksLikeInvocationSyntaxError(cleaned)
            ? cause + " " + SyntaxHint
            : cause;

        return new ToolsResultDisplay(
            ToolsResultSeverity.Error,
            bubble,
            ShowBanner: true,
            BannerTitle: ToolErrorTitle,
            BannerMessage: bannerMsg);
    }

    public static ToolsResultDisplay ForParseFailure(string? message)
    {
        var cleaned = StripLeadingErrorPrefix((message ?? "").Trim());
        var cause = cleaned.Length > 280 ? cleaned[..280] + "…" : cleaned;
        return new ToolsResultDisplay(
            ToolsResultSeverity.Error,
            cleaned,
            ShowBanner: true,
            BannerTitle: ToolErrorTitle,
            BannerMessage: string.IsNullOrEmpty(cause) ? SyntaxHint : cause + " " + SyntaxHint);
    }

    private static string StripLeadingErrorPrefix(string text)
    {
        var s = text.Trim();
        while (s.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
            s = s["Error:".Length..].TrimStart();
        return s;
    }

    private static bool IsIntentionalGuardNotice(string? toolName, string cleaned)
    {
        if (string.IsNullOrEmpty(cleaned))
            return false;

        // Agent-scoped undo/redo protecting user edits made directly in the editor.
        if (cleaned.Contains("not by the assistant", StringComparison.OrdinalIgnoreCase))
            return true;

        // Empty undo/redo stack when invoking undo or redo.
        if ((string.Equals(toolName, "undo", StringComparison.OrdinalIgnoreCase)
             || string.Equals(toolName, "redo", StringComparison.OrdinalIgnoreCase))
            && (cleaned.StartsWith("Nothing to undo", StringComparison.OrdinalIgnoreCase)
                || cleaned.StartsWith("Nothing to redo", StringComparison.OrdinalIgnoreCase)
                || cleaned.StartsWith("No edits to undo", StringComparison.OrdinalIgnoreCase)
                || cleaned.StartsWith("No edits to redo", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Policy / access-mode / consent refusal from the editor gate.
        if (cleaned.StartsWith("Not run:", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool LooksLikeInvocationSyntaxError(string cleaned)
    {
        if (string.IsNullOrEmpty(cleaned))
            return true;

        return cleaned.Contains("is not implemented", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("unknown tool", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("unknown argument", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("invalid json", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("json", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("must be", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("required", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("parse", StringComparison.OrdinalIgnoreCase);
    }
}
