using Temno.Core.Editing;
using Temno.Core.Models;

namespace Temno.Media.Effects;

/// <summary>
/// The clip pipeline step between crop and placement: the effect stack (with its effect masks),
/// then the clip masks as alpha. Both compositors honour straight alpha, so a clip mask needs
/// nothing from either of them, and preview and export share this one implementation.
/// </summary>
public static class MaskedPicture
{
    /// <summary>
    /// Returns <paramref name="picture"/> itself when nothing changes it (callers dispose the
    /// picture only when a different frame comes back). Throws <see cref="MaskRenderException"/>
    /// rather than returning an unmasked picture.
    /// </summary>
    public static VideoFrame Render(
        IFrameEffectsRenderer renderer,
        VideoFrame picture,
        IReadOnlyList<Effect>? effects,
        IReadOnlyList<Mask>? clipMasks,
        int clipRelativeFrame,
        MaskSpace space)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(picture);
        if (space.Width != picture.Width || space.Height != picture.Height)
            throw new MaskRenderException($"mask window {space.Width}x{space.Height} does not match the {picture.Width}x{picture.Height} picture");

        var effected = renderer.Apply(picture, effects, clipRelativeFrame, space);
        if (!MaskMath.HasActive(clipMasks))
            return effected;

        VideoFrame? copy = null;
        try
        {
            var target = effected;
            if (ReferenceEquals(effected, picture))
            {
                // The decoded picture may be shared (a cached still); never write into it.
                var length = checked(picture.Width * picture.Height * 4);
                var pool = renderer switch
                {
                    GpuEffectsRenderer gpu => gpu.OutputPool,
                    CpuEffectsRenderer cpu => cpu.OutputPool,
                    _ => null
                };
                copy = pool?.Rent(picture.Width, picture.Height, picture.PixelFormat)
                    ?? new VideoFrame(picture.Width, picture.Height, new byte[length], picture.PixelFormat);
                Buffer.BlockCopy(picture.Data, 0, copy.Data, 0, length);
                target = copy;
            }

            if (!MaskRasterizer.TryApplyBoxAlpha(target.Data, clipMasks!, clipRelativeFrame, space))
                MultiplyAlpha(target.Data, MaskRasterizer.CoverageBytes(clipMasks, clipRelativeFrame, space)!);
            copy = null;
            return target;
        }
        catch
        {
            copy?.Dispose();
            if (!ReferenceEquals(effected, picture)) effected.Dispose();
            throw;
        }
    }

    /// <summary>Straight alpha times coverage, rounded; colour is untouched.</summary>
    internal static void MultiplyAlpha(byte[] data, byte[] coverage)
    {
        for (var i = 0; i < coverage.Length; i++)
        {
            var m = coverage[i];
            if (m == 255) continue;
            var a = i * 4 + 3;
            data[a] = m == 0 ? (byte)0 : (byte)((data[a] * m + 127) / 255);
        }
    }

    /// <summary>
    /// The window <paramref name="picture"/> occupies in the clip's whole picture when
    /// <paramref name="cropX"/>/<paramref name="cropY"/> pixels were cut from its top-left of a
    /// <paramref name="fullWidth"/> x <paramref name="fullHeight"/> picture.
    /// </summary>
    public static MaskSpace SpaceOf(VideoFrame picture, int fullWidth, int fullHeight, int cropX, int cropY)
        => new(fullWidth, fullHeight, cropX, cropY, picture.Width, picture.Height);
}
