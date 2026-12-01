using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrayTodo;

/// <summary>
/// Renders the list for <see cref="DragOverlay"/>, strip by strip, on the UI thread: each strip is
/// the background plus the rows crossing it, each row drawn on its own (small images: crisp at any
/// list length, and independent of where the list is scrolled). Only the strips near the view are
/// rendered; <see cref="Ensure"/> adds more as the drag scrolls.
/// </summary>
sealed class DragSnapshot
{
    readonly List<(Visual Row, Rect Area)> _rows; // DIPs, content coordinates
    readonly Brush _background;
    readonly DpiScale _dpi;
    readonly double _width;
    RenderTargetBitmap? _target; // reused for every full-height strip

    public DragSnapshot(List<(Visual Row, Rect Area)> rows, Brush background, DpiScale dpi, double width, double height)
    {
        (_rows, _background, _dpi, _width) = (rows, background, dpi, width);
        Tiles = new ContentTiles(
            Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(height * dpi.DpiScaleY)));
    }

    public ContentTiles Tiles { get; }

    /// <summary>Renders whatever is still missing of content lines [<paramref name="top"/>, <paramref name="bottom"/>) (device px).</summary>
    public void Ensure(int top, int bottom)
    {
        var first = Math.Max(0, top / ContentTiles.TileHeight);
        var last = Math.Min(Tiles.Count - 1, (Math.Max(top, bottom) - 1) / ContentTiles.TileHeight);
        for (var i = first; i <= last; i++)
            if (!Tiles.Has(i)) Render(i);
    }

    /// <summary>
    /// <paramref name="visual"/> as a brush showing exactly its own <paramref name="size"/>. A
    /// VisualBrush draws a visual at its offset within its parent, so the view box starts there.
    /// </summary>
    public static VisualBrush Brush(Visual visual, Size size) => new(visual)
    {
        ViewboxUnits = BrushMappingMode.Absolute,
        Viewbox = new Rect((Point)VisualTreeHelper.GetOffset(visual), size),
        Stretch = Stretch.Fill,
    };

    void Render(int tile)
    {
        var rows = Tiles.Rows(tile);
        var top = tile * ContentTiles.TileHeight / _dpi.DpiScaleY;
        var height = rows / _dpi.DpiScaleY;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(_background, null, new Rect(0, 0, _width, height));
            foreach (var (row, area) in _rows)
            {
                if (area.Bottom <= top || area.Top >= top + height) continue;
                dc.DrawRectangle(Brush(row, area.Size), null, new Rect(area.X, area.Y - top, area.Width, area.Height));
            }
        }
        RenderTargetBitmap bmp;
        if (rows == ContentTiles.TileHeight)
        {
            bmp = _target ??= new RenderTargetBitmap(Tiles.Width, rows, _dpi.PixelsPerInchX, _dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Clear();
        }
        else bmp = new RenderTargetBitmap(Tiles.Width, rows, _dpi.PixelsPerInchX, _dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var pixels = new int[Tiles.Width * rows];
        bmp.CopyPixels(pixels, Tiles.Width * 4, 0);
        Tiles.Set(tile, pixels);
    }
}
