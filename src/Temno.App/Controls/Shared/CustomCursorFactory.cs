using System.Runtime.InteropServices;
using Microsoft.UI.Input;

namespace Temno.App.Controls.Shared;

/// <summary>
/// Builds DPI-aware custom WinUI <see cref="InputCursor"/> instances backed by 32-bit ARGB Win32
/// <c>HCURSOR</c> bitmaps via <c>IInputCursorStaticsInterop.CreateFromHCursor</c>.
/// Used for directional curved double-arrow rotation cursors that <see cref="InputSystemCursorShape"/>
/// does not provide.
/// </summary>
internal static class CustomCursorFactory
{
    private const double BaseLogicalSize = 24.0;

    /// <summary>Computes the quantized pixel cursor size for the current XAML rasterization scale.</summary>
    public static int PixelSizeForScale(double rasterizationScale)
    {
        var scale = double.IsFinite(rasterizationScale) ? Math.Clamp(rasterizationScale, 1.0, 3.0) : 1.0;
        var px = (int)Math.Round(BaseLogicalSize * scale, MidpointRounding.AwayFromZero);
        return Math.Clamp(px % 2 == 0 ? px : px + 1, 20, 72);
    }

    /// <summary>
    /// Creates an anti-aliased white-filled, dark-outlined curved double-arrow rotate cursor
    /// oriented to <paramref name="bucket"/> (<c>0..7</c> in 45° clockwise steps from East = 0°,
    /// matching <c>PreviewTransformHandles.RotateCursorBucketForCorner</c>).
    /// Caller owns and must dispose the returned <see cref="InputCursor"/>.
    /// </summary>
    public static InputCursor? CreateRotateCursor(int bucket, int pixelSize)
    {
        var size = Math.Clamp(pixelSize, 16, 72);
        var normalizedBucket = ((bucket % 8) + 8) % 8;
        var angleRad = normalizedBucket * (Math.PI / 4.0);
        var pixels = RenderRotateGlyphBgra(size, angleRad);
        return CreateFromBgraPixels(pixels, size, size, size / 2, size / 2);
    }

    private static byte[] RenderRotateGlyphBgra(int size, double outwardAngleRad)
    {
        var bgra = new byte[size * size * 4];

        // Canonical glyph sits in normalized [-1, +1] space for outward = 0° (East),
        // wrapping around a box located to the left (-X). Rotate sampling point by -outwardAngleRad.
        var cos = Math.Cos(-outwardAngleRad);
        var sin = Math.Sin(-outwardAngleRad);

        const double arcCx = -0.52;
        const double arcCy = 0.0;
        const double arcR = 0.70;
        const double arcHalfAngle = 46.0 * Math.PI / 180.0;
        const double tipAngle = 62.0 * Math.PI / 180.0;
        const double baseAngle = 39.0 * Math.PI / 180.0;
        const double wingHalfSpan = 0.25;
        const double strokeHalf = 0.072;
        const double outlineWidth = 0.088;

        // Top arrowhead (at -theta) and bottom arrowhead (at +theta) in canonical space.
        var (t1x, t1y) = Polar(arcCx, arcCy, arcR, -tipAngle);
        var (b1ox, b1oy) = Polar(arcCx, arcCy, arcR + wingHalfSpan, -baseAngle);
        var (b1ix, b1iy) = Polar(arcCx, arcCy, arcR - wingHalfSpan, -baseAngle);

        var (t2x, t2y) = Polar(arcCx, arcCy, arcR, tipAngle);
        var (b2ox, b2oy) = Polar(arcCx, arcCy, arcR + wingHalfSpan, baseAngle);
        var (b2ix, b2iy) = Polar(arcCx, arcCy, arcR - wingHalfSpan, baseAngle);

        var (e1x, e1y) = Polar(arcCx, arcCy, arcR, -arcHalfAngle);
        var (e2x, e2y) = Polar(arcCx, arcCy, arcR, arcHalfAngle);

        var pxUnit = 2.0 / size;
        var aaHalf = 0.65 * pxUnit;

        for (var y = 0; y < size; y++)
        {
            var ny = ((y + 0.5) / size) * 2.0 - 1.0;
            for (var x = 0; x < size; x++)
            {
                var nx = ((x + 0.5) / size) * 2.0 - 1.0;

                // Rotate into canonical cursor coordinates.
                var lx = nx * cos - ny * sin;
                var ly = nx * sin + ny * cos;

                var dArc = ArcCenterDistance(lx, ly, arcCx, arcCy, arcR, arcHalfAngle, e1x, e1y, e2x, e2y) - strokeHalf;
                var dTri1 = SignedTriangleDistance(lx, ly, t1x, t1y, b1ox, b1oy, b1ix, b1iy);
                var dTri2 = SignedTriangleDistance(lx, ly, t2x, t2y, b2ix, b2iy, b2ox, b2oy);
                var d = Math.Min(dArc, Math.Min(dTri1, dTri2));

                var borderCov = SmoothStep(outlineWidth + aaHalf, outlineWidth - aaHalf, d);
                if (borderCov <= 1e-4)
                    continue;

                var fillCov = SmoothStep(aaHalf, -aaHalf, d);

                // Crisp white core (#FFFFFF) over dark outline (#101114), premultiplied BGRA.
                const double borderR = 16.0;
                const double borderG = 17.0;
                const double borderB = 20.0;
                const double borderMaxA = 0.94;

                var outA = Math.Clamp(fillCov + borderCov * borderMaxA * (1.0 - fillCov), 0.0, 1.0);
                var premulR = 255.0 * fillCov + borderR * borderCov * borderMaxA * (1.0 - fillCov);
                var premulG = 255.0 * fillCov + borderG * borderCov * borderMaxA * (1.0 - fillCov);
                var premulB = 255.0 * fillCov + borderB * borderCov * borderMaxA * (1.0 - fillCov);

                var idx = (y * size + x) * 4;
                bgra[idx + 0] = (byte)Math.Clamp((int)Math.Round(premulB), 0, 255);
                bgra[idx + 1] = (byte)Math.Clamp((int)Math.Round(premulG), 0, 255);
                bgra[idx + 2] = (byte)Math.Clamp((int)Math.Round(premulR), 0, 255);
                bgra[idx + 3] = (byte)Math.Clamp((int)Math.Round(outA * 255.0), 0, 255);
            }
        }

        return bgra;
    }

