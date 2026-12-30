using System.Runtime.InteropServices;
using Temno.Core.Session;

namespace Temno.Media.Playback;

/// <summary>A picker gesture belongs to one preview provider, never to a project or export.</summary>
public sealed record MattePreview(string MediaRef, string? ClipId, byte R, byte G, byte B, MatteColor? Source = null)
{
    internal VideoFrame Substitute(VideoFrame input, string mediaRef, string clipId, FrameBufferPool pool)
    {
        if (mediaRef != MediaRef || (ClipId is not null && ClipId != clipId)) return input;
        // A still can share its backing store with later frames and other clips.
        using (input)
        {
            var frame = pool.Rent(input.Width, input.Height, "rgba");
            var pixels = MemoryMarshal.Cast<byte, uint>(frame.Data.AsSpan(0, input.Width * input.Height * 4));
            pixels.Fill(BitConverter.ToUInt32([R, G, B, 255]));
            if (Source?.HasTransparency == true)
                for (int i = 3; i < input.Width * input.Height * 4; i += 4)
                    frame.Data[i] = input.Data[i];
            return frame;
        }
    }
}
