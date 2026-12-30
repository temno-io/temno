using System.Globalization;

namespace Temno.Core.Export;

public readonly struct SourceTimecode : IEquatable<SourceTimecode>
{
    public int Frame { get; }
    public int Quanta { get; }
    public bool DropFrame { get; }
    public double? FrameDuration { get; }

    public SourceTimecode(int frame, int quanta, bool dropFrame, double? frameDuration = null)
    {
        Frame = frame;
        Quanta = quanta;
        DropFrame = dropFrame;
        FrameDuration = frameDuration;
    }

    public int Frames(int fps)
    {
        if (Quanta <= 0) return 0;
        return (int)Math.Round((double)Frame / Quanta * fps);
    }

    public double Seconds => Frame * (FrameDuration ?? (Quanta > 0 ? 1.0 / Quanta : 0.0));

    /// <summary>
    /// Parse SMPTE strings like "01:02:03:04" (non-drop) or "01:02:03;04" (drop-frame).
    /// Quanta is the nominal timecode base. Like a QuickTime timecode track, Frame counts
    /// actual frames, excluding the skipped labels at non-tenth minutes.
    /// </summary>
    public static bool TryParseSmpte(string? text, int quanta, out SourceTimecode tc)
    {
        tc = default;
        if (string.IsNullOrWhiteSpace(text) || quanta <= 0) return false;
        var s = text.Trim();
        var drop = s.LastIndexOf(';') > s.LastIndexOf(':');
        if (s.Contains(';') && (!drop || quanta % 30 != 0)) return false;
        s = s.Replace(';', ':');
        var parts = s.Split(':');
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hh)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mm)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ss)
            || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var ff)
            || mm > 59 || ss > 59 || ff >= quanta)
            return false;

        var skipped = drop ? quanta / 15 : 0;
        if (mm % 10 != 0 && ss == 0 && ff < skipped) return false;
        var minutes = hh * 60L + mm;
        var frame = (Int128)(minutes * 60 + ss) * quanta + ff - (minutes - minutes / 10) * skipped;
        if (frame > int.MaxValue) return false;
        tc = new SourceTimecode((int)frame, quanta, drop, drop ? 1.001 / quanta : null);
        return true;
    }

    public bool Equals(SourceTimecode other)
    {
        return Frame == other.Frame &&
               Quanta == other.Quanta &&
               DropFrame == other.DropFrame &&
               Nullable.Equals(FrameDuration, other.FrameDuration);
    }

    public override bool Equals(object? obj) => obj is SourceTimecode other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Frame, Quanta, DropFrame, FrameDuration);

    public static bool operator ==(SourceTimecode left, SourceTimecode right) => left.Equals(right);

    public static bool operator !=(SourceTimecode left, SourceTimecode right) => !left.Equals(right);
}
