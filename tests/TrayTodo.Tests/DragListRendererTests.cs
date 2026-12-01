using TrayTodo;
using Xunit;

namespace TrayTodo.Tests;

public class DragListRendererTests
{
    const int Bg = unchecked((int)0xFF202020);
    const int W = 4;

    // Five 10 px rows (colors 1..5) on a 60 px tall content; row 5 is "Add a task" and never moves.
    static int Color(int row) => unchecked((int)0xFF000000) | row;

    static DragListRenderer.Setup Setup(int from, int viewHeight = 60, double scroll = 0)
    {
        var content = new int[W * 60];
        for (var y = 0; y < 60; y++)
            for (var x = 0; x < W; x++)
                content[y * W + x] = y < 50 ? (y / 10 == from ? Bg : Color(y / 10 + 1)) : Bg; // dragged row's slot is empty
        var others = Enumerable.Range(0, 4).Where(i => i != from).ToArray();
        return new DragListRenderer.Setup
        {
            Content = ContentTiles.FromPixels(content, W, 60), Width = W, ContentHeight = 60, ViewHeight = viewHeight, Background = Bg,
            Index = others, Top = others.Select(i => i * 10).ToArray(), Height = others.Select(_ => 10).ToArray(),
            From = from, DragTop = from * 10, DragHeight = 10, Scroll = scroll,
        };
    }

    static int Pixel(DragListRenderer r, int y) => r.Frame[y * W];

    static void Settle(DragListRenderer r)
    {
        for (var i = 0; i < 50 && !r.Settled; i++) r.Step(0.1);
        r.Render();
    }

    [Fact]
    public void Starts_as_the_snapshot_with_an_empty_slot()
    {
        var r = new DragListRenderer(Setup(from: 1));
        Assert.True(r.Render());
        Assert.Equal(new[] { Color(1), Bg, Color(3), Color(4) }, new[] { Pixel(r, 0), Pixel(r, 10), Pixel(r, 20), Pixel(r, 30) });
        Assert.False(r.Render()); // nothing changed, nothing redrawn
    }

    [Fact]
    public void Aiming_counts_row_midpoints_above_the_dragged_rows_center()
    {
        var r = new DragListRenderer(Setup(from: 1));
        r.Aim(0); Assert.Equal(0, r.Target);   // center 5: above everything
        r.Aim(14); Assert.Equal(1, r.Target);  // center 19: below row 0's middle only
        r.Aim(16); Assert.Equal(1, r.Target);  // center 21: not yet past row 2's middle (25)
        r.Aim(21); Assert.Equal(2, r.Target);  // center 26: past it
        r.Aim(40); Assert.Equal(3, r.Target);  // past everything
    }

    [Fact]
    public void Dragging_down_slides_rows_up_into_the_old_slot()
    {
        var r = new DragListRenderer(Setup(from: 0));
        r.Aim(26); // center 31: past rows 1 (15) and 2 (25)
        Assert.Equal(2, r.Target);
        Assert.Equal(20, r.SlotTop());
        Settle(r);
        Assert.True(r.Settled);
        Assert.Equal(new[] { Color(2), Color(3), Bg, Color(4), Color(5) }, Enumerable.Range(0, 5).Select(i => Pixel(r, i * 10 + 5)).ToArray());
    }

    [Fact]
    public void Dragging_up_slides_rows_down()
    {
        var r = new DragListRenderer(Setup(from: 3));
        r.Aim(0);
        Assert.Equal(0, r.Target);
        Assert.Equal(0, r.SlotTop());
        Settle(r);
        Assert.Equal(new[] { Bg, Color(1), Color(2), Color(3), Color(5) }, Enumerable.Range(0, 5).Select(i => Pixel(r, i * 10 + 5)).ToArray());
    }

    [Fact]
    public void Rows_ease_rather_than_jump()
    {
        var r = new DragListRenderer(Setup(from: 0));
        r.Aim(26);
        r.Step(1 / 120.0);
        Assert.False(r.Settled);
        r.Render();
        Assert.Equal(Color(2), Pixel(r, 10)); // row 2 has barely started moving up
    }

    [Fact]
    public void Scroll_stays_within_the_content()
    {
        var r = new DragListRenderer(Setup(from: 0, viewHeight: 30, scroll: 10));
        Assert.Equal(30, r.MaxScroll);
        r.ScrollBy(100); Assert.Equal(30, r.ScrollPx);
        r.ScrollBy(-100); Assert.Equal(0, r.ScrollPx);
        r.ScrollBy(20);
        r.Render();
        Assert.Equal(Color(3), Pixel(r, 0)); // content row 20.. is at the top of the view
    }

