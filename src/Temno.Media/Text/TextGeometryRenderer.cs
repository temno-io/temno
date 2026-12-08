using System.Numerics;
using System.Runtime.Versioning;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;

namespace Temno.Media.Text;

/// <summary>
/// Draws a DirectWrite layout as real glyph geometry so outlines are stroked shapes with round
/// joins (Mac strokes glyph paths too) instead of the text stamped at offsets. One instance draws
/// one pass: stroke, fill, or both, with the brush and width handed to <see cref="Draw"/>.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class TextGeometryRenderer : TextRendererBase
{
    private readonly ID2D1Factory _factory;
    private ID2D1RenderTarget? _target;
    private ID2D1Brush? _brush;
    private ID2D1StrokeStyle? _strokeStyle;
    private float _strokeWidth;
    private bool _fill;

    public TextGeometryRenderer(ID2D1Factory factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// Draws <paramref name="layout"/> at <paramref name="origin"/> on <paramref name="target"/> under
    /// the target's current transform. A positive <paramref name="strokeWidth"/> strokes the glyph
    /// outlines centred on the edge; <paramref name="fill"/> also fills them.
    /// </summary>
    public void Draw(
        ID2D1RenderTarget target,
        IDWriteTextLayout layout,
        Vector2 origin,
        ID2D1Brush brush,
        float strokeWidth,
        ID2D1StrokeStyle? strokeStyle,
        bool fill)
    {
        _target = target;
        _brush = brush;
        _strokeWidth = strokeWidth;
        _strokeStyle = strokeStyle;
        _fill = fill;
        try
        {
            layout.Draw(IntPtr.Zero, this, origin.X, origin.Y);
        }
        finally
        {
            _target = null;
            _brush = null;
            _strokeStyle = null;
        }
    }

    public override RawBool IsPixelSnappingDisabled(IntPtr clientDrawingContext) => true;

    public override Matrix3x2 GetCurrentTransform(IntPtr clientDrawingContext)
        => _target?.Transform ?? Matrix3x2.Identity;

    public override float GetPixelsPerDip(IntPtr clientDrawingContext) => 1f;

    public override void DrawGlyphRun(
        IntPtr clientDrawingContext,
        float baselineOriginX,
        float baselineOriginY,
        MeasuringMode measuringMode,
        GlyphRun glyphRun,
        GlyphRunDescription glyphRunDescription,
        IUnknown clientDrawingEffect)
    {
        if (_target is null || _brush is null || glyphRun.FontFace is null) return;
        if (glyphRun.Indices is not { Length: > 0 }) return;

        using var geometry = _factory.CreatePathGeometry();
        using (var sink = geometry.Open())
        {
            glyphRun.FontFace.GetGlyphRunOutline(
                glyphRun.FontEmSize,
                glyphRun.Indices,
                glyphRun.Advances,
                glyphRun.Offsets,
                glyphRun.IsSideways,
                (glyphRun.BidiLevel & 1) != 0,
                sink);
            sink.Close();
        }

        var saved = _target.Transform;
        _target.Transform = Matrix3x2.CreateTranslation(baselineOriginX, baselineOriginY) * saved;
        try
        {
            if (_strokeWidth > 0)
            {
                if (_strokeStyle is not null)
                    _target.DrawGeometry(geometry, _brush, _strokeWidth, _strokeStyle);
                else
                    _target.DrawGeometry(geometry, _brush, _strokeWidth);
            }
            if (_fill)
                _target.FillGeometry(geometry, _brush);
        }
        finally
        {
            _target.Transform = saved;
        }
    }
}
