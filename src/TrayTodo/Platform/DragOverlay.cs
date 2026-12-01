using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Everything that moves during a drag, drawn outside WPF so it keeps pace with the display.
/// Two click-through layered windows on one dedicated thread, updated once per display refresh
/// (DwmFlush), the technique Explorer uses for drag images:
/// <list type="bullet">
/// <item>the list: an opaque window over the list's viewport that shows the rows sliding apart
/// (composed by <see cref="DragListRenderer"/> from a snapshot), and scrolls near the edges;</item>
/// <item>the ghost: the lifted row with its shadow, following the live cursor.</item>
/// </list>
/// WPF only learns the outcome on drop; until then it just sits underneath.
/// </summary>
sealed class DragOverlay : IDisposable
{
    public sealed class Ghost
    {
        /// <summary>Premultiplied BGRA, <see cref="Width"/> × <see cref="Height"/> device pixels, shadow included.</summary>
        public required int[] Pixels;
        public required int Width, Height;
        /// <summary>Screen position of the image's top-left corner at the start.</summary>
        public required int X, Y;
        /// <summary>Margin around the row inside the image (room for the shadow).</summary>
        public required int Pad;
        /// <summary>Cursor y minus the row's top at the moment of grabbing.</summary>
        public required int Grab;
    }

    readonly Thread _thread;
    readonly DragListRenderer _list;
    readonly DragListRenderer.Setup _setup;
    readonly Ghost _ghost;
    readonly int _listX, _listY;
    readonly Dispatcher _ui;
    readonly Action<int> _onScroll;
    readonly DragStats? _stats;
    readonly Func<int>? _cursorY;
    readonly object _sync = new();
    volatile bool _stop;
    volatile bool _dropped;
    int _glideTarget = int.MinValue;
    Action? _done;
    readonly double _scale;
    int _scrollQueued; // 1 while a scroll update is queued on the UI thread
    int _postedScroll = int.MinValue;
    readonly Action _postScroll;
    const double ScrollSyncInterval = 1 / 15.0; // s; the hidden list only needs to keep roughly up

