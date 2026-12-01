using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrayTodo;

/// <summary>
/// Open-palm ("grab") and closed-fist ("grabbing") cursors for drag-to-reorder. Windows has no
/// built-in ones, so they are drawn here as vector shapes and packed into in-memory .cur files at
/// the display's scale, on first use. The open hand is published as the "GrabCursor" app resource.
/// </summary>
static class HandCursors
{
    static Cursor? _open, _closed;
    static double _scale;

    /// <summary>
    /// Builds the cursors for this DPI scale on first use (hovering a drag handle), not at startup,
    /// and publishes the open hand as the "GrabCursor" resource. Cheap when already current.
    /// </summary>
    public static void Ensure(double scale)
    {
        if (_open != null && Math.Abs(scale - _scale) < 0.01) return;
        _scale = scale;
        try
        {
            _open = Make(scale, closed: false);
            _closed = Make(scale, closed: true);
        }
        catch
        {
            _open = _closed = Cursors.Hand; // never fail over a cursor
        }
        Application.Current.Resources["GrabCursor"] = _open;
    }

    public static Cursor Closed => _closed ?? Cursors.Hand;

    // ---- shapes, in a 32x32 design box ----

    // Compact and slim, roughly the visual weight of the standard arrow cursor: the hand spans
    // about 13x17 units of the 32x32 box, fingers 2.4 wide, 1-unit outline.
    static Geometry Hand(bool closed, out Geometry creases)
    {
        const double finger = 2.4;
        var round = new Pen(Brushes.Black, finger) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        // Finger x positions and fingertip heights: tall when open, curled when closed.
        double[] xs = { 13.0, 15.7, 18.4, 21.0 };
        double[] tips = closed ? new[] { 14.0, 13.3, 13.8, 15.0 } : new[] { 9.5, 8.0, 8.8, 11.0 };
        const double base_ = 17.5;

        Geometry shape = new RectangleGeometry(new Rect(11.8, 14.5, 10.4, 10.0), 3.6, 3.6); // palm
        for (var i = 0; i < xs.Length; i++)
            shape = Union(shape, Widen(new Point(xs[i], tips[i]), new Point(xs[i], base_), round));

        // Thumb: angled out when open, tucked when closed.
        shape = Union(shape, closed
            ? Widen(new Point(12.4, 20.5), new Point(10.6, 18.0), round)
            : Widen(new Point(12.6, 21.0), new Point(9.0, 17.2), round));

        // Hairlines between fingers so they read as separate.
        var group = new GeometryGroup();
        for (var i = 0; i < xs.Length - 1; i++)
        {
            var mid = (xs[i] + xs[i + 1]) / 2;
            var top = Math.Max(tips[i], tips[i + 1]) + (closed ? 0.6 : 1.4);
            group.Children.Add(new LineGeometry(new Point(mid, top), new Point(mid, closed ? 15.6 : 16.4)));
        }
        creases = group;
        return shape;
    }

    static Geometry Widen(Point a, Point b, Pen pen) => new LineGeometry(a, b).GetWidenedPathGeometry(pen);

    static Geometry Union(Geometry a, Geometry b) => Geometry.Combine(a, b, GeometryCombineMode.Union, null);

    // ---- rendering + .cur packing ----

    static Cursor Make(double scale, bool closed)
    {
        var size = (int)Math.Round(32 * scale);
        var pixels = IconPacking.Pixels(Render(scale, closed), out _);

        var hotspot = (int)Math.Round(16.5 * scale); // palm center
        return new Cursor(new MemoryStream(IconPacking.Cur(pixels, size, hotspot, hotspot)), scaleWithDpi: false);
    }

    /// <summary>The cursor image itself (also used by --render-screenshot for a preview).</summary>
    public static BitmapSource Render(double scale, bool closed)
    {
        var size = (int)Math.Round(32 * scale);
        var hand = Hand(closed, out var creases);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.0) { LineJoin = PenLineJoin.Round }, hand);
            dc.DrawGeometry(null, new Pen(Brushes.Black, 0.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, creases);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
    }
}
