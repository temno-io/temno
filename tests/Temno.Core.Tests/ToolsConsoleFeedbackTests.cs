using Temno.Core.Ui;
using Xunit;

namespace Temno.Core.Tests;

public sealed class ToolsConsoleFeedbackTests
{
    [Fact]
    public void SuccessResult_ClosesBannerAndPreservesBody()
    {
        var json = "{\"status\":\"success\",\"undoneAction\":\"apply_color\"}";
        var display = ToolsConsoleFeedback.Classify("undo", isError: false, json);

        Assert.Equal(ToolsResultSeverity.Success, display.Severity);
        Assert.Equal(json, display.BubbleText);
        Assert.False(display.ShowBanner);
        Assert.Null(display.BannerTitle);
    }

    [Fact]
    public void AgentScopedUndoRefusal_IsCalmNoticeWithoutBannerOrErrorPrefix()
    {
        const string raw =
            "Error: The most recent change was made in the editor, not by the assistant — not undoing it. "
            + "The user can undo it in Temno (Ctrl+Z).";

        var display = ToolsConsoleFeedback.Classify("undo", isError: true, raw);

        Assert.Equal(ToolsResultSeverity.Notice, display.Severity);
        Assert.False(display.ShowBanner);
        Assert.Null(display.BannerTitle);
        Assert.Null(display.BannerMessage);
        Assert.StartsWith("The most recent change was made in the editor", display.BubbleText);
        Assert.DoesNotContain("Error:", display.BubbleText);
        Assert.DoesNotContain("Request failed", display.BubbleText);
        Assert.DoesNotContain("Try help", display.BubbleText);
    }

    [Fact]
    public void AgentScopedRedoRefusal_IsCalmNoticeWithoutBanner()
    {
        const string raw =
            "Error: The most recently undone change was made in the editor, not by the assistant — not redoing it. "
            + "The user can redo it in Temno (Ctrl+Y).";

        var display = ToolsConsoleFeedback.Classify("redo", isError: true, raw);

        Assert.Equal(ToolsResultSeverity.Notice, display.Severity);
        Assert.False(display.ShowBanner);
        Assert.StartsWith("The most recently undone change", display.BubbleText);
    }

    [Theory]
    [InlineData("undo", "Error: Nothing to undo.")]
    [InlineData("redo", "Error: Nothing to redo.")]
    [InlineData("export_project", "Not run: Temno's external agent access is set to Read-only inspection.")]
    public void EmptyStackAndPolicyRefusals_AreNoticesWithoutBanner(string tool, string raw)
    {
        var display = ToolsConsoleFeedback.Classify(tool, isError: true, raw);

        Assert.Equal(ToolsResultSeverity.Notice, display.Severity);
        Assert.False(display.ShowBanner);
        Assert.DoesNotContain("Error:", display.BubbleText);
    }

    [Fact]
    public void UnknownTool_ShowsToolCommandErrorWithSyntaxHintAndNoDuplicatePrefix()
    {
        const string raw = "Error: Tool 'bogus_tool' is not implemented yet on Windows.";
        var display = ToolsConsoleFeedback.Classify("bogus_tool", isError: true, raw);

        Assert.Equal(ToolsResultSeverity.Error, display.Severity);
        Assert.True(display.ShowBanner);
        Assert.Equal(ToolsConsoleFeedback.ToolErrorTitle, display.BannerTitle);
        Assert.DoesNotContain("Request failed", display.BannerTitle);
        Assert.DoesNotContain("Error:", display.BubbleText);
        Assert.Contains(ToolsConsoleFeedback.SyntaxHint, display.BannerMessage);
    }

    [Fact]
    public void RuntimeExecutionError_ShowsToolCommandErrorWithoutSyntaxHint()
    {
        const string raw = "Error: Timeline has no content to export.";
        var display = ToolsConsoleFeedback.Classify("export_project", isError: true, raw);

        Assert.Equal(ToolsResultSeverity.Error, display.Severity);
        Assert.True(display.ShowBanner);
        Assert.Equal(ToolsConsoleFeedback.ToolErrorTitle, display.BannerTitle);
        Assert.Equal("Timeline has no content to export.", display.BubbleText);
        Assert.DoesNotContain(ToolsConsoleFeedback.SyntaxHint, display.BannerMessage);
    }

    [Fact]
    public void ParseFailure_ShowsToolCommandErrorWithSyntaxHint()
    {
        var display = ToolsConsoleFeedback.ForParseFailure("Invalid JSON arguments.");

        Assert.Equal(ToolsResultSeverity.Error, display.Severity);
        Assert.True(display.ShowBanner);
        Assert.Equal(ToolsConsoleFeedback.ToolErrorTitle, display.BannerTitle);
        Assert.Contains(ToolsConsoleFeedback.SyntaxHint, display.BannerMessage);
    }
}