    /// <param name="x">Screen position of the list viewport's top-left corner (device px).</param>
    /// <param name="scale">Device pixels per DIP.</param>
    /// <param name="onScroll">Called on the UI thread with the overlay's scroll position (px), so the real list keeps up underneath.</param>
    /// <param name="cursorY">Where the pointer is (screen y, device px), asked once per frame on the overlay thread; the real cursor by default (the bench scripts it).</param>
    public DragOverlay(DragListRenderer.Setup list, int x, int y, double scale, Ghost ghost, Action<int> onScroll, DragStats? stats,
        Func<int>? cursorY = null)
    {
        _cursorY = cursorY;
        _setup = list;
        _list = new DragListRenderer(list);
        (_listX, _listY, _scale, _ghost, _onScroll, _stats) = (x, y, scale, ghost, onScroll, stats);
        _ui = Dispatcher.CurrentDispatcher;
        _postScroll = () =>
        {
            Volatile.Write(ref _scrollQueued, 0);
            if (!_stop && !_dropped) _onScroll(Volatile.Read(ref _postedScroll)); // after a drop, the drop's own scroll stands
        };
        _thread = new Thread(Run, 256 * 1024) { IsBackground = true, Name = "TrayTodo.DragOverlay", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>
    /// Ends the drag: freezes the drop position and scroll and returns them. With <paramref name="done"/>,
    /// the ghost then glides into the slot and <paramref name="done"/> runs on the UI thread once
    /// everything has settled (the caller disposes the overlay there).
    /// </summary>
    public (int Target, int ScrollPx) Drop(Action? done)
    {
        lock (_sync)
        {
            _dropped = true;
            if (done != null)
            {
                _done = done;
                _glideTarget = _listY + _list.SlotTop() - _list.ScrollPx - _ghost.Pad;
            }
            return (_list.Target, _list.ScrollPx);
        }
    }

    /// <summary>Scrolls the list by <paramref name="px"/> (mouse wheel during a drag).</summary>
    public void ScrollBy(double px)
    {
        lock (_sync)
            if (!_dropped) _list.ScrollBy(px);
    }

    public void Dispose() => _stop = true;

    /// <summary>Set once both windows show their first frame (diagnostics: time to first frame).</summary>
    public readonly ManualResetEventSlim Shown = new();

    /// <summary>Diagnostics: ms from construction to each start-up step on the overlay thread (thread running, list window, ghost window, surfaces, list rendered, list presented, ghost presented, shown).</summary>
    public readonly double[] StartupMs = new double[8];
    /// <summary>Diagnostics: CPU cycles the overlay thread used from its start until shown.</summary>
    public ulong StartupCycles;
    /// <summary>Diagnostics: CPU cycles the overlay thread used in all, once it has ended.</summary>
    public ulong RunCycles;
    ulong _startCycles;
    readonly long _created = Stopwatch.GetTimestamp();
    /// <summary>Diagnostics: CPU cycles each start-up step took (as in <see cref="StartupMs"/>).</summary>
    public readonly ulong[] StartupStepCycles = new ulong[8];
    ulong _lastCycles;
    void Mark(int step)
    {
        StartupMs[step] = Stopwatch.GetElapsedTime(_created).TotalMilliseconds;
        var c = ThreadCycles();
        StartupStepCycles[step] = step == 0 ? 0 : c - _lastCycles;
        _lastCycles = c;
    }

    void Run()
    {
        IntPtr listWnd = IntPtr.Zero, ghostWnd = IntPtr.Zero;
        Surface? listSurface = null, ghostSurface = null;
        try
        {
            var cycles0 = _startCycles = ThreadCycles();
            Mark(0);
            int w = _setup.Width, vh = _setup.ViewHeight;
            listWnd = Create(_listX, _listY, w, vh);
            Mark(1);
            ghostWnd = Create(_ghost.X, _ghost.Y, _ghost.Width, _ghost.Height);
            if (listWnd == IntPtr.Zero || ghostWnd == IntPtr.Zero) return;
            Mark(2);
            listSurface = new Surface(w, vh);
            ghostSurface = new Surface(_ghost.Width, _ghost.Height);
            Mark(3);

            int dirtyTop, dirtyBottom;
            lock (_sync) _list.Render(listSurface.Pixels, out dirtyTop, out dirtyBottom);
            Mark(4);
            listSurface.Present(listWnd, _listX, _listY, 0, vh, opaque: true);
            Mark(5);
            _ghost.Pixels.CopyTo(ghostSurface.Pixels);
            ghostSurface.Present(ghostWnd, _ghost.X, _ghost.Y, 0, _ghost.Height, opaque: false);
            Mark(6);
            ShowWindow(listWnd, SW_SHOWNOACTIVATE);
            ShowWindow(ghostWnd, SW_SHOWNOACTIVATE); // shown last: on top of the list
            Mark(7);
            StartupCycles = ThreadCycles() - cycles0;
            Shown.Set();

            var ghostY = _ghost.Y;
            var minY = _listY - _ghost.Pad;
            var maxY = Math.Max(minY, _listY + vh - _setup.DragHeight - _ghost.Pad);
            var clock = Stopwatch.StartNew();
            var last = 0.0;
            Stopwatch? glide = null;
            var glideFrom = 0;
            var edge = 24 * _scale;   // auto-scroll zone near the top/bottom edge
            var speed = 600 * _scale; // auto-scroll speed per second, steady at any frame rate
            var lastScrollPost = 0.0;
            var measure = _stats is { Enabled: true };
            if (measure) Volatile.Write(ref _stats!.OverlayThread, DragStats.GetCurrentThreadId());
            var drawnScroll = int.MinValue;

            while (!_stop)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                var frameStart = measure ? Stopwatch.GetTimestamp() : 0;
                var now = clock.Elapsed.TotalSeconds;
                var dt = now - last;
                last = now;
                Native.POINT cursor;
                if (_cursorY != null) cursor = new Native.POINT { Y = _cursorY() };
                else Native.GetCursorPos(out cursor);

                int nextGhost;
                bool redraw;
                lock (_sync)
                {
                    if (!_dropped)
                    {
                        _stats?.Frame(dt);
                        var inView = cursor.Y - _listY;
                        var step = speed * Math.Min(dt, 0.05);
                        if (inView < edge) _list.ScrollBy(-step);
                        else if (inView > vh - edge) _list.ScrollBy(step);
                        _list.Aim(cursor.Y - _ghost.Grab - _listY + _list.Scroll);
                    }
                    _list.Step(dt);
                    var composeStart = measure ? Stopwatch.GetTimestamp() : 0;
                    redraw = _list.Render(listSurface.Pixels, out dirtyTop, out dirtyBottom);
                    if (measure && !_dropped)
                    {
                        _stats!.ComposeTicks += Stopwatch.GetTimestamp() - composeStart;
                        if (redraw) { _stats.Redraws++; _stats.UploadLines += dirtyBottom - dirtyTop; }
                        if (_list.ScrollPx != drawnScroll && drawnScroll != int.MinValue) _stats.ScrolledFrames++;
                    }
                    drawnScroll = _list.ScrollPx;

                    if (_glideTarget != int.MinValue)
                    {
                        if (glide == null) { glide = Stopwatch.StartNew(); glideFrom = ghostY; }
                        var t = Math.Min(1, glide.Elapsed.TotalMilliseconds / 120);
                        nextGhost = (int)Math.Round(glideFrom + (_glideTarget - glideFrom) * (1 - (1 - t) * (1 - t)));
                        if (t >= 1 && _list.Settled && _done is { } done)
                        {
                            _done = null;
                            _ui.BeginInvoke(done); // UI disposes us; WPF underneath already shows the result
                        }
                    }
                    else
                    {
                        // Within the tasks (not past the first or last one) and within the visible list.
                        var lo = Math.Max(minY, _listY + _list.MinDragTop - _list.ScrollPx - _ghost.Pad);
                        var hi = Math.Max(lo, Math.Min(maxY, _listY + _list.MaxDragTop - _list.ScrollPx - _ghost.Pad));
                        nextGhost = Math.Clamp(cursor.Y - _ghost.Grab - _ghost.Pad, lo, hi);
                        // Keep the real list (its scrollbar, and the strips being rendered) roughly in
                        // step underneath: a few times a second, one queued update at a time.
                        if (_list.ScrollPx != _postedScroll && now - lastScrollPost >= ScrollSyncInterval &&
                            Interlocked.Exchange(ref _scrollQueued, 1) == 0)
                        {
                            lastScrollPost = now;
                            Volatile.Write(ref _postedScroll, _list.ScrollPx);
                            _ui.BeginInvoke(_postScroll);
                            if (measure) _stats!.ScrollPosts++;
                        }
                    }
                }

                var uploadStart = measure ? Stopwatch.GetTimestamp() : 0;
                if (redraw) listSurface.Present(listWnd, _listX, _listY, dirtyTop, dirtyBottom, opaque: true);
                if (measure && !_dropped) _stats!.UploadTicks += Stopwatch.GetTimestamp() - uploadStart;

                if (nextGhost != ghostY)
                {
                    var moveStart = measure ? Stopwatch.GetTimestamp() : 0;
                    ghostY = nextGhost;
                    // Through UpdateLayeredWindow rather than SetWindowPos: same result, well under
                    // half the cost (measured with --bench: ~0.5 ms vs ~1.35 ms per move).
                    ghostSurface.Move(ghostWnd, _ghost.X, ghostY);
                    if (measure && !_dropped) { _stats!.GhostTicks += Stopwatch.GetTimestamp() - moveStart; _stats.GhostMoves++; }
                }
                if (measure && !_dropped) _stats!.BusyTicks += Stopwatch.GetTimestamp() - frameStart;
                if (measure && !_dropped && _stats!.GhostChecked < 50 && GetWindowRect(ghostWnd, out var at))
                {
                    _stats.GhostChecked++; // the window really is where it was moved to
                    if (at.Top != ghostY || at.Left != _ghost.X) _stats.GhostMisplaced++;
                }
                // Wait for the next composition pass (display refresh). If there is none to wait for
                // (display off, session disconnected), don't spin.
                if (DwmFlush() < 0) Thread.Sleep(8);
            }
        }
        finally
        {
            RunCycles = ThreadCycles() - _startCycles;
            // Both go in the same frame, revealing WPF underneath.
            if (ghostWnd != IntPtr.Zero) DestroyWindow(ghostWnd);
            if (listWnd != IntPtr.Zero) DestroyWindow(listWnd);
            ghostSurface?.Dispose();
            listSurface?.Dispose();
        }
    }

    static IntPtr Create(int x, int y, int w, int h) =>
        CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
            ClassName(), "", WS_POPUP, x, y, w, h, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

    /// <summary>A 32-bit DIB section that a layered window's content is drawn into and uploaded from.</summary>
    sealed unsafe class Surface : IDisposable
    {
        readonly IntPtr _screenDc, _memDc, _dib, _oldBmp, _bits;
        readonly int _w, _h;

        public Surface(int w, int h)
        {
            (_w, _h) = (w, h);
            _screenDc = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(_screenDc);
            var info = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            _dib = CreateDIBSection(_screenDc, ref info, 0, out _bits, IntPtr.Zero, 0);
            _oldBmp = SelectObject(_memDc, _dib);
        }

        public Span<int> Pixels => new((void*)_bits, _w * _h);

        /// <summary>Uploads lines [<paramref name="top"/>, <paramref name="bottom"/>) (the rest is unchanged). Opaque content skips per-pixel blending.</summary>
        public void Present(IntPtr hwnd, int x, int y, int top, int bottom, bool opaque)
        {
            var pos = new POINT { X = x, Y = y };
            var size = new SIZE { cx = _w, cy = _h };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            var dirty = new RECT { Left = 0, Top = top, Right = _w, Bottom = bottom };
            var info = new UPDATELAYEREDWINDOWINFO
            {
                cbSize = (uint)sizeof(UPDATELAYEREDWINDOWINFO),
                hdcDst = _screenDc, pptDst = &pos, psize = &size, hdcSrc = _memDc, pptSrc = &src,
                pblend = &blend, dwFlags = opaque ? ULW_OPAQUE : ULW_ALPHA, prcDirty = &dirty,
            };
            UpdateLayeredWindowIndirect(hwnd, &info);
        }

        /// <summary>Moves the window without touching its content (cheaper than SetWindowPos for a layered window).</summary>
        public void Move(IntPtr hwnd, int x, int y)
        {
            var pos = new POINT { X = x, Y = y };
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            var info = new UPDATELAYEREDWINDOWINFO
            {
                cbSize = (uint)sizeof(UPDATELAYEREDWINDOWINFO),
                pptDst = &pos, pblend = &blend, dwFlags = ULW_ALPHA,
            };
            UpdateLayeredWindowIndirect(hwnd, &info);
        }

        public void Dispose()
        {
            if (_oldBmp != IntPtr.Zero) SelectObject(_memDc, _oldBmp);
            if (_dib != IntPtr.Zero) DeleteObject(_dib);
            if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
            if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
        }
    }

    // ---- window class (registered once per process) ----

    static readonly WndProc DefProc = DefWindowProc; // kept alive for the class's lifetime
    static string? _className;
    static readonly object ClassLock = new();

    static string ClassName()
    {
        lock (ClassLock)
        {
            if (_className != null) return _className;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(DefProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "TrayTodo.DragOverlay",
            };
            RegisterClassEx(ref wc);
            return _className = wc.lpszClassName;
        }
    }

    // ---- interop ----

    const uint WS_POPUP = 0x80000000;
    const uint WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
        WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8;
    const int SW_SHOWNOACTIVATE = 4;
    const uint ULW_ALPHA = 2, ULW_OPAQUE = 4, PM_REMOVE = 1;

    delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct UPDATELAYEREDWINDOWINFO
    {
        public uint cbSize;
        public IntPtr hdcDst;
        public POINT* pptDst;
        public SIZE* psize;
        public IntPtr hdcSrc;
        public POINT* pptSrc;
        public uint crKey;
        public BLENDFUNCTION* pblend;
        public uint dwFlags;
        public RECT* prcDirty;
    }

    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW")] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern unsafe bool UpdateLayeredWindowIndirect(IntPtr hwnd, UPDATELAYEREDWINDOWINFO* info);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("kernel32.dll")] static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();

    /// <summary>CPU cycles the calling thread has used so far (diagnostics: precise, unlike thread times).</summary>
    public static ulong ThreadCycles() => QueryThreadCycleTime(GetCurrentThread(), out var c) ? c : 0;
}
