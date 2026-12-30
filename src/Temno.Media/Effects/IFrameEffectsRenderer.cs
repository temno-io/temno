using Temno.Core.Editing;
using Temno.Core.Models;

namespace Temno.Media.Effects;

/// <summary>
/// Applies a clip's ordered effect stack to one decoded source frame.
/// Implementations receive a clip-relative frame offset so animated parameters
/// use the same coordinate system as the project package.
/// </summary>
public interface IFrameEffectsRenderer
{
    VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame);

    /// <summary>
    /// As <see cref="Apply(VideoFrame, IReadOnlyList{Effect}?, int)"/>, where <paramref name="maskSpace"/>
    /// places <paramref name="source"/> within the clip's whole picture so effect masks land on the
    /// content. A renderer that cannot apply an effect mask must throw, never run the effect unmasked.
    /// </summary>
    VideoFrame Apply(VideoFrame source, IReadOnlyList<Effect>? effects, int clipRelativeFrame, MaskSpace maskSpace)
    {
        if (MaskMath.AnyEffectMasked(effects))
            throw new MaskRenderException($"{GetType().Name} cannot apply effect masks.");
        return Apply(source, effects, clipRelativeFrame);
    }
}
