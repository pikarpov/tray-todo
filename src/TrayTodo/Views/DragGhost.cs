using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace TrayTodo;

/// <summary>
/// The lifted row of a drag: the row on a rounded card with a soft drop shadow, as one premultiplied
/// BGRA image with <see cref="Pad"/> of room on every side for the shadow.
/// </summary>
/// <remarks>
/// Rendering the shadow (a <see cref="DropShadowEffect"/>, i.e. a blur) in software costs several
/// milliseconds per grab. But the shadow is black and only depends on the card's alpha (its rounded
/// shape times the row's own alpha), not on what the row shows. So the finished image is
/// <list type="bullet">
/// <item>alpha: card + shadow, which depends only on the row's size and alpha;</item>
/// <item>color: the row's pixels times the card's rounded-corner coverage.</item>
/// </list>
/// Both are kept from the last grabs; a grab of a row with the same size and alpha (a hovered row is
/// opaque but for its rounded corners, so every one-line row has the same) only renders the row
/// itself and combines. Anything else renders through the effect, and remembers the result's alpha.
/// </remarks>
static class DragGhost
{
    public const double Pad = 24;
    const double Radius = 6;
    static readonly DropShadowEffect Shadow = MakeShadow();

    static DropShadowEffect MakeShadow()
    {
        var e = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.3 };
        e.Freeze();
        return e;
    }

    public readonly record struct Image(int[] Pixels, int Width, int Height);

    /// <summary>The row as it looks, in device pixels (the caller hides what shouldn't show, such as the delete button).</summary>
    public static RenderTargetBitmap Snapshot(FrameworkElement row) => Snapshot(row, VisualTreeHelper.GetDpi(row));

    public static RenderTargetBitmap Snapshot(FrameworkElement row, DpiScale dpi)
    {
        double w = row.ActualWidth, h = row.ActualHeight;
        var bmp = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(w * dpi.DpiScaleX)), Math.Max(1, (int)Math.Ceiling(h * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Draw through a VisualBrush so the row's offset in its parent doesn't shift the image.
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new VisualBrush(row), null, new Rect(0, 0, w, h));
        bmp.Render(dv);
        return bmp;
    }

    /// <summary>Diagnostics: whether the last <see cref="Bake"/> reused a remembered shadow.</summary>
    public static bool LastWasCached;

    /// <param name="RowAlpha">The row snapshot's alpha (its shape, which the shadow follows).</param>
    /// <param name="Alpha">The finished image's alpha: card + shadow.</param>
    /// <param name="Cover">The card's coverage of each row pixel (less than full on the rounded corners).</param>
    sealed record Shape(double W, double H, DpiScale Dpi, byte[] RowAlpha, byte[] Alpha, byte[] Cover, int Fw, int Fh);

    // The last few shapes (rows of one, two, three lines): ~130 KB each for a one-line row at 150 %.
    static readonly List<Shape> Shapes = new();
    const int MaxShapes = 3;

    /// <summary>
    /// While the popup is hidden: keep only the most recent shape, so the first grab after it opens
    /// again (almost always a one-line row, like the last one) doesn't render the shadow.
    /// </summary>
    public static void Trim()
    {
        if (Shapes.Count > 1) Shapes.RemoveRange(1, Shapes.Count - 1);
    }

    /// <summary>The row snapshot (<paramref name="w"/> × <paramref name="h"/> DIPs) on its card with the shadow.</summary>
    public static Image Bake(BitmapSource row, double w, double h, DpiScale dpi)
    {
        LastWasCached = false;
        int rw = row.PixelWidth, rh = row.PixelHeight;
        double px = Pad * dpi.DpiScaleX, py = Pad * dpi.DpiScaleY;
        // The card must sit on whole device pixels to match the effect's output exactly.
        if (!Whole(px) || !Whole(py) || rw != Math.Round(w * dpi.DpiScaleX) || rh != Math.Round(h * dpi.DpiScaleY) ||
            !Whole(w * dpi.DpiScaleX) || !Whole(h * dpi.DpiScaleY))
            return BakeWithEffect(row, w, h, dpi);

        var rowPixels = new int[rw * rh];
        row.CopyPixels(rowPixels, rw * 4, 0);
        var rowAlpha = new byte[rowPixels.Length];
        for (var i = 0; i < rowPixels.Length; i++) rowAlpha[i] = (byte)((uint)rowPixels[i] >> 24);

        int ox = (int)Math.Round(px), oy = (int)Math.Round(py);
        Shape? shape = null;
        for (var i = 0; i < Shapes.Count; i++)
        {
            var c = Shapes[i];
            if (c.W == w && c.H == h && c.Dpi.DpiScaleX == dpi.DpiScaleX && c.Dpi.DpiScaleY == dpi.DpiScaleY &&
                c.RowAlpha.AsSpan().SequenceEqual(rowAlpha))
            {
                shape = c;
                Shapes.RemoveAt(i);
                Shapes.Insert(0, c);
                break;
            }
        }
        if (shape == null)
        {
            var baked = BakeWithEffect(row, w, h, dpi);
            var card = Render(Brushes.Black, w, h, dpi, null);
            var alpha = new byte[baked.Pixels.Length];
            for (var i = 0; i < alpha.Length; i++) alpha[i] = (byte)((uint)baked.Pixels[i] >> 24);
            var cover = new byte[rw * rh];
            for (var y = 0; y < rh; y++)
                for (var x = 0; x < rw; x++)
                    cover[y * rw + x] = (byte)((uint)card.Pixels[(y + oy) * card.Width + ox + x] >> 24);
            Shapes.Insert(0, new Shape(w, h, dpi, rowAlpha, alpha, cover, baked.Width, baked.Height));
            if (Shapes.Count > MaxShapes) Shapes.RemoveAt(Shapes.Count - 1);
            return baked;
        }

        LastWasCached = true;
        var (a, cov, fw, fh) = (shape.Alpha, shape.Cover, shape.Fw, shape.Fh);
        var pixels = new int[fw * fh];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = a[i] << 24; // the shadow: black
        for (var y = 0; y < rh; y++)
        {
            var o = (y + oy) * fw + ox;
            var r = y * rw;
            for (var x = 0; x < rw; x++, o++, r++)
            {
                int c = cov[r], p = rowPixels[r];
                if (c == 0) continue;
                if (c == 255) { pixels[o] = a[o] << 24 | (p & 0xFFFFFF); continue; }
                pixels[o] = a[o] << 24 | Mul((p >> 16) & 0xFF, c) << 16 | Mul((p >> 8) & 0xFF, c) << 8 | Mul(p & 0xFF, c);
            }
        }
        return new Image(pixels, fw, fh);
    }

    static bool Whole(double v) => Math.Abs(v - Math.Round(v)) < 1e-6;

    static int Mul(int v, int c) => (v * c + 127) / 255;

    /// <summary>The original way: the card with a <see cref="DropShadowEffect"/>, rendered (in software, a blur each time).</summary>
    public static Image BakeWithEffect(BitmapSource row, double w, double h, DpiScale dpi) =>
        Render(new ImageBrush(row), w, h, dpi, Shadow);

    static Image Render(Brush fill, double w, double h, DpiScale dpi, Effect? effect)
    {
        var card = new Border
        {
            Width = w,
            Height = h,
            Margin = new Thickness(Pad),
            CornerRadius = new CornerRadius(Radius),
            Background = fill,
            Effect = effect,
        };
        var host = new Grid { Children = { card } };
        double fw = w + 2 * Pad, fh = h + 2 * Pad;
        host.Measure(new Size(fw, fh));
        host.Arrange(new Rect(0, 0, fw, fh));
        var bmp = new RenderTargetBitmap(
            (int)Math.Ceiling(fw * dpi.DpiScaleX), (int)Math.Ceiling(fh * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(host);
        var pixels = new int[bmp.PixelWidth * bmp.PixelHeight];
        bmp.CopyPixels(pixels, bmp.PixelWidth * 4, 0);
        return new Image(pixels, bmp.PixelWidth, bmp.PixelHeight);
    }
}
