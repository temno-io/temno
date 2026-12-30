using Temno.Core.Models;

namespace Temno.Core.Session;

/// <summary>A partial mask: null fields keep their current value (or the default, when adding).</summary>
public sealed class MaskSpec
{
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? Shape { get; init; }
    public string? Mode { get; init; }
    public bool? Enabled { get; init; }
    public bool? Inverted { get; init; }
    public double? Feather { get; init; }
    public double? Expansion { get; init; }
    public double? Opacity { get; init; }
    public double? CenterX { get; init; }
    public double? CenterY { get; init; }
    public double? Width { get; init; }
    public double? Height { get; init; }
    public double? Rotation { get; init; }
    public List<MaskPoint>? Points { get; init; }

    /// <summary>Replaces the geometry track when set; an empty list clears it. Frames are clip-relative.</summary>
    public List<MaskKeySpec>? Keyframes { get; init; }

    public MaskSpec WithId(string id) => new()
    {
        Id = id, Name = Name, Shape = Shape, Mode = Mode, Enabled = Enabled, Inverted = Inverted,
        Feather = Feather, Expansion = Expansion, Opacity = Opacity,
        CenterX = CenterX, CenterY = CenterY, Width = Width, Height = Height, Rotation = Rotation,
        Points = Points, Keyframes = Keyframes,
    };
}

/// <summary>One geometry key. Null fields take the mask's static geometry.</summary>
public sealed class MaskKeySpec
{
    public int Frame { get; init; }
    public double? CenterX { get; init; }
    public double? CenterY { get; init; }
    public double? Width { get; init; }
    public double? Height { get; init; }
    public double? Rotation { get; init; }
    public List<MaskPoint>? Points { get; init; }
    public Interpolation? Interpolation { get; init; }
}

/// <summary>
/// Undoable mask edits shared by the Inspector, the Program monitor overlay and MCP. Masks go on a
/// clip (limit where it is visible) or on one of its effects (limit where that effect applies).
/// Every edit is validated with <see cref="MaskMath.Validate"/> before it lands, so the editor never
/// writes a mask the renderer would refuse.
/// </summary>
public static class MaskCommands
{
    public const int MaxMasksPerTarget = 16;

    /// <summary>Picture clips take masks; text and audio do not.</summary>
    public static bool SupportsMasks(Clip clip)
        => clip.MediaType is ClipType.video or ClipType.image or ClipType.sequence or ClipType.lottie;

    /// <summary>A new mask of <paramref name="shape"/> centred on the picture.</summary>
    /// <param name="pictureAspect">Width over height of the clip's picture, so an ellipse starts round.</param>
    public static Mask NewMask(string shape, double pictureAspect = 16.0 / 9.0)
    {
        var aspect = double.IsFinite(pictureAspect) && pictureAspect > 0 ? pictureAspect : 16.0 / 9.0;
        // 40% of the shorter side, square in picture pixels.
        var w = aspect >= 1 ? 0.4 / aspect : 0.4;
        var h = aspect >= 1 ? 0.4 : 0.4 * aspect;
        var mask = new Mask { Shape = shape, Geometry = new MaskGeometry { CenterX = 0.5, CenterY = 0.5, Width = w, Height = h } };
        if (shape == Mask.ShapePath)
        {
            mask.Geometry.Points =
            [
                new(0.5 - w / 2, 0.5 - h / 2), new(0.5 + w / 2, 0.5 - h / 2),
                new(0.5 + w / 2, 0.5 + h / 2), new(0.5 - w / 2, 0.5 + h / 2),
            ];
        }
        return mask;
    }

    /// <summary>The mask list of a clip, or of its effect <paramref name="effectId"/> (an id, or a type for the first such effect).</summary>
    public static List<Mask>? MasksOf(Clip clip, string? effectId)
    {
        if (string.IsNullOrEmpty(effectId)) return clip.Masks;
        return FindEffect(clip, effectId)?.Masks;
    }

    public static Effect? FindEffect(Clip clip, string effectIdOrType)
        => clip.Effects?.FirstOrDefault(e => e.Id == effectIdOrType)
            ?? clip.Effects?.FirstOrDefault(e => e.Type == effectIdOrType);

    public static Mask? FindMask(Timeline timeline, string clipId, string? effectId, string maskId)
    {
        foreach (var track in timeline.Tracks)
        {
            var clip = track.Clips.FirstOrDefault(c => c.Id == clipId);
            if (clip is null) continue;
            return MasksOf(clip, effectId)?.FirstOrDefault(m => m.Id == maskId);
        }
        return null;
    }