    [Fact]
    public void Edge_fade_blends_over_the_list_only_when_there_is_more_to_scroll()
    {
        var s = Setup(from: 0, viewHeight: 30);
        s.HintBelow = Enumerable.Repeat(unchecked((int)0x80000000), W * 5).ToArray(); // 50% black
        s.HintBelowHeight = 5;
        s.HintBelowAlpha = 1;
        var r = new DragListRenderer(s);
        r.Render();
        Assert.Equal(unchecked((int)0xFF000001), Pixel(r, 29)); // row 3's blue (3) under 50% black
        r.ScrollBy(30); // at the bottom: the fade goes away
        for (var i = 0; i < 10; i++) r.Step(0.05);
        r.Render();
        Assert.Equal(Bg, Pixel(r, 29));
    }

    [Fact]
    public void Dragged_row_stays_between_the_first_and_last_task()
    {
        var r = new DragListRenderer(Setup(from: 1));
        Assert.Equal(0, r.MinDragTop);
        Assert.Equal(30, r.MaxDragTop); // the last task slot; "Add a task" (40..50) is off limits
        r.Aim(1000);
        Assert.Equal(3, r.Target);
        Assert.Equal(30, r.SlotTop());
    }

    [Fact]
    public void Redrawing_only_what_changed_gives_the_same_picture_as_a_full_redraw()
    {
        var s = Setup(from: 0, viewHeight: 40, scroll: 5);
        s.HintBelow = Enumerable.Repeat(unchecked((int)0x80000000), W * 5).ToArray();
        s.HintBelowHeight = 5;
        s.HintBelowAlpha = 1;
        var r = new DragListRenderer(s);
        var frame = new int[W * 40];
        // (Setup's HintAbove is set below, before the first render.)
        var full = new int[W * 40];
        s.HintAbove = Enumerable.Repeat(unchecked((int)0x40000000), W * 4).ToArray();
        s.HintAboveHeight = 4;
        var scrolls = new[] { 0.0, 3, 3, -7, 0, 12, -1, 0, 0, 2 };
        var k = 0;
        foreach (var aim in new[] { 26, 0, 14, 30, 5 })
        {
            r.Aim(aim);
            for (var i = 0; i < 12; i++)
            {
                r.ScrollBy(scrolls[k++ % scrolls.Length]); // scrolling, fades coming and going
                r.Step(1 / 120.0);
                r.Render(frame, out _, out _);
                r.RenderLines(full, 0, 40);
                Assert.Equal(full, frame);
            }
        }
    }

    [Fact]
    public void Strips_read_across_their_edges_and_stand_in_with_the_background_until_rendered()
    {
        const int h = ContentTiles.TileHeight * 2 + 10;
        var tiles = new ContentTiles(1, h);
        tiles.Set(0, Enumerable.Range(0, ContentTiles.TileHeight).ToArray());
        tiles.Set(2, Enumerable.Range(1000, 10).ToArray());
        var v = tiles.Version;
        var dst = new int[4];
        tiles.CopyLines(ContentTiles.TileHeight - 2, 4, dst, fallback: -1);
        Assert.Equal(new[] { ContentTiles.TileHeight - 2, ContentTiles.TileHeight - 1, -1, -1 }, dst); // strip 1 not rendered yet
        tiles.CopyLines(h - 2, 4, dst, fallback: -1);
        Assert.Equal(new[] { 1008, 1009, -1, -1 }, dst); // past the end
        Assert.False(tiles.Has(1));
        tiles.Set(1, new int[ContentTiles.TileHeight]);
        Assert.NotEqual(v, tiles.Version);
    }

    [Fact]
    public void A_strip_arriving_redraws_the_view_only_if_the_view_was_missing_it()
    {
        // 600 px of content, 3 strips; the view shows the first 40 lines.
        const int h = 600;
        var tiles = new ContentTiles(W, h);
        var s = Setup(from: 0, viewHeight: 40);
        s.Content = tiles;
        s.ContentHeight = h;
        var r = new DragListRenderer(s);
        var frame = new int[W * 40];
        Assert.True(r.Render(frame, out _, out _));          // first frame: all background, strip 0 missing
        tiles.Set(2, new int[W * tiles.Rows(2)]);             // far below: nothing on screen changes
        Assert.False(r.Render(frame, out _, out _));
        tiles.Set(0, Enumerable.Repeat(Color(9), W * ContentTiles.TileHeight).ToArray());
        Assert.True(r.Render(frame, out var top, out var bottom)); // the view's own strip: redraw it all
        Assert.Equal((0, 40), (top, bottom));
        Assert.Equal(Color(9), Pixel2(frame, 30));
    }

    static int Pixel2(int[] frame, int y) => frame[y * W];
}
