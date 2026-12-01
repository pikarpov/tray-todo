using System;
using System.Collections.Generic;
using System.Threading;

namespace TrayTodo;

/// <summary>
/// The list's pixels during a drag, in horizontal strips that are filled in on demand: only the
/// part near the view is rendered when a row is grabbed, more as the list scrolls. Keeps a grab
/// fast and its memory small however long the list is. Written on the UI thread, read by the
/// overlay thread.
/// </summary>
sealed class ContentTiles
{
    public const int TileHeight = 256; // device px

    readonly int[]?[] _tiles;
    int _version;

    public ContentTiles(int width, int height)
    {
        Width = width;
        Height = height;
        _tiles = new int[]?[(height + TileHeight - 1) / TileHeight];
    }

    public int Width { get; }
    public int Height { get; }
    public int Count => _tiles.Length;

    /// <summary>Changes whenever a strip arrives.</summary>
    public int Version => Volatile.Read(ref _version);

    public int Rows(int tile) => Math.Min(TileHeight, Height - tile * TileHeight);
    public bool Has(int tile) => Volatile.Read(ref _tiles[tile]) != null;

    public void Set(int tile, int[] pixels)
    {
        Volatile.Write(ref _tiles[tile], pixels);
        Interlocked.Increment(ref _version);
    }

    /// <summary>Copies <paramref name="count"/> lines from content line <paramref name="y"/> into <paramref name="dst"/>; lines not rendered yet (or outside the content) come out as <paramref name="fallback"/>. Strips not rendered yet are added to <paramref name="missing"/>.</summary>
    public void CopyLines(int y, int count, Span<int> dst, int fallback, List<int>? missing = null)
    {
        while (count > 0)
        {
            int n;
            int[]? tile = null;
            var offset = 0;
            if (y < 0) n = Math.Min(count, -y);
            else if (y >= Height) n = count;
            else
            {
                var i = y / TileHeight;
                offset = y - i * TileHeight;
                n = Math.Min(count, Rows(i) - offset);
                tile = Volatile.Read(ref _tiles[i]);
                if (tile == null && missing != null && !missing.Contains(i)) missing.Add(i);
            }
            var part = dst.Slice(0, n * Width);
            if (tile != null) tile.AsSpan(offset * Width, n * Width).CopyTo(part);
            else part.Fill(fallback);
            dst = dst.Slice(n * Width);
            y += n;
            count -= n;
        }
    }

    /// <summary>All strips at once, from a whole picture (tests, diagnostics).</summary>
    public static ContentTiles FromPixels(int[] pixels, int width, int height)
    {
        var tiles = new ContentTiles(width, height);
        for (var i = 0; i < tiles.Count; i++)
            tiles.Set(i, pixels.AsSpan(i * TileHeight * width, tiles.Rows(i) * width).ToArray());
        return tiles;
    }
}