    /// <summary>Adds a default <paramref name="shape"/> mask, as one undo step.</summary>
    public static EditResult AddMask(ProjectSession session, string clipId, string? effectId, string shape, double pictureAspect, out string? maskId)
    {
        var mask = NewMask(shape, pictureAspect);
        var result = AddMask(session, clipId, effectId, mask);
        maskId = result.Ok ? mask.Id : null;
        return result;
    }

    /// <summary>Adds <paramref name="mask"/> (drawn in the monitor, say), as one undo step.</summary>
    public static EditResult AddMask(ProjectSession session, string clipId, string? effectId, Mask mask)
    {
        ArgumentNullException.ThrowIfNull(mask);
        return ExecuteWithUndo(session, () =>
        {
            var target = FindTarget(session, clipId, effectId, out var clip, out var effect);
            if (!target.Ok) return target;
            if (MaskMath.Validate(mask) is { } error) return EditResult.Fail(error);
            var list = effect is null ? clip!.Masks ??= [] : effect.Masks ??= [];
            if (list.Count >= MaxMasksPerTarget) return EditResult.Fail($"A clip or effect holds at most {MaxMasksPerTarget} masks.");
            list.Add(mask);
            session.MarkDirty();
            return EditResult.Success();
        });
    }

    /// <summary>Changes one mask, as one undo step; refused (nothing changes) if the result is invalid.</summary>
    public static EditResult UpdateMask(ProjectSession session, string clipId, string? effectId, string maskId, Action<Mask> change)
        => ExecuteWithUndo(session, () =>
        {
            var result = UpdateMaskInPlace(session, clipId, effectId, maskId, change);
            if (result.Ok) session.MarkDirty();
            return result;
        });

    /// <summary>
    /// Changes one mask without recording undo (for a live gesture that recorded once). The change
    /// runs on a copy, which replaces the mask only if it validates.
    /// </summary>
    public static EditResult UpdateMaskInPlace(ProjectSession session, string clipId, string? effectId, string maskId, Action<Mask> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var target = FindTarget(session, clipId, effectId, out var clip, out var effect);
        if (!target.Ok) return target;
        var list = effect is null ? clip!.Masks : effect.Masks;
        var index = list?.FindIndex(m => m.Id == maskId) ?? -1;
        if (index < 0) return EditResult.Fail($"Mask not found: {maskId}");
        var copy = list![index].Clone();
        change(copy);
        if (MaskMath.Validate(copy) is { } error) return EditResult.Fail(error);
        list[index] = copy;
        return EditResult.Success();
    }

    /// <summary>
    /// Writes the geometry the mask shows at <paramref name="clipRelativeFrame"/>: a key there when
    /// the mask is animated, otherwise its static geometry.
    /// </summary>
    public static void SetGeometryAt(Mask mask, int clipRelativeFrame, MaskGeometry geometry)
    {
        if (mask.GeometryTrack is { IsActive: true } track)
        {
            var existing = track.Keyframes.FirstOrDefault(k => k.Frame == clipRelativeFrame);
            track.Upsert(new Keyframe<MaskGeometry>
            {
                Frame = clipRelativeFrame,
                Value = geometry.Clone(),
                InterpolationOut = existing?.InterpolationOut ?? Interpolation.linear,
            });
            return;
        }
        mask.Geometry = geometry.Clone();
    }

    /// <summary>
    /// The ◆ stamp: adds a key with the current shape at <paramref name="clipRelativeFrame"/>, or
    /// removes the key there. Removing the last key leaves the shape where it was.
    /// </summary>
    public static void ToggleGeometryKey(Mask mask, int clipRelativeFrame)
    {
        var current = mask.GeometryAt(clipRelativeFrame).Clone();
        if (mask.GeometryTrack is not { IsActive: true } track)
        {
            mask.GeometryTrack = new KeyframeTrack<MaskGeometry>
            {
                Keyframes = [new Keyframe<MaskGeometry> { Frame = clipRelativeFrame, Value = current, InterpolationOut = Interpolation.linear }],
            };
            return;
        }

        var index = track.Keyframes.FindIndex(k => k.Frame == clipRelativeFrame);
        if (index < 0)
        {
            track.Upsert(new Keyframe<MaskGeometry> { Frame = clipRelativeFrame, Value = current, InterpolationOut = Interpolation.linear });
            return;
        }

        track.Keyframes.RemoveAt(index);
        if (track.Keyframes.Count == 0)
        {
            mask.GeometryTrack = null;
            mask.Geometry = current;
        }
    }

