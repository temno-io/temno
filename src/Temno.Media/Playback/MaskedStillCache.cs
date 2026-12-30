using Temno.Core.Editing;
using Temno.Core.Models;
using Temno.Media.Effects;

namespace Temno.Media.Playback;

/// <summary>Only stills with a static mask and no active effect. The decoder owns source validity.</summary>
internal sealed class MaskedStillCache : IDisposable
{
    private const long MaxBytes = 64L * 1024 * 1024;
    private readonly LinkedList<(object Source, string Mask, VideoFrame Picture)> _recent = [];
    private long _bytes;
    private bool _disposed;

    public VideoFrame Render(IFrameEffectsRenderer renderer, VideoFrame input, IReadOnlyList<Mask> masks,
        int frame, MaskSpace space)
    {
        MaskRasterizer.ValidateActive(masks, frame);
        if (masks.Any(m => m.Enabled && m.GeometryTrack is { IsActive: true }) || input.Data.Length > MaxBytes)
            return MaskedPicture.Render(renderer, input, null, masks, frame, space);

        var key = MaskMath.Signature(masks, frame);
        lock (_recent)
        {
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (!ReferenceEquals(input.StorageIdentity, node.Value.Source) || key != node.Value.Mask) continue;
                _recent.Remove(node);
                _recent.AddFirst(node);
                return node.Value.Picture.Share();
            }
        }

        var result = MaskedPicture.Render(renderer, input, null, masks, frame, space);
        lock (_recent)
        {
            if (_disposed) return result;
            result.BorrowedStill = true;
            _recent.AddFirst((input.StorageIdentity, key, result.Share()));
            _bytes += result.Data.Length;
            while (_bytes > MaxBytes && _recent.Last is { } oldest)
            {
                _recent.RemoveLast();
                _bytes -= oldest.Value.Picture.Data.Length;
                oldest.Value.Picture.Dispose();
            }
        }
        return result;
    }

    public void Dispose()
    {
        lock (_recent)
        {
            _disposed = true;
            foreach (var item in _recent) item.Picture.Dispose();
            _recent.Clear();
            _bytes = 0;
        }
    }
}
