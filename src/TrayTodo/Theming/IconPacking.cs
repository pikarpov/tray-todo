using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrayTodo;

/// <summary>
/// Turns a WPF-rendered bitmap into Windows icon/cursor data, so the tray icon and the hand cursors
/// are drawn with WPF instead of System.Drawing/WinForms.
/// </summary>
static class IconPacking
{
    /// <summary>Straight-alpha BGRA pixels, top-down rows.</summary>
    public static byte[] Pixels(BitmapSource source, out int size)
    {
        var bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        size = bgra.PixelWidth;
        var pixels = new byte[size * 4 * bgra.PixelHeight];
        bgra.CopyPixels(pixels, size * 4, 0);
        return pixels;
    }

    /// <summary>
    /// Icon image resource: BITMAPINFOHEADER + 32-bit bottom-up pixels + AND mask (alpha wins).
    /// This is what CreateIconFromResourceEx takes, and the body of an .ico/.cur entry.
    /// </summary>
    public static byte[] Dib(byte[] bgraTopDown, int size)
    {
        var stride = size * 4;
        var maskStride = (size + 31) / 32 * 4;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(stride * size + maskStride * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (var y = size - 1; y >= 0; y--) w.Write(bgraTopDown, y * stride, stride);
        w.Write(new byte[maskStride * size]);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>Single-image .cur file: ICONDIR + ICONDIRENTRY (with hotspot) + DIB.</summary>
    public static byte[] Cur(byte[] bgraTopDown, int size, int hotX, int hotY)
    {
        var dib = Dib(bgraTopDown, size);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((short)0); w.Write((short)2); w.Write((short)1);                    // ICONDIR: cursor, 1 image
        w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0); w.Write((byte)0);
        w.Write((short)hotX); w.Write((short)hotY);                                 // hotspot
        w.Write(dib.Length); w.Write(22);                                           // size, offset
        w.Write(dib);
        w.Flush();
        return ms.ToArray();
    }
}