    public static EditResult RemoveMask(ProjectSession session, string clipId, string? effectId, string maskId)
        => ExecuteWithUndo(session, () =>
        {
            var target = FindTarget(session, clipId, effectId, out var clip, out var effect);
            if (!target.Ok) return target;
            var list = effect is null ? clip!.Masks : effect.Masks;
            var index = list?.FindIndex(m => m.Id == maskId) ?? -1;
            if (index < 0) return EditResult.Fail($"Mask not found: {maskId}");
            list!.RemoveAt(index);
            if (list.Count == 0)
            {
                if (effect is null) clip!.Masks = null;
                else effect.Masks = null;
            }
            session.MarkDirty();
            return EditResult.Success();
        });

    /// <summary>
    /// Adds, updates and removes masks on every clip in <paramref name="clipIds"/> (on the clip, or
    /// on its effect <paramref name="effect"/>) in one undo step. Nothing changes if any part fails.
    /// </summary>
    public static EditResult Apply(
        ProjectSession session,
        IReadOnlyList<string> clipIds,
        string? effect,
        IReadOnlyList<MaskSpec> add,
        IReadOnlyList<MaskSpec> update,
        IReadOnlyList<string> remove,
        out List<(string ClipId, string MaskId)> added)
    {
        ArgumentNullException.ThrowIfNull(session);
        var created = new List<(string, string)>();
        var result = ExecuteWithUndo(session, () =>
        {
            if (clipIds.Count == 0) return EditResult.Fail("clipIds is required.");
            if (add.Count == 0 && update.Count == 0 && remove.Count == 0)
                return EditResult.Fail("Nothing to do: pass add, update or remove.");

            foreach (var clipId in clipIds.Distinct(StringComparer.Ordinal))
            {
                var target = FindTarget(session, clipId, effect, out var clip, out var targetEffect);
                if (!target.Ok) return target;
                var list = targetEffect is null ? clip!.Masks ?? [] : targetEffect.Masks ?? [];

                foreach (var id in remove)
                {
                    if (id == "all")
                    {
                        list.Clear();
                        continue;
                    }
                    var index = list.FindIndex(m => m.Id == id);
                    if (index < 0) return EditResult.Fail($"Clip {clipId}: mask not found: {id}");
                    list.RemoveAt(index);
                }

                foreach (var spec in update)
                {
                    if (string.IsNullOrEmpty(spec.Id)) return EditResult.Fail("Each update needs the mask id.");
                    var mask = list.FirstOrDefault(m => m.Id == spec.Id);
                    if (mask is null) return EditResult.Fail($"Clip {clipId}: mask not found: {spec.Id}");
                    if (spec.Shape is { } shape && shape != mask.Shape)
                        return EditResult.Fail($"Mask {spec.Id}: the shape cannot change; remove it and add a {shape}.");
                    if (ApplySpec(mask, spec) is { } error) return EditResult.Fail($"Mask {spec.Id}: {error}");
                }

                foreach (var spec in add)
                {
                    var shape = spec.Shape ?? Mask.ShapeEllipse;
                    if (!MaskMath.IsKnownShape(shape))
                        return EditResult.Fail($"Unknown mask shape '{shape}'. Use rectangle, ellipse or path.");
                    var mask = NewMask(shape, 1.0);
                    if (ApplySpec(mask, spec) is { } error) return EditResult.Fail($"New {shape} mask: {error}");
                    list.Add(mask);
                    created.Add((clipId, mask.Id));
                }

                if (list.Count > MaxMasksPerTarget)
                    return EditResult.Fail($"Clip {clipId}: a clip or effect holds at most {MaxMasksPerTarget} masks.");
                var stored = list.Count == 0 ? null : list;
                if (targetEffect is null) clip!.Masks = stored;
                else targetEffect.Masks = stored;
            }

            session.MarkDirty();
            return EditResult.Success();
        });
        added = result.Ok ? created : [];
        return result;
    }