    private static (double X, double Y) Polar(double cx, double cy, double r, double rad)
        => (cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));

    private static double ArcCenterDistance(
        double x,
        double y,
        double cx,
        double cy,
        double r,
        double halfAngle,
        double e1x,
        double e1y,
        double e2x,
        double e2y)
    {
        var dx = x - cx;
        var dy = y - cy;
        var theta = Math.Atan2(dy, dx);
        if (Math.Abs(theta) <= halfAngle)
            return Math.Abs(Math.Sqrt(dx * dx + dy * dy) - r);

        var d1 = Math.Sqrt((x - e1x) * (x - e1x) + (y - e1y) * (y - e1y));
        var d2 = Math.Sqrt((x - e2x) * (x - e2x) + (y - e2y) * (y - e2y));
        return Math.Min(d1, d2);
    }

    private static double SignedTriangleDistance(
        double px, double py,
        double ax, double ay,
        double bx, double by,
        double cx, double cy)
    {
        var d0 = SegmentDistanceSq(px, py, ax, ay, bx, by);
        var d1 = SegmentDistanceSq(px, py, bx, by, cx, cy);
        var d2 = SegmentDistanceSq(px, py, cx, cy, ax, ay);
        var dist = Math.Sqrt(Math.Min(d0, Math.Min(d1, d2)));

        var c0 = Cross(bx - ax, by - ay, px - ax, py - ay);
        var c1 = Cross(cx - bx, cy - by, px - bx, py - by);
        var c2 = Cross(ax - cx, ay - cy, px - cx, py - cy);
        var inside = (c0 >= 0 && c1 >= 0 && c2 >= 0) || (c0 <= 0 && c1 <= 0 && c2 <= 0);
        return inside ? -dist : dist;
    }

    private static double SegmentDistanceSq(double px, double py, double ax, double ay, double bx, double by)
    {
        var abx = bx - ax;
        var aby = by - ay;
        var denom = abx * abx + aby * aby;
        var t = denom > 1e-12 ? Math.Clamp(((px - ax) * abx + (py - ay) * aby) / denom, 0.0, 1.0) : 0.0;
        var dx = px - (ax + t * abx);
        var dy = py - (ay + t * aby);
        return dx * dx + dy * dy;
    }

    private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        if (Math.Abs(edge1 - edge0) <= 1e-12)
            return x >= edge1 ? 1.0 : 0.0;
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static InputCursor? CreateFromBgraPixels(byte[] bgra, int width, int height, int hotspotX, int hotspotY)
    {
        var header = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = width,
            bV5Height = -height, // top-down DIB
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = BI_BITFIELDS,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000,
        };

        var hColor = CreateDIBSection(0, ref header, DIB_RGB_COLORS, out var bitsPtr, 0, 0);
        if (hColor == 0 || bitsPtr == 0)
        {
            if (hColor != 0) _ = DeleteObject(hColor);
            return null;
        }

        nint hMask = 0;
        nint hCursor = 0;
        try
        {
            Marshal.Copy(bgra, 0, bitsPtr, bgra.Length);
            hMask = CreateBitmap(width, height, 1, 1, 0);
            if (hMask == 0)
                return null;

            var iconInfo = new ICONINFO
            {
                fIcon = false,
                xHotspot = hotspotX,
                yHotspot = hotspotY,
                hbmMask = hMask,
                hbmColor = hColor,
            };

            hCursor = CreateIconIndirect(ref iconInfo);
            if (hCursor == 0)
                return null;

            return CreateInputCursor(hCursor);
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (hCursor != 0) _ = DestroyIcon(hCursor);
            if (hMask != 0) _ = DeleteObject(hMask);
            if (hColor != 0) _ = DeleteObject(hColor);
        }
    }

    private static InputCursor? CreateInputCursor(nint cursorHandle)
    {
        const string RuntimeClass = "Microsoft.UI.Input.InputCursor";
        Marshal.ThrowExceptionForHR(WindowsCreateString(RuntimeClass, RuntimeClass.Length, out var className));
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(
                className,
                typeof(IInputCursorStaticsInterop).GUID,
                out var interop));
            Marshal.ThrowExceptionForHR(interop.CreateFromHCursor(cursorHandle, out var cursorAbi));
            if (cursorAbi == 0)
                return null;

            try
            {
                return WinRT.MarshalInspectable<InputCursor>.FromAbi(cursorAbi);
            }
            finally
            {
                WinRT.MarshalInspectable<InputCursor>.DisposeAbi(cursorAbi);
            }
        }
        finally
        {
            _ = WindowsDeleteString(className);
        }
    }

    private const uint BI_BITFIELDS = 3;
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width;
        public int bV5Height;
        public ushort bV5Planes;
        public ushort bV5BitCount;
        public uint bV5Compression;
        public uint bV5SizeImage;
        public int bV5XPelsPerMeter;
        public int bV5YPelsPerMeter;
        public uint bV5ClrUsed;
        public uint bV5ClrImportant;
        public uint bV5RedMask;
        public uint bV5GreenMask;
        public uint bV5BlueMask;
        public uint bV5AlphaMask;
        public uint bV5CSType;
        public int bV5Endpoints0;
        public int bV5Endpoints1;
        public int bV5Endpoints2;
        public int bV5Endpoints3;
        public int bV5Endpoints4;
        public int bV5Endpoints5;
        public int bV5Endpoints6;
        public int bV5Endpoints7;
        public int bV5Endpoints8;
        public uint bV5GammaRed;
        public uint bV5GammaGreen;
        public uint bV5GammaBlue;
        public uint bV5Intent;
        public uint bV5ProfileData;
        public uint bV5ProfileSize;
        public uint bV5Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [ComImport]
    [Guid("AC6F5065-90C4-46CE-BEB7-05E138E54117")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInputCursorStaticsInterop
    {
        [PreserveSig]
        int GetIids(out uint iidCount, out nint iids);

        [PreserveSig]
        int GetRuntimeClassName(out nint className);

        [PreserveSig]
        int GetTrustLevel(out int trustLevel);

        [PreserveSig]
        int CreateFromHCursor(nint cursor, out nint inputCursor);
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(
        nint hdc,
        [In] ref BITMAPV5HEADER pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, nint lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconIndirect([In] ref ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(
        nint activatableClassId,
        [MarshalAs(UnmanagedType.LPStruct)] Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IInputCursorStaticsInterop factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(
        string sourceString,
        int length,
        out nint @string);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint @string);
}
