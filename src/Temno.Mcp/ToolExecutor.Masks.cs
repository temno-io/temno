using System.Text.Json.Nodes;
using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Core.Session;

namespace Temno.Mcp;

public static partial class ToolExecutor
{
    private static readonly HashSet<string> MaskSpecKeys = new(StringComparer.Ordinal)
    {
        "id", "name", "shape", "mode", "enabled", "inverted", "feather", "expansion", "opacity",
        "centerX", "centerY", "width", "height", "rotation", "points", "keyframes",
    };

    private static readonly HashSet<string> MaskKeyKeys = new(StringComparer.Ordinal)
    {
        "frame", "centerX", "centerY", "width", "height", "rotation", "points", "interpolation",
    };

    private static object ApplyMaskTool(JsonObject args)
    {
        var session = GetSession();
        var clipIds = ParseStringArray(args["clipIds"]);
        if (clipIds.Count == 0) throw new InvalidOperationException("clipIds is required");
        var effect = args["effect"]?.GetValue<string>();
        var universe = CollectIdUniverse();
        if (!string.IsNullOrEmpty(effect) && EffectRegistry.GetDescriptor(effect) is null)
        {
            // Not a type, so an effect id: expand a short one against the effects of the clips named.
            var effectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var clip in session.ActiveTimeline.Tracks.SelectMany(t => t.Clips).Where(c => clipIds.Contains(c.Id)))
            {
                foreach (var e in clip.Effects ?? []) effectIds.Add(e.Id);
            }
            effect = ToolIdShortener.ExpandOne(effect, effectIds);
        }
        var add = ParseMaskSpecs(args["add"], "add");
        var update = ParseMaskSpecs(args["update"], "update")
            .Select(spec => spec.Id is { } id ? spec.WithId(ToolIdShortener.ExpandOne(id, universe)) : spec)
            .ToList();
        var remove = ParseStringArray(args["remove"])
            .Select(id => id == "all" ? id : ToolIdShortener.ExpandOne(id, universe))
            .ToList();

        var snapshot = TakeTimelineSnapshot(session.ActiveTimeline);
        var result = MaskCommands.Apply(session, clipIds, string.IsNullOrEmpty(effect) ? null : effect, add, update, remove, out var added);
        if (!result.Ok) throw new InvalidOperationException(result.Error ?? "apply_mask failed");