    /// <summary>Writes the non-null fields of <paramref name="spec"/>; returns why the mask is invalid, or null.</summary>
    public static string? ApplySpec(Mask mask, MaskSpec spec)
    {
        if (ShapeFieldError(mask.Shape, spec.CenterX, spec.CenterY, spec.Width, spec.Height, spec.Rotation, spec.Points) is { } fieldError)
            return fieldError;
        foreach (var key in spec.Keyframes ?? [])
        {
            if (ShapeFieldError(mask.Shape, key.CenterX, key.CenterY, key.Width, key.Height, key.Rotation, key.Points) is { } keyError)
                return $"keyframe {key.Frame}: {keyError}";
        }

        if (spec.Name is { } name) mask.Name = name.Length == 0 ? null : name;
        if (spec.Mode is { } mode) mask.Mode = mode;
        if (spec.Enabled is { } enabled) mask.Enabled = enabled;
        if (spec.Inverted is { } inverted) mask.Inverted = inverted;
        if (spec.Feather is { } feather) mask.Feather = feather;
        if (spec.Expansion is { } expansion) mask.Expansion = expansion;
        if (spec.Opacity is { } opacity) mask.Opacity = opacity;
        Write(mask.Geometry, spec.CenterX, spec.CenterY, spec.Width, spec.Height, spec.Rotation, spec.Points);

        if (spec.Keyframes is { } keys)
        {
            if (keys.Count == 0)
            {
                mask.GeometryTrack = null;
            }
            else
            {
                var track = new KeyframeTrack<MaskGeometry>();
                foreach (var key in keys.OrderBy(k => k.Frame))
                {
                    if (key.Frame < 0) return "keyframe frames are clip-relative and cannot be negative";
                    var geometry = mask.Geometry.Clone();
                    Write(geometry, key.CenterX, key.CenterY, key.Width, key.Height, key.Rotation, key.Points);
                    track.Upsert(new Keyframe<MaskGeometry>
                    {
                        Frame = key.Frame,
                        Value = geometry,
                        InterpolationOut = key.Interpolation ?? Interpolation.linear,
                    });
                }
                mask.GeometryTrack = track;
            }
        }

        return MaskMath.Validate(mask);
    }

    /// <summary>
    /// A path is its points; a rectangle or ellipse is a centre, size and rotation. A field of the other kind
    /// would be stored and never drawn, so it is refused.
    /// </summary>
    private static string? ShapeFieldError(string shape, double? cx, double? cy, double? w, double? h, double? rotation, List<MaskPoint>? points)
    {
        if (shape == Mask.ShapePath)
            return (cx ?? cy ?? w ?? h ?? rotation) is null ? null : "a path mask takes points, not a centre, size or rotation";
        return points is null ? null : $"a {shape} mask takes a centre, size and rotation, not points";
    }

    private static void Write(MaskGeometry g, double? cx, double? cy, double? w, double? h, double? rotation, List<MaskPoint>? points)
    {
        if (cx is { } x) g.CenterX = x;
        if (cy is { } y) g.CenterY = y;
        if (w is { } width) g.Width = width;
        if (h is { } height) g.Height = height;
        if (rotation is { } r) g.Rotation = r;
        if (points is not null) g.Points = points.Select(p => p.Clone()).ToList();
    }

    private static EditResult FindTarget(ProjectSession session, string clipId, string? effectId, out Clip? clip, out Effect? effect)
    {
        clip = null;
        effect = null;
        Track? owner = null;
        foreach (var track in session.ActiveTimeline.Tracks)
        {
            clip = track.Clips.FirstOrDefault(c => c.Id == clipId);
            if (clip is null) continue;
            owner = track;
            break;
        }

        if (clip is null) return EditResult.Fail($"Clip not found: {clipId}");
        if (owner!.Locked) return EditResult.Fail(EditCommands.TrackLockedError);
        if (!SupportsMasks(clip))
            return EditResult.Fail($"Clip {clipId} is a {clip.MediaType} clip; masks need a video, image, sequence or Lottie clip.");
        if (string.IsNullOrEmpty(effectId)) return EditResult.Success();

        effect = FindEffect(clip, effectId);
        return effect is null
            ? EditResult.Fail($"Clip {clipId} has no effect '{effectId}'.")
            : EditResult.Success();
    }

    private static EditResult ExecuteWithUndo(ProjectSession session, Func<EditResult> action)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.RecordBeforeEdit();
        var result = action();
        if (!result.Ok) session.RollbackLastRecord();
        return result;
    }
}
