using System;

namespace TrayTodo;

/// <summary>
/// What the list looks like during a drag, worked out in plain managed code (no windows, no WPF),
/// so <see cref="DragOverlay"/> can run it on its own thread and tests can check it.
/// Everything is in device pixels, in list-content coordinates (0 = top of the scrollable content).
/// </summary>
sealed class DragListRenderer
{
    public sealed class Setup
    {
        /// <summary>Opaque premultiplied BGRA pixels of the list content, <see cref="Width"/> wide, without the dragged row.</summary>
        public required ContentTiles Content;
        public required int Width, ContentHeight, ViewHeight;
        public required int Background;
        /// <summary>Other rows that can move: their index in the list, original top and height.</summary>
        public required int[] Index, Top, Height;
        public required int From, DragTop, DragHeight;
        public double Scroll;
        /// <summary>Optional edge fades (premultiplied BGRA, <see cref="Width"/> wide), shown when there is more to scroll to.</summary>
        public int[]? HintAbove, HintBelow;
        public int HintAboveHeight, HintBelowHeight;
        public double HintAboveAlpha, HintBelowAlpha;
    }

    const double SlideTau = 0.045; // s; time constant of the slide (about 95% there after ~135 ms)
    const double HintFade = 0.15;  // s; same as the window's own hint animation

    readonly Setup _s;
    readonly int _spanTop, _spanBottom;
    readonly double[] _offset;
    readonly int[] _drawn;
    int _drawnScroll = int.MinValue, _drawnAbove = -1, _drawnBelow = -1, _drawnVersion = -1;
    int[]? _frame;
    double _above, _below;

    public DragListRenderer(Setup s)
    {
        _s = s;
        _offset = new double[s.Index.Length];
        _drawn = new int[s.Index.Length];
        _spanTop = s.DragTop;
        _spanBottom = s.DragTop + s.DragHeight;
        for (var i = 0; i < s.Index.Length; i++)
        {
            _spanTop = Math.Min(_spanTop, s.Top[i]);
            _spanBottom = Math.Max(_spanBottom, s.Top[i] + s.Height[i]);
        }
        Target = s.From;
        Scroll = Math.Clamp(s.Scroll, 0, MaxScroll);
        _above = s.HintAboveAlpha;
        _below = s.HintBelowAlpha;
    }

    /// <summary>The view composed by <see cref="Render()"/>, <see cref="Setup.Width"/> × <see cref="Setup.ViewHeight"/> (tests, diagnostics).</summary>
    public int[] Frame => _frame ??= new int[_s.Width * _s.ViewHeight];
    public int Target { get; private set; }
    public double Scroll { get; private set; }
    public double MaxScroll => Math.Max(0, _s.ContentHeight - _s.ViewHeight);
    public int ScrollPx => (int)Math.Round(Scroll);

    /// <summary>Highest and lowest top the dragged row can have (content px): the first and last task slots, never over "Add a task".</summary>
    public int MinDragTop => _spanTop;
    public int MaxDragTop => _spanBottom - _s.DragHeight;

    /// <summary>Moves the view by <paramref name="delta"/> px (auto-scroll), within the content.</summary>
    public void ScrollBy(double delta) => Scroll = Math.Clamp(Scroll + delta, 0, MaxScroll);

    /// <summary>Drop position for a dragged row whose top is at <paramref name="dragTop"/> (content px): how many other rows' original midpoints lie above its center.</summary>
    public void Aim(double dragTop)
    {
        var center = dragTop + _s.DragHeight / 2.0;
        var target = 0;
        for (var i = 0; i < _s.Index.Length; i++)
            if (_s.Top[i] + _s.Height[i] / 2.0 < center) target++;
        Target = target;
    }

    /// <summary>Where row <paramref name="i"/> is heading: rows between the original and the current drop position move by one dragged-row height.</summary>
    double Shift(int i)
    {
        var index = _s.Index[i];
        return index < _s.From && index >= Target ? _s.DragHeight
             : index > _s.From && index <= Target ? -_s.DragHeight
             : 0;
    }

    /// <summary>Top of the empty slot once the rows have settled (content px).</summary>
    public int SlotTop()
    {
        if (Target == _s.From) return _s.DragTop;
        for (var i = 0; i < _s.Index.Length; i++)
        {
            if (Target < _s.From && _s.Index[i] == Target) return _s.Top[i];
            if (Target > _s.From && _s.Index[i] == Target) return _s.Top[i] + _s.Height[i] - _s.DragHeight;
        }
        return _s.DragTop;
    }

    /// <summary>True when every row has reached its place and the fades are done.</summary>
    public bool Settled
    {
        get
        {
            for (var i = 0; i < _offset.Length; i++) if (_offset[i] != Shift(i)) return false;
            return _above == AboveGoal && _below == BelowGoal;
        }
    }

    double AboveGoal => Scroll > 1 ? 1 : 0;
    double BelowGoal => Scroll < MaxScroll - 1 ? 1 : 0;

