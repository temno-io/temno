using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Temno.App.Controls.Shared;
using Temno.App.Services;
using Temno.App.Theme;
using Temno.Core.Audio;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;
using Temno.Core.Ui;
using Temno.Media.Audio;
using Temno.Media.Cache;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Colors = Microsoft.UI.Colors;

namespace Temno.App.Controls;

/// <summary>Marker kind filter shared between the Index → Markers list and timeline ruler.</summary>
internal enum MarkerKindFilter
{
    All,
    Manual,
    ShotCut,
    AudioMoment,
    VisualMatch,
}

/// <summary>Marker counts per kind for filter pills and clear-by-kind actions.</summary>
internal sealed record MarkerKindCounts(int Total, int Manual, int ShotCut, int AudioMoment, int VisualMatch)
{
    public int Detected => ShotCut + AudioMoment + VisualMatch;

    public int CountFor(MarkerKindFilter filter) => filter switch
    {
        MarkerKindFilter.Manual => Manual,
        MarkerKindFilter.ShotCut => ShotCut,
        MarkerKindFilter.AudioMoment => AudioMoment,
        MarkerKindFilter.VisualMatch => VisualMatch,
        _ => Total,
    };
}

/// <summary>
/// (Premiere pass) + (moment marker kinds &amp; scores): the marker colour, kind,
/// filter, and badge contract shared by the timeline ruler and the Index → Markers view.
/// Manual markers keep Premiere's fixed palette plus custom hex; detected moment markers carry
/// semantic <see cref="AppTheme"/> colours, kind badges, and normalized percentage scores.
/// </summary>
internal static class MarkerPalette
{
    private static MarkerKindFilter _activeFilter = MarkerKindFilter.All;

    /// <summary>Raised whenever <see cref="ActiveFilter"/> changes so the ruler and Index list stay in sync.</summary>
    public static event EventHandler? FilterChanged;