        var extra = new Dictionary<string, object>();
        if (added.Count > 0)
            extra["addedMasks"] = added.Select(a => new Dictionary<string, object> { ["clipId"] = a.ClipId, ["maskId"] = a.MaskId }).ToList();
        var notes = new List<string>();
        if (add.Count > 0 || update.Count > 0)
            notes.Add("Masks are Temno-only: the Mac app plays these clips unmasked and skips blur.mosaic.");
        return GetMutationResult(session, snapshot, touched: clipIds.ToList(), extra: extra, notes: notes);
    }

    private static List<MaskSpec> ParseMaskSpecs(JsonNode? node, string label)
    {
        if (node is null) return [];
        if (node is not JsonArray array) throw new InvalidOperationException($"{label} must be an array of masks");
        var specs = new List<MaskSpec>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject o) throw new InvalidOperationException($"each {label} entry must be an object");
            foreach (var key in o.Select(kv => kv.Key))
            {
                if (!MaskSpecKeys.Contains(key))
                    throw new InvalidOperationException($"{label}: unknown mask field '{key}'");
            }

            specs.Add(new MaskSpec
            {
                Id = o["id"]?.GetValue<string>(),
                Name = o["name"]?.GetValue<string>(),
                Shape = o["shape"]?.GetValue<string>(),
                Mode = o["mode"]?.GetValue<string>(),
                Enabled = o["enabled"]?.GetValue<bool>(),
                Inverted = o["inverted"]?.GetValue<bool>(),
                Feather = MaskNumber(o, "feather"),
                Expansion = MaskNumber(o, "expansion"),
                Opacity = MaskNumber(o, "opacity"),
                CenterX = MaskNumber(o, "centerX"),
                CenterY = MaskNumber(o, "centerY"),
                Width = MaskNumber(o, "width"),
                Height = MaskNumber(o, "height"),
                Rotation = MaskNumber(o, "rotation"),
                Points = ParseMaskPoints(o["points"]),
                Keyframes = ParseMaskKeys(o["keyframes"]),
            });
        }
        return specs;
    }

    private static double? MaskNumber(JsonObject o, string key)
    {
        if (o[key] is null) return null;
        return Num(o[key]) ?? throw new InvalidOperationException($"{key} must be a number");
    }

    /// <summary>Each point is [x, y] or [x, y, inX, inY, outX, outY]; handles are relative to the point.</summary>
    private static List<MaskPoint>? ParseMaskPoints(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonArray rows) throw new InvalidOperationException("points must be an array of [x, y] rows");
        var points = new List<MaskPoint>(rows.Count);
        foreach (var row in rows)
        {
            if (row is not JsonArray values || (values.Count != 2 && values.Count != 6))
                throw new InvalidOperationException("each point is [x, y] or [x, y, inX, inY, outX, outY]");
            var n = values.Select(v => Num(v) ?? throw new InvalidOperationException("point values must be numbers")).ToArray();
            points.Add(n.Length == 2
                ? new MaskPoint(n[0], n[1])
                : new MaskPoint { X = n[0], Y = n[1], InX = n[2], InY = n[3], OutX = n[4], OutY = n[5] });
        }
        return points;
    }

    private static List<MaskKeySpec>? ParseMaskKeys(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonArray rows) throw new InvalidOperationException("keyframes must be an array");
        var keys = new List<MaskKeySpec>(rows.Count);
        foreach (var row in rows)
        {
            if (row is not JsonObject o) throw new InvalidOperationException("each keyframe must be an object");
            foreach (var key in o.Select(kv => kv.Key))
            {
                if (!MaskKeyKeys.Contains(key))
                    throw new InvalidOperationException($"keyframes: unknown field '{key}'");
            }
            Interpolation? interpolation = o["interpolation"]?.GetValue<string>() switch
            {
                null => null,
                "linear" => Interpolation.linear,
                "hold" => Interpolation.hold,
                "smooth" => Interpolation.smooth,
                var other => throw new InvalidOperationException($"interpolation '{other}' is not linear, hold or smooth"),
            };
            keys.Add(new MaskKeySpec
            {
                Frame = ReadOptionalInt(o["frame"], "keyframe frame") ?? throw new InvalidOperationException("each keyframe needs a frame"),
                CenterX = MaskNumber(o, "centerX"),
                CenterY = MaskNumber(o, "centerY"),
                Width = MaskNumber(o, "width"),
                Height = MaskNumber(o, "height"),
                Rotation = MaskNumber(o, "rotation"),
                Points = ParseMaskPoints(o["points"]),
                Interpolation = interpolation,
            });
        }
        return keys;
    }

    /// <summary>The masks on colour effects, which get_timeline otherwise folds into the clip's grade.</summary>
    private static List<Dictionary<string, object>>? GetCompactColorMasks(List<Effect>? effects)
    {
        var rows = (effects ?? [])
            .Where(e => e.Type.StartsWith("color.", StringComparison.Ordinal) && e.Masks is { Count: > 0 })
            .Select(e =>
            {
                var row = new Dictionary<string, object> { ["effect"] = e.Type, ["masks"] = GetCompactMasks(e.Masks)! };
                if (!e.Enabled) row["enabled"] = false;
                return row;
            })
            .ToList();
        return rows.Count > 0 ? rows : null;
    }

    /// <summary>Compact masks for get_timeline: geometry at the clip's first frame, defaults omitted.</summary>
    private static List<Dictionary<string, object>>? GetCompactMasks(List<Mask>? masks)
    {
        if (masks is not { Count: > 0 }) return null;
        var list = new List<Dictionary<string, object>>(masks.Count);
        foreach (var m in masks)
        {
            var g = m.GeometryAt(0);
            var row = new Dictionary<string, object> { ["id"] = m.Id, ["shape"] = m.Shape };
            if (m.Name is { Length: > 0 }) row["name"] = m.Name;
            if (m.Mode != Mask.ModeAdd) row["mode"] = m.Mode;
            if (!m.Enabled) row["enabled"] = false;
            if (m.Inverted) row["inverted"] = true;
            if (m.Feather != 0) row["feather"] = Math.Round(m.Feather, 4);
            if (m.Expansion != 0) row["expansion"] = Math.Round(m.Expansion, 4);
            if (m.Opacity != 1) row["opacity"] = Math.Round(m.Opacity, 3);
            if (m.Shape == Mask.ShapePath)
            {
                row["points"] = (g.Points ?? []).Select(p => p.IsCorner
                    ? new[] { Math.Round(p.X, 4), Math.Round(p.Y, 4) }
                    : new[] { Math.Round(p.X, 4), Math.Round(p.Y, 4), Math.Round(p.InX, 4), Math.Round(p.InY, 4), Math.Round(p.OutX, 4), Math.Round(p.OutY, 4) }).ToList();
            }
            else
            {
                row["centerX"] = Math.Round(g.CenterX, 4);
                row["centerY"] = Math.Round(g.CenterY, 4);
                row["width"] = Math.Round(g.Width, 4);
                row["height"] = Math.Round(g.Height, 4);
                if (g.Rotation != 0) row["rotation"] = Math.Round(g.Rotation, 2);
            }
            if (m.GeometryTrack is { IsActive: true } track)
                row["keyframeFrames"] = track.Keyframes.Select(k => k.Frame).ToList();
            list.Add(row);
        }
        return list;
    }
}