    /// <summary>
    /// Moves every row a time-scaled fraction of the way to its target (exponential easing:
    /// retargeting mid-slide never jumps the speed, and a late frame just takes a bigger step).
    /// </summary>
    public void Step(double dt)
    {
        if (dt <= 0) return;
        var k = 1 - Math.Exp(-Math.Min(dt, 0.1) / SlideTau);
        for (var i = 0; i < _offset.Length; i++)
        {
            var target = Shift(i);
            var y = _offset[i] + (target - _offset[i]) * k;
            _offset[i] = Math.Abs(target - y) < 0.25 ? target : y;
        }
        var fade = dt / HintFade;
        _above = Toward(_above, AboveGoal, fade);
        _below = Toward(_below, BelowGoal, fade);
    }

    static double Toward(double v, double goal, double step) =>
        v < goal ? Math.Min(goal, v + step) : Math.Max(goal, v - step);

    /// <summary>Composes the view into <see cref="Frame"/> if anything visible changed; returns whether it did.</summary>
    public bool Render() => Render(Frame, out _, out _);

    /// <summary>
    /// Brings <paramref name="frame"/> (which must hold this renderer's previous output) up to date,
    /// redrawing only the lines that changed: [<paramref name="top"/>, <paramref name="bottom"/>).
    /// Returns false when nothing visible changed.
    /// </summary>
    public bool Render(Span<int> frame, out int top, out int bottom)
    {
        var scroll = ScrollPx;
        int above = (int)Math.Round(_above * 255), below = (int)Math.Round(_below * 255);
        var version = _s.Content.Version;
        var full = scroll != _drawnScroll || above != _drawnAbove || below != _drawnBelow || version != _drawnVersion;
        (_drawnScroll, _drawnAbove, _drawnBelow, _drawnVersion) = (scroll, above, below, version);

        // Otherwise just where rows moved: each moved row's old and new place.
        top = int.MaxValue;
        bottom = int.MinValue;
        for (var i = 0; i < _offset.Length; i++)
        {
            var o = (int)Math.Round(_offset[i]);
            if (o == _drawn[i]) continue;
            if (!full)
            {
                var y = _s.Top[i] - scroll;
                top = Math.Min(top, y + Math.Min(o, _drawn[i]));
                bottom = Math.Max(bottom, y + Math.Max(o, _drawn[i]) + _s.Height[i]);
            }
            _drawn[i] = o;
        }
        if (full) (top, bottom) = (0, _s.ViewHeight);
        top = Math.Max(0, top);
        bottom = Math.Min(_s.ViewHeight, bottom);
        if (bottom <= top) return false;

        RenderLines(frame, top, bottom);
        return true;
    }

    /// <summary>Draws view lines [<paramref name="top"/>, <paramref name="bottom"/>) from scratch for the current state.</summary>
    internal void RenderLines(Span<int> frame, int top, int bottom)
    {
        int w = _s.Width, vh = _s.ViewHeight, scroll = _drawnScroll, bg = _s.Background;
        var content = _s.Content;

        // 1. The list as it was (everything outside the moving rows is static).
        content.CopyLines(scroll + top, bottom - top, frame.Slice(top * w, (bottom - top) * w), bg);

        // 2. The moving rows' band: empty, then each row at its current offset.
        Fill(frame, Math.Max(top, _spanTop - scroll), Math.Min(bottom, _spanBottom - scroll), bg);
        for (var i = 0; i < _offset.Length; i++)
        {
            var dst = _s.Top[i] + _drawn[i] - scroll;
            int from = Math.Max(top, dst), to = Math.Min(bottom, dst + _s.Height[i]);
            if (to > from)
                content.CopyLines(_s.Top[i] + from - dst, to - from, frame.Slice(from * w, (to - from) * w), bg);
        }

        // 3. Edge fades.
        if (_drawnAbove > 0 && _s.HintAbove != null)
            Blend(frame, 0, _s.HintAbove, _s.HintAboveHeight, _drawnAbove, top, bottom);
        if (_drawnBelow > 0 && _s.HintBelow != null)
            Blend(frame, vh - _s.HintBelowHeight, _s.HintBelow, _s.HintBelowHeight, _drawnBelow, top, bottom);
    }

    void Fill(Span<int> frame, int top, int bottom, int color)
    {
        if (bottom > top) frame.Slice(top * _s.Width, (bottom - top) * _s.Width).Fill(color);
    }

    /// <summary>Source-over of a premultiplied image at <paramref name="alpha"/>/255 onto the opaque frame.</summary>
    void Blend(Span<int> frame, int top, int[] image, int height, int alpha, int from, int to)
    {
        var w = _s.Width;
        for (var y = Math.Max(Math.Max(0, -top), from - top); y < height && top + y < to; y++)
        {
            var src = image.AsSpan(y * w, w);
            var dst = frame.Slice((top + y) * w, w);
            for (var x = 0; x < w; x++)
            {
                var s = src[x];
                if (s == 0) continue;
                var d = dst[x];
                var sa = ((s >>> 24) * alpha + 127) / 255;
                var inv = 255 - sa;
                var b = ((s & 0xFF) * alpha + (d & 0xFF) * inv + 127) / 255;
                var g = (((s >> 8) & 0xFF) * alpha + ((d >> 8) & 0xFF) * inv + 127) / 255;
                var r = (((s >> 16) & 0xFF) * alpha + ((d >> 16) & 0xFF) * inv + 127) / 255;
                dst[x] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }
        }
    }
}
