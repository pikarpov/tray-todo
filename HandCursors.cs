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
/// the display's scale. The open hand is published as the "GrabCursor" app resource.
/// </summary>
static class HandCursors
{
    public static Cursor? Open { get; private set; }
    public static Cursor? Closed { get; private set; }
    static double _scale;

    public static void Update(double scale)
    {
        if (Math.Abs(scale - _scale) < 0.01) return;
        _scale = scale;
        try
        {
            Open = Make(scale, closed: false);
            Closed = Make(scale, closed: true);
            Application.Current.Resources["GrabCursor"] = Open;
        }
        catch
        {
            Open = Closed = Cursors.Hand; // never fail over a cursor
            Application.Current.Resources["GrabCursor"] = Cursors.Hand;
        }
    }

    // ---- shapes, in a 32x32 design box ----

    static Geometry Hand(bool closed, out Geometry creases)
    {
        const double finger = 3.7;
        var round = new Pen(Brushes.Black, finger) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        // Finger x positions and fingertip heights: spread and tall when open, curled when closed.
        double[] xs = { 12.2, 16.0, 19.8, 23.4 };
        double[] tips = closed ? new[] { 12.5, 11.5, 12.0, 13.5 } : new[] { 6.0, 4.0, 5.0, 8.5 };

        Geometry shape = new RectangleGeometry(new Rect(10.2, 13.5, 15.2, 14.5), 5, 5); // palm
        for (var i = 0; i < xs.Length; i++)
            shape = Union(shape, Widen(new Point(xs[i], tips[i]), new Point(xs[i], 18), round));

        // Thumb: sticks out to the side when open, tucked when closed.
        shape = Union(shape, closed
            ? Widen(new Point(11, 21.5), new Point(8.2, 17.5), round)
            : Widen(new Point(11.5, 22), new Point(5.5, 15.5), round));

        // Thin lines between fingers so they read as separate.
        var group = new GeometryGroup();
        for (var i = 0; i < xs.Length - 1; i++)
        {
            var mid = (xs[i] + xs[i + 1]) / 2;
            var top = Math.Max(tips[i], tips[i + 1]) + (closed ? 1.2 : 2.5);
            group.Children.Add(new LineGeometry(new Point(mid, top), new Point(mid, closed ? 15.5 : 16.5)));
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
        var bgra = Render(scale, closed);
        var stride = size * 4;
        var pixels = new byte[stride * size];
        bgra.CopyPixels(pixels, stride, 0);

        var hotspot = (int)Math.Round(16 * scale);
        return new Cursor(new MemoryStream(PackCur(pixels, size, hotspot, hotspot)), scaleWithDpi: false);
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
            dc.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.4) { LineJoin = PenLineJoin.Round }, hand);
            dc.DrawGeometry(null, new Pen(Brushes.Black, 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, creases);
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
    }

    /// <summary>Single-image .cur: ICONDIR + ICONDIRENTRY (with hotspot) + 32-bit DIB + AND mask.</summary>
    static byte[] PackCur(byte[] bgraTopDown, int size, int hotX, int hotY)
    {
        var stride = size * 4;
        var maskStride = (size + 31) / 32 * 4;
        var dibSize = 40 + stride * size + maskStride * size;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((short)0); w.Write((short)2); w.Write((short)1);                    // ICONDIR: cursor, 1 image
        w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0); w.Write((byte)0);
        w.Write((short)hotX); w.Write((short)hotY);                                 // hotspot
        w.Write(dibSize); w.Write(22);                                              // size, offset
        w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32); // BITMAPINFOHEADER
        w.Write(0); w.Write(stride * size + maskStride * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (var y = size - 1; y >= 0; y--) w.Write(bgraTopDown, y * stride, stride); // bottom-up rows
        w.Write(new byte[maskStride * size]);                                       // AND mask (alpha wins)
        w.Flush();
        return ms.ToArray();
    }
}
