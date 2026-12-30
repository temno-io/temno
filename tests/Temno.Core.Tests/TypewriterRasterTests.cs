using Temno.Core.Captions;
using Temno.Core.Models;
using Temno.Media.Text;
using Xunit;

namespace Temno.Core.Tests;

/// <summary>
/// The Typewriter's letters are drawn on the full line's layout (so they sit where the finished line
/// has them) and its caret follows the last letter typed. Pixels from the DirectWrite rasterizer.
/// </summary>
public sealed class TypewriterRasterTests
{
    private const string Line = "hello brave new world";
    private const int Width = 960, Height = 240;

    private static readonly TextStyle Style = new()
    {
        FontName = "Segoe UI", FontSize = 96, IsBold = false,
        Shadow = new() { Enabled = false },
    };

    private static List<WordTiming> Timings() =>
    [
        new() { Text = "hello", StartFrame = 0, EndFrame = 10 },
        new() { Text = "brave", StartFrame = 10, EndFrame = 20 },
        new() { Text = "new", StartFrame = 20, EndFrame = 30 },
        new() { Text = "world", StartFrame = 30, EndFrame = 40 },
    ];

    /// <summary>Left and right ink columns of the frame at <paramref name="rel"/>, or null when nothing is drawn.</summary>
    private static (int Left, int Right)? Ink(int rel, bool keepCaret = true)
    {
        var state = TextAnimator.Evaluate(new TextAnimation { Preset = "typewriter" }, Line, rel, 40, Timings(), Style.Color);
        var runs = state.Words!
            .Select(w => new TextWordRun(w.Start, w.Length, w.Opacity, w.Scale, w.OffsetY, w.Color, w.Background,
                keepCaret ? w.Suffix : null))
            .Where(r => r.Length > 0 || r.Suffix is not null)
            .ToArray();
        if (runs.Length == 0) return null;
        Assert.True(DirectWriteTextRasterizer.TryRasterize(
            state.VisibleText!, Style, Width, Height, .5, .5, 1, 1, CpuTextRasterizer.NormalizeRuns(runs, Line.Length), null, out var raster));
        return InkColumns(raster);
    }

    private static (int Left, int Right)? InkColumns(TextRasterization raster)
    {
        int left = int.MaxValue, right = -1;
        for (var y = 0; y < raster.Height; y++)
        {
            for (var x = 0; x < raster.Width; x++)
            {
                if (raster.Bgra[(y * raster.Width + x) * 4 + 3] < 32) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }
        return right < 0 ? null : (left, right);
    }

    /// <summary>Writes raw BGRA frames for a look by eye when TEMNO_TYPEWRITER_DUMP names a folder.</summary>
    [Fact]
    public void DumpFramesWhenAsked()
    {
        var folder = Environment.GetEnvironmentVariable("TEMNO_TYPEWRITER_DUMP");
        if (string.IsNullOrWhiteSpace(folder) || !OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(folder);
        var style = new TextStyle
        {
            FontName = "Segoe UI", FontSize = 96,
            Shadow = new() { Enabled = true }, Border = new() { Enabled = true },
        };
        foreach (var rel in new[] { 0, 9, 10, 32, 39 })
        {
            var state = TextAnimator.Evaluate(new TextAnimation { Preset = "typewriter" }, Line, rel, 40, Timings(), style.Color);
            var runs = state.Words!.Select(w => new TextWordRun(w.Start, w.Length, w.Opacity, w.Scale, w.OffsetY, w.Color, w.Background, w.Suffix)).ToArray();
            Assert.True(DirectWriteTextRasterizer.TryRasterize(
                state.VisibleText!, style, Width, Height, .5, .5, 1, 1, CpuTextRasterizer.NormalizeRuns(runs, Line.Length), null, out var raster));
            File.WriteAllBytes(Path.Combine(folder, $"typewriter-{rel:00}.bgra"), raster.Bgra);
        }
    }

    [Fact]
    public void LettersAppearInPlaceAndTheLineGrowsRightward()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(DirectWriteTextRasterizer.TryRasterize(Line, Style, Width, Height, .5, .5, 1, 1, null, null, out var whole));
        var full = InkColumns(whole)!.Value;

        // Caret left out, so the columns are the letters alone.
        var early = Ink(9, keepCaret: false)!.Value;     // "hello"
        var middle = Ink(29, keepCaret: false)!.Value;   // "hello brave new"
        var done = Ink(39, keepCaret: false)!.Value;     // the whole line

        // The left edge never moves: the first letter is where the finished line has it.
        Assert.InRange(early.Left, full.Left - 1, full.Left + 1);
        Assert.InRange(middle.Left, full.Left - 1, full.Left + 1);
        Assert.True(early.Right < middle.Right && middle.Right < done.Right, $"{early} {middle} {done}");
        Assert.InRange(done.Right, full.Right - 1, full.Right + 1);
        Assert.InRange(done.Left, full.Left - 1, full.Left + 1);
    }

    [Fact]
    public void TheCaretIsDrawnAfterTheLastLetterTyped()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Frame 9: "hello" typed and the caret on (frames 0-14).
        var without = Ink(9, keepCaret: false)!.Value;
        var with = Ink(9)!.Value;
        Assert.Equal(without.Left, with.Left);
        Assert.True(with.Right > without.Right + 2, $"caret adds ink to the right: {without} -> {with}");
        // It hugs the word: closer than the next word's first letter would be.
        var nextWord = Ink(19, keepCaret: false)!.Value;   // "hello brave"
        Assert.True(with.Right < nextWord.Right, $"{with} vs {nextWord}");
    }

    [Fact]
    public void BeforeAnythingIsTypedTheCaretStandsAtTheStartOfTheLine()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(DirectWriteTextRasterizer.TryRasterize(Line, Style, Width, Height, .5, .5, 1, 1, null, null, out var whole));
        var full = InkColumns(whole)!.Value;

        var caret = Ink(0)!.Value;
        Assert.True(caret.Right - caret.Left < 20, $"a caret, not a word: {caret}");
        Assert.InRange(caret.Left, full.Left - 12, full.Left + 12);

        // "hello" typed, the next word's turn come (frame 10): the caret waits where "brave" will start.
        var waiting = Ink(10)!.Value;
        var hello = Ink(9, keepCaret: false)!.Value;
        Assert.True(waiting.Right > hello.Right + 8, $"caret past the space: {hello} -> {waiting}");
    }
}
