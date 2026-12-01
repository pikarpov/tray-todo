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
    readonly object _sync = new();
    volatile bool _stop;
    bool _dropped;
    int _glideTarget = int.MinValue;
    Action? _done;
    readonly double _scale;
    int _scrollQueued; // 1 while a scroll update is queued on the UI thread
    int _postedScroll = int.MinValue;

    /// <param name="x">Screen position of the list viewport's top-left corner (device px).</param>
    /// <param name="scale">Device pixels per DIP.</param>
    /// <param name="onScroll">Called on the UI thread with the overlay's scroll position (px), so the real list keeps up underneath.</param>
    public DragOverlay(DragListRenderer.Setup list, int x, int y, double scale, Ghost ghost, Action<int> onScroll, DragStats? stats)
    {
        _setup = list;
        _list = new DragListRenderer(list);
        (_listX, _listY, _scale, _ghost, _onScroll, _stats) = (x, y, scale, ghost, onScroll, stats);
        _ui = Dispatcher.CurrentDispatcher;
        _thread = new Thread(Run) { IsBackground = true, Name = "TrayTodo.DragOverlay", Priority = ThreadPriority.AboveNormal };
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

    public void Dispose() => _stop = true;

    void Run()
    {
        IntPtr listWnd = IntPtr.Zero, ghostWnd = IntPtr.Zero;
        Surface? listSurface = null, ghostSurface = null;
        try
        {
            int w = _setup.Width, vh = _setup.ViewHeight;
            listWnd = Create(_listX, _listY, w, vh);
            ghostWnd = Create(_ghost.X, _ghost.Y, _ghost.Width, _ghost.Height);
            if (listWnd == IntPtr.Zero || ghostWnd == IntPtr.Zero) return;
            listSurface = new Surface(w, vh);
            ghostSurface = new Surface(_ghost.Width, _ghost.Height);

            lock (_sync) _list.Render();
            listSurface.Present(listWnd, _list.Frame, _listX, _listY);
            ghostSurface.Present(ghostWnd, _ghost.Pixels, _ghost.X, _ghost.Y);
            ShowWindow(listWnd, SW_SHOWNOACTIVATE);
            ShowWindow(ghostWnd, SW_SHOWNOACTIVATE); // shown last: on top of the list

            var ghostY = _ghost.Y;
            var minY = _listY - _ghost.Pad;
            var maxY = Math.Max(minY, _listY + vh - _setup.DragHeight - _ghost.Pad);
            var clock = Stopwatch.StartNew();
            var last = 0.0;
            Stopwatch? glide = null;
            var glideFrom = 0;
            var edge = 24 * _scale;   // auto-scroll zone near the top/bottom edge
            var speed = 600 * _scale; // auto-scroll speed per second, steady at any frame rate

            while (!_stop)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                var now = clock.Elapsed.TotalSeconds;
                var dt = now - last;
                last = now;
                Native.GetCursorPos(out var cursor);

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
                    redraw = _list.Render();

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
                        // Keep the real list scrolled along underneath (one queued update at a time).
                        if (_list.ScrollPx != _postedScroll && Interlocked.Exchange(ref _scrollQueued, 1) == 0)
                        {
                            _postedScroll = _list.ScrollPx;
                            _ui.BeginInvoke(() =>
                            {
                                Volatile.Write(ref _scrollQueued, 0);
                                if (!_stop) _onScroll(Volatile.Read(ref _postedScroll));
                            });
                        }
                    }
                }

                if (redraw) listSurface.Present(listWnd, _list.Frame, _listX, _listY);

                if (nextGhost != ghostY)
                {
                    ghostY = nextGhost;
                    Native.SetWindowPos(ghostWnd, IntPtr.Zero, _ghost.X, ghostY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                DwmFlush(); // wait for the next composition pass (display refresh)
            }
        }
        finally
        {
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

    /// <summary>A 32-bit DIB section that a layered window's content is uploaded from.</summary>
    sealed class Surface : IDisposable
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

        public void Present(IntPtr hwnd, int[] pixels, int x, int y)
        {
            Marshal.Copy(pixels, 0, _bits, _w * _h);
            var pos = new POINT { X = x, Y = y };
            var size = new SIZE { cx = _w, cy = _h };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, _screenDc, ref pos, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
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
    const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    const uint ULW_ALPHA = 2, PM_REMOVE = 1;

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
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref POINT pos, ref SIZE size,
        IntPtr src, ref POINT srcPos, uint key, ref BLENDFUNCTION blend, uint flags);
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
}