    public static MarkerKindFilter ActiveFilter
    {
        get => _activeFilter;
        set
        {
            if (_activeFilter == value)
                return;
            _activeFilter = value;
            FilterChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static readonly IReadOnlyList<MarkerKindFilter> AllFilters =
    [
        MarkerKindFilter.All,
        MarkerKindFilter.Manual,
        MarkerKindFilter.ShotCut,
        MarkerKindFilter.AudioMoment,
        MarkerKindFilter.VisualMatch,
    ];

    /// <summary>Premiere's marker colour set. Green first: it is Premiere's default marker colour.</summary>
    public static readonly IReadOnlyList<(string Name, string Hex)> Swatches =
    [
        ("Green", "#3FA34D"),
        ("Red", "#E5484D"),
        ("Orange", "#ED8B33"),
        ("Yellow", "#E3B341"),
        ("Blue", "#4A90D9"),
        ("Violet", "#9B6DDE"),
        ("Pink", "#E484B7"),
        ("White", "#D8D8D8"),
    ];

    /// <summary>Premiere's default marker colour, used for new <c>M</c> markers.</summary>
    public const string DefaultHex = "#3FA34D";

    // Ruler glyph geometry (frame-positioned data marks, not app icon slots: DESIGN.md section 3).
    /// <summary>Half the width/height of the ruler marker head diamond, in px.</summary>
    public const double HeadHalfPx = 5.5;
    /// <summary>Width of the ruler marker stem, in px.</summary>
    public const double StemPx = 1;
    /// <summary>Width of the transparent ruler-marker hit target, in px.</summary>
    public const double HitPx = 16;
    /// <summary>
    /// A range marker's duration bar runs from its head to <see cref="Marker.EndFrame"/> at the
    /// head's mid-height, as Premiere draws a marker with a duration, clear of the ticks and labels.
    /// </summary>
    public const double RangeBarHeightPx = 4;
    /// <summary>How much a hovered ruler head grows, so it lifts out of a dense cluster.</summary>
    public const double HoverScale = 1.3;

    public static string? NormalizeKind(string? kind)
        => MarkerKinds.TryNormalize(kind, out var normalized) ? normalized : null;

    public static bool IsDetectedKind(string? kind) => NormalizeKind(kind) is not null;

    public static bool MatchesFilter(Marker marker, MarkerKindFilter filter)
    {
        var normalized = NormalizeKind(marker.Kind);
        return filter switch
        {
            MarkerKindFilter.All => true,
            MarkerKindFilter.Manual => normalized is null,
            MarkerKindFilter.ShotCut => string.Equals(normalized, MarkerKinds.ShotCut, StringComparison.Ordinal),
            MarkerKindFilter.AudioMoment => string.Equals(normalized, MarkerKinds.AudioMoment, StringComparison.Ordinal),
            MarkerKindFilter.VisualMatch => string.Equals(normalized, MarkerKinds.VisualMatch, StringComparison.Ordinal),
            _ => true,
        };
    }

    public static bool MatchesActiveFilter(Marker marker) => MatchesFilter(marker, _activeFilter);

    public static MarkerKindCounts CountByKind(IEnumerable<Marker> markers)
    {
        int total = 0, manual = 0, shotCut = 0, audioMoment = 0, visualMatch = 0;
        foreach (var marker in markers)
        {
            total++;
            switch (NormalizeKind(marker.Kind))
            {
                case MarkerKinds.ShotCut: shotCut++; break;
                case MarkerKinds.AudioMoment: audioMoment++; break;
                case MarkerKinds.VisualMatch: visualMatch++; break;
                default: manual++; break;
            }
        }
        return new MarkerKindCounts(total, manual, shotCut, audioMoment, visualMatch);
    }

    /// <summary>The kind's colour from <see cref="AppTheme.Marker"/>; a manual marker's default otherwise.</summary>
    public static Color SemanticColorForKind(string? kind) => NormalizeKind(kind) switch
    {
        MarkerKinds.ShotCut => AppTheme.Marker.ShotCut,
        MarkerKinds.AudioMoment => AppTheme.Marker.AudioMoment,
        MarkerKinds.VisualMatch => AppTheme.Marker.VisualMatch,
        _ => Resolve(DefaultHex),
    };

    public static SolidColorBrush SemanticBrushForKind(string? kind) => NormalizeKind(kind) switch
    {
        MarkerKinds.ShotCut => AppTheme.Marker.ShotCutBrush,
        MarkerKinds.AudioMoment => AppTheme.Marker.AudioMomentBrush,
        MarkerKinds.VisualMatch => AppTheme.Marker.VisualMatchBrush,
        _ => new SolidColorBrush(Resolve(DefaultHex)),
    };

    /// <summary>
    /// A detected marker still on its kind's default colour is drawn in the kind's
    /// <see cref="AppTheme.Marker"/> colour. The writers store the wire default name
    /// (<see cref="MarkerKinds.DefaultColorFor"/>: "blue", "orange", "purple"), and the media panel
    /// stored that name's hex; both, or no colour, mean "the kind's colour". The stored value is never
    /// rewritten, so a Mac reading the project still sees its own blue. A colour the user picked wins.
    /// </summary>
    public static bool UsesKindColor(string? kind, string? color)
    {
        var normalized = NormalizeKind(kind);
        if (normalized is null)
            return false;
        if (string.IsNullOrWhiteSpace(color))
            return true;
        var wireDefault = MarkerKinds.DefaultColorFor(normalized);
        var trimmed = color.Trim();
        return string.Equals(trimmed, wireDefault, StringComparison.OrdinalIgnoreCase)
            || (trimmed[0] == '#' && string.Equals(NormalizeHex(trimmed), NormalizeHex(wireDefault), StringComparison.OrdinalIgnoreCase));
    }

    public static bool UsesKindColor(Marker marker) => UsesKindColor(marker.Kind, marker.Color);

    public static SolidColorBrush SemanticBrushForFilter(MarkerKindFilter filter) => filter switch
    {
        MarkerKindFilter.ShotCut => SemanticBrushForKind(MarkerKinds.ShotCut),
        MarkerKindFilter.AudioMoment => SemanticBrushForKind(MarkerKinds.AudioMoment),
        MarkerKindFilter.VisualMatch => SemanticBrushForKind(MarkerKinds.VisualMatch),
        MarkerKindFilter.Manual => BrushFor(DefaultHex),
        _ => AppTheme.Accent.ReadableBrush,
    };

    /// <summary>The hex of the colour a kind is drawn in (the Edit Marker dialog's "kind colour").</summary>
    public static string DefaultHexForKind(string? kind) => Hex(SemanticColorForKind(kind));

    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static SolidColorBrush BrushFor(Marker marker)
        => UsesKindColor(marker) ? SemanticBrushForKind(marker.Kind) : new SolidColorBrush(Resolve(marker));

    public static Color Resolve(Marker marker)
    {
        if (UsesKindColor(marker))
            return SemanticColorForKind(marker.Kind);
        return Resolve(string.IsNullOrWhiteSpace(marker.Color) ? null : marker.Color);
    }

    /// <summary>
    /// Ruler draw order. Shot cuts are the most numerous and go under everything; manual
    /// markers are the user's own and go on top, so the rarer, more deliberate marks win a cluster.
    /// </summary>
    public static int DrawOrder(Marker marker) => NormalizeKind(marker.Kind) switch
    {
        MarkerKinds.ShotCut => 0,
        MarkerKinds.AudioMoment => 1,
        MarkerKinds.VisualMatch => 2,
        _ => 3,
    };

    public static SolidColorBrush BrushFor(string? color) => new(Resolve(color));

    public static string KindDisplayName(string? kind) => NormalizeKind(kind) switch
    {
        MarkerKinds.ShotCut => "Shot cut",
        MarkerKinds.AudioMoment => "Audio moment",
        MarkerKinds.VisualMatch => "Visual match",
        _ => "Manual",
    };

    public static string KindBadgeLabel(string? kind) => NormalizeKind(kind) switch
    {
        MarkerKinds.ShotCut => "Shot cut",
        MarkerKinds.AudioMoment => "Audio",
        MarkerKinds.VisualMatch => "Visual",
        _ => "Manual",
    };

    public static string FilterChipLabel(MarkerKindFilter filter) => filter switch
    {
        MarkerKindFilter.Manual => "Manual",
        MarkerKindFilter.ShotCut => "Shots",
        MarkerKindFilter.AudioMoment => "Audio",
        MarkerKindFilter.VisualMatch => "Visual",
        _ => "All",
    };

    public static string FilterFullName(MarkerKindFilter filter) => filter switch
    {
        MarkerKindFilter.Manual => "Manual markers",
        MarkerKindFilter.ShotCut => "Shot cuts",
        MarkerKindFilter.AudioMoment => "Audio moments",
        MarkerKindFilter.VisualMatch => "Visual matches",
        _ => "All markers",
    };

    public static string? FormatScore(double? score)
    {
        if (score is not double raw || !double.IsFinite(raw))
            return null;
        var pct = (int)Math.Round(Math.Clamp(raw, 0.0, 1.0) * 100.0);
        return $"{pct}%";
    }

    public static string FormatTimeRange(Marker marker, int fps, bool dropFrame, bool full)
    {
        var start = full
            ? TimelineGeometry.FormatTimecodeFull(marker.Frame, fps, dropFrame)
            : TimelineGeometry.FormatTimecode(marker.Frame, fps, dropFrame);
        if (marker.EndFrame is int end && end > marker.Frame)
        {
            var endText = full
                ? TimelineGeometry.FormatTimecodeFull(end, fps, dropFrame)
                : TimelineGeometry.FormatTimecode(end, fps, dropFrame);
            return $"{start} \u2013 {endText}";
        }
        return start;
    }

    public static string FormatTooltip(Marker marker, int fps, bool dropFrame)
    {
        var name = string.IsNullOrWhiteSpace(marker.Name) ? "Marker" : marker.Name.Trim();
        var timecode = FormatTimeRange(marker, fps, dropFrame, full: false);
        var parts = new List<string> { name };
        if (IsDetectedKind(marker.Kind))
        {
            var kindLabel = KindDisplayName(marker.Kind);
            if (!name.StartsWith(kindLabel, StringComparison.OrdinalIgnoreCase))
                parts.Add(kindLabel);
        }
        if (FormatScore(marker.Score) is { } scoreText)
            parts.Add(scoreText);
        parts.Add(timecode);
        var headline = string.Join(" \u00b7 ", parts);
        return DistinctNote(marker) is { } distinct
            ? $"{headline}\n{distinct}"
            : headline;
    }

    /// <summary>
    /// The marker's note without the parts its name, kind or score already say
    /// (<see cref="MarkerCardText.DistinctNote"/>), for the Index card and the tooltips.
    /// </summary>
    public static string? DistinctNote(Marker marker)
    {
        var name = string.IsNullOrWhiteSpace(marker.Name) ? "Marker" : marker.Name.Trim();
        var detected = IsDetectedKind(marker.Kind);
        return MarkerCardText.DistinctNote(
            marker.Note,
            name,
            detected ? KindDisplayName(marker.Kind) : null,
            detected ? KindBadgeLabel(marker.Kind) : null,
            FormatScore(marker.Score));
    }

    /// <summary>A marker's diamond at <paramref name="size"/> DIP, filled with <paramref name="fill"/>.</summary>
    public static Polygon BuildGlyph(Brush fill, double size)
    {
        var half = size / 2;
        return new Polygon
        {
            Points = new PointCollection { new(half, 0), new(size, half), new(half, size), new(0, half) },
            Fill = fill,
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
    }

    /// <summary>
    /// The kind as a quiet tag (its diamond and name) for dialogs; null for a manual marker.
    /// Replaces the tinted pill, which competed with the name it sat beside.
    /// </summary>
    public static FrameworkElement? BuildKindTag(string? kind)
    {
        var normalized = NormalizeKind(kind);
        if (normalized is null)
            return null;
        var tag = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AppTheme.Spacing.Xs,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tag.Children.Add(BuildGlyph(SemanticBrushForKind(normalized), AppTheme.Marker.GlyphSize));
        tag.Children.Add(new TextBlock
        {
            Text = KindDisplayName(normalized),
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return tag;
    }

    /// <summary>A score as plain text ("96%"), or null when there is none.</summary>
    public static TextBlock? BuildScoreText(double? score)
    {
        if (FormatScore(score) is not { } text)
            return null;
        var block = new TextBlock
        {
            Text = text,
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = Microsoft.UI.Xaml.TextAlignment.Right,
        };
        ToolTipService.SetToolTip(block, "Detection confidence");
        return block;
    }

    public static Color Resolve(string? color)
    {
        if (!string.IsNullOrWhiteSpace(color) && color[0] == '#')
        {
            try
            {
                if (TextClipCommands.ParseHexColor(color) is { } rgba)
                    return RgbaToColor(rgba);
            }
            catch (FormatException)
            {
                // Fall through to named colours.
            }
        }

        // Legacy named colours (Mark Silence writes "gray") plus the palette names, so an
        // older project still renders instead of falling through to the default.
        return (color ?? "").Trim().ToLowerInvariant() switch
        {
            "red" => AppTheme.Status.Error,
            "green" => AppTheme.Status.Success,
            // Not TrackColor.Video, which became the ruler background (#191A1F).
            "blue" => SwatchColor("Blue"),
            "gray" or "grey" or "white" => AppTheme.Text.Muted,
            "orange" => SwatchColor("Orange"),
            "yellow" => SwatchColor("Yellow"),
            "violet" or "purple" => SwatchColor("Violet"),
            "pink" => SwatchColor("Pink"),
            _ => AppTheme.Accent.Timecode,
        };
    }

    private static Color SwatchColor(string name)
        => RgbaToColor(TextClipCommands.ParseHexColor(Swatches.First(s => s.Name == name).Hex)!);

    /// <summary>Canonical opaque hex for palette matching, e.g. <c>#3FA34D</c>.</summary>
    public static string NormalizeHex(string? color)
    {
        var c = Resolve(color);
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    public static TextStyle.RGBA ToRgba(Color color) => new()
    {
        R = color.R / 255.0,
        G = color.G / 255.0,
        B = color.B / 255.0,
        A = color.A / 255.0,
    };

    private static Color RgbaToColor(TextStyle.RGBA rgba)
    {
        static byte Channel(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);
        return Color.FromArgb(Channel(rgba.A), Channel(rgba.R), Channel(rgba.G), Channel(rgba.B));
    }

    /// <summary>
    /// Premiere's Edit Marker dialog: name, colour palette + custom colour, comments, read-only
    /// detected kind/score metadata, and position. Returns null on Cancel or an empty name
    /// (changes nothing). The caller commits through <see cref="EditCommands.UpdateMarker"/> in one undo step.
    /// A detected marker gets its kind's colour as the first swatch. Leaving it chosen keeps
    /// the stored colour as it was (so the marker follows <see cref="AppTheme.Marker"/>), and choosing
    /// it again after a custom colour stores the kind's wire default name.
    /// </summary>
    public static async Task<MarkerEdit?> ShowEditDialogAsync(
        XamlRoot? xamlRoot,
        string? name,
        string? color,
        string? note,
        int frame,
        int fps,
        bool dropFrame = false,
        string? kind = null,
        double? score = null,
        int? endFrame = null)
    {
        var normalizedKind = NormalizeKind(kind);
        var kindHex = normalizedKind is null ? null : DefaultHexForKind(normalizedKind);
        var startsOnKindColor = UsesKindColor(kind, color);
        var currentHex = startsOnKindColor && kindHex is not null ? kindHex : NormalizeHex(color);
        var selectedHex = currentHex;

        var nameBox = new TextBox
        {
            Header = "Name",
            Text = string.IsNullOrWhiteSpace(name) ? "Marker" : name,
            MaxLength = 120,
        };
        AutomationProperties.SetName(nameBox, "Marker name");
        var noteBox = new TextBox
        {
            Header = "Comments",
            Text = note ?? "",
            MaxLength = 500,
            AcceptsReturn = true,
        };
        AutomationProperties.SetName(noteBox, "Marker comments");

        var swatchRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = AppTheme.Spacing.Xxs,
        };
        var well = new ColorWell
        {
            Purpose = "Custom marker color",
            ColorValue = ToRgba(Resolve(currentHex)),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var choices = new List<(string Name, string Hex)>();
        if (normalizedKind is not null && kindHex is not null)
            choices.Add(($"{KindDisplayName(normalizedKind)} color", kindHex));
        choices.AddRange(Swatches);

        var swatchButtons = new List<Button>();
        void PaintSwatches()
        {
            for (var i = 0; i < swatchButtons.Count; i++)
            {
                var selected = string.Equals(choices[i].Hex, selectedHex, StringComparison.OrdinalIgnoreCase);
                swatchButtons[i].BorderBrush = selected
                    ? AppTheme.Text.PrimaryBrush
                    : AppTheme.Border.SubtleBrush;
                swatchButtons[i].BorderThickness = new Thickness(selected ? AppTheme.BorderWidth.Thick : AppTheme.BorderWidth.Thin);
            }
        }
        for (var i = 0; i < choices.Count; i++)
        {
            var (swatchName, hex) = choices[i];
            var captured = hex;
            var isKindSwatch = i == 0 && normalizedKind is not null;
            var swatch = new Button
            {
                Width = AppTheme.Marker.SwatchWidth,
                Height = AppTheme.Marker.SwatchHeight,
                MinWidth = 0,
                MinHeight = 0,
                Padding = AppTheme.Padding.None,
                CornerRadius = AppTheme.CornerRadius.XsSm,
                Background = new SolidColorBrush(Resolve(captured)),
                BorderBrush = AppTheme.Border.SubtleBrush,
                BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
            };
            if (isKindSwatch)
            {
                // The kind's own colour reads as a choice apart from the palette: a diamond on it, and a gap after it.
                swatch.Content = BuildGlyph(AppTheme.Background.RaisedBrush, AppTheme.Marker.GlyphSize);
                swatch.Margin = AppTheme.Padding.RightXs;
            }
            AutomationProperties.SetName(swatch, "Marker color " + swatchName);
            ToolTipService.SetToolTip(swatch, isKindSwatch ? $"{swatchName} (follows the kind)" : swatchName);
            swatch.Click += (_, _) =>
            {
                selectedHex = captured;
                well.ColorValue = ToRgba(Resolve(captured));
                PaintSwatches();
            };
            swatchButtons.Add(swatch);
            swatchRow.Children.Add(swatch);
        }

        well.ColorChanged += (_, rgba) =>
        {
            selectedHex = TextClipCommands.ToHexColor(rgba);
            PaintSwatches();
        };
        PaintSwatches();

        var colorLabel = new TextBlock
        {
            Text = "Color",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.SecondaryBrush,
        };
        var colorRow = new StackPanel { Spacing = AppTheme.Spacing.Xxs };
        colorRow.Children.Add(swatchRow);
        colorRow.Children.Add(well);

        var positionRange = endFrame is int end && end > frame
            ? $"{TimelineGeometry.FormatTimecodeFull(frame, fps, dropFrame)} \u2013 {TimelineGeometry.FormatTimecodeFull(end, fps, dropFrame)} \u00b7 frames {Math.Max(0, frame)}\u2013{end}"
            : $"{TimelineGeometry.FormatTimecodeFull(frame, fps, dropFrame)} \u00b7 frame {Math.Max(0, frame)}";
        var position = new TextBlock
        {
            Text = $"Position {positionRange}",
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.SecondaryBrush,
        };
        AutomationProperties.SetName(position, "Marker position");

        var content = new StackPanel { Spacing = AppTheme.Spacing.SmMd };
        if (normalizedKind is not null || score.HasValue)
        {
            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = AppTheme.Spacing.SmMd,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (BuildKindTag(kind) is { } kindTag)
                metaRow.Children.Add(kindTag);
            if (BuildScoreText(score) is { } scoreText)
            {
                scoreText.Text = $"{scoreText.Text} confidence";
                metaRow.Children.Add(scoreText);
            }
            if (metaRow.Children.Count > 0)
            {
                AutomationProperties.SetName(metaRow, $"Detected {KindDisplayName(kind)} marker");
                content.Children.Add(metaRow);
            }
        }
        content.Children.Add(nameBox);
        content.Children.Add(colorLabel);
        content.Children.Add(colorRow);
        content.Children.Add(noteBox);
        content.Children.Add(position);

        var dialog = AppDialog.Create(xamlRoot);
        dialog.Title = "Edit Marker";
        dialog.Content = content;
        dialog.PrimaryButtonText = "OK";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;

        var finalName = nameBox.Text.Trim();
        if (finalName.Length == 0)
            return null;

        var colorOut = selectedHex;
        if (normalizedKind is not null && kindHex is not null
            && string.Equals(selectedHex, kindHex, StringComparison.OrdinalIgnoreCase))
        {
            colorOut = startsOnKindColor && !string.IsNullOrWhiteSpace(color)
                ? color
                : MarkerKinds.DefaultColorFor(normalizedKind);
        }
        return new MarkerEdit(finalName, colorOut, noteBox.Text);
    }

}
