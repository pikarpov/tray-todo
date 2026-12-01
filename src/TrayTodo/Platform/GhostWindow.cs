using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// The row being dragged, as a tiny click-through layered window, the same technique Explorer uses
/// for drag images. A dedicated thread owns it and, once per display refresh (DwmFlush), moves it to
/// the live cursor. Position updates are composed by DWM like the mouse cursor, independent of
/// WPF's frame loop and of how mouse messages are paced.
/// </summary>
sealed class GhostWindow : IDisposable
{
    readonly Thread _thread;
    readonly int _x, _grabOffset, _minY, _maxY;
    readonly byte[] _pixels;
    readonly int _width, _height;
    readonly Dispatcher _ui;
    int _startY;
    volatile bool _stop;
    int _glideTarget = int.MinValue; // set once, from the UI thread
    Action? _glideDone;

    /// <param name="bitmap">Premultiplied BGRA (Pbgra32) image, in device pixels.</param>
    /// <param name="x">Fixed screen x of the window (device pixels).</param>
    /// <param name="y">Initial screen y of the window.</param>
    /// <param name="grabOffset">Cursor y minus window top at the moment of grabbing.</param>
    /// <param name="minY">Lowest allowed window top (keeps the row inside the list).</param>
    /// <param name="maxY">Highest allowed window top.</param>
    public GhostWindow(BitmapSource bitmap, int x, int y, int grabOffset, int minY, int maxY)
    {
        _width = bitmap.PixelWidth;
        _height = bitmap.PixelHeight;
        _pixels = new byte[_width * 4 * _height];
        bitmap.CopyPixels(_pixels, _width * 4, 0);
        (_x, _startY, _grabOffset, _minY, _maxY) = (x, y, grabOffset, minY, Math.Max(minY, maxY));
        _ui = Dispatcher.CurrentDispatcher;
        _thread = new Thread(Run) { IsBackground = true, Name = "TrayTodo.DragGhost" };
        _thread.Start();
    }

    /// <summary>Glides the ghost to <paramref name="y"/> (screen px) over ~120 ms, then calls <paramref name="done"/> on the UI thread.</summary>
    public void GlideTo(int y, Action done)
    {
        _glideDone = done;
        Volatile.Write(ref _glideTarget, y);
    }

    public void Dispose() => _stop = true;

    void Run()
    {
        var hwnd = IntPtr.Zero;
        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, dib = IntPtr.Zero, oldBmp = IntPtr.Zero;
        try
        {
            hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                ClassName(), "", WS_POPUP, _x, _startY, _width, _height, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;

            // Upload the image once; afterwards only the window position changes.
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            var info = new BITMAPINFOHEADER { biSize = 40, biWidth = _width, biHeight = -_height, biPlanes = 1, biBitCount = 32 };
            dib = CreateDIBSection(screenDc, ref info, 0, out var bits, IntPtr.Zero, 0);
            Marshal.Copy(_pixels, 0, bits, _pixels.Length);
            oldBmp = SelectObject(memDc, dib);
            var pos = new POINT { X = _x, Y = _startY };
            var size = new SIZE { cx = _width, cy = _height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, screenDc, ref pos, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);

            var y = _startY;
            Stopwatch? glide = null;
            int glideFrom = 0;
            while (!_stop)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }

                int next;
                var target = Volatile.Read(ref _glideTarget);
                if (target != int.MinValue)
                {
                    if (glide == null) { glide = Stopwatch.StartNew(); glideFrom = y; }
                    var t = Math.Min(1, glide.Elapsed.TotalMilliseconds / 120);
                    next = (int)Math.Round(glideFrom + (target - glideFrom) * (1 - (1 - t) * (1 - t)));
                    if (t >= 1 && _glideDone is { } done)
                    {
                        _glideDone = null;
                        _ui.BeginInvoke(done); // UI reveals the row, then disposes us
                    }
                }
                else
                {
                    Native.GetCursorPos(out var cursor);
                    next = Math.Clamp(cursor.Y - _grabOffset, _minY, _maxY);
                }

                if (next != y)
                {
                    y = next;
                    Native.SetWindowPos(hwnd, IntPtr.Zero, _x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                DwmFlush(); // wait for the next composition pass (display refresh)
            }
        }
        finally
        {
            if (oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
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
                lpszClassName = "TrayTodo.DragGhost",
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
