using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrayTodo;

/// <summary>
/// Notification-area icon via Shell_NotifyIcon on a hidden window (no WinForms). The right-click
/// menu is a WPF ContextMenu, so it gets the app's Windows 11 menu style and follows the theme.
/// </summary>
sealed class TrayIcon : IDisposable
{
    const uint IconId = 1;
    const int WM_TRAY = 0x8000 + 1; // WM_APP + 1
    const int WM_CONTEXTMENU = 0x007B;
    const int NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_SHOWTIP = 0x80;
    const uint NOTIFYICON_VERSION_4 = 4;
    const int SM_CXSMICON = 49;

    readonly HwndSource _window;
    readonly uint _taskbarCreated;
    readonly Action _toggle;
    readonly ContextMenu _menu;
    readonly MenuItem _autostart;
    IntPtr _hIcon;
    string _tip = "Tray Todo";
    bool _disposed;

    public TrayIcon(Action open, Action toggle, Action history, Action openFolder, Action exit)
    {
        _toggle = toggle;

        // Hidden top-level window (not message-only: those miss the TaskbarCreated broadcast).
        _window = new HwndSource(new HwndSourceParameters("TrayTodo.Tray")
        {
            Width = 0, Height = 0, WindowStyle = 0, ExtendedWindowStyle = 0x80 /* WS_EX_TOOLWINDOW */,
        });
        _window.AddHook(WndProc);
        _taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");

        _autostart = new MenuItem { Header = "Start with Windows", IsCheckable = true };
        _autostart.Click += (_, _) => Autostart.Set(_autostart.IsChecked);
        _menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        _menu.Items.Add(Item("Open", open, bold: true));
        _menu.Items.Add(Item("History", history));
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("Open data folder", openFolder));
        _menu.Items.Add(_autostart);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("Exit", exit));

        _hIcon = DrawIcon(Theme.IsLight);
        Add();
    }

    static MenuItem Item(string header, Action action, bool bold = false)
    {
        var item = new MenuItem { Header = header };
        if (bold) item.FontWeight = FontWeights.SemiBold;
        item.Click += (_, _) => action();
        return item;
    }

    int _openCount = -1;

    /// <summary>Tooltip text. Each update is a blocking call into Explorer, so only send real changes.</summary>
    public void SetOpenCount(int open)
    {
        if (open == _openCount) return;
        _openCount = open;
        _tip = open switch { 0 => "Tray Todo", 1 => "Tray Todo · 1 to do", _ => $"Tray Todo · {open} to do" };
        Notify(NIM_MODIFY, NIF_TIP | NIF_SHOWTIP);
    }

    /// <summary>Taskbar may be light or dark; pick a glyph colour that shows up on it. Call after <see cref="Theme.Apply"/>.</summary>
    public void RefreshIcon()
    {
        var old = _hIcon;
        _hIcon = DrawIcon(Theme.IsLight);
        Notify(NIM_MODIFY, NIF_ICON);
        if (old != IntPtr.Zero) Native.DestroyIcon(old);
    }

    void Add()
    {
        // May fail early at sign-in before Explorer is up; TaskbarCreated re-adds it then.
        if (!Notify(NIM_ADD, NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP)) return;
        var data = Data(0);
        data.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    bool Notify(uint message, uint flags)
    {
        var data = Data(flags);
        return Shell_NotifyIcon(message, ref data);
    }

    NOTIFYICONDATAW Data(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window.Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = WM_TRAY,
        hIcon = _hIcon,
        szTip = _tip,
    };

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated) // Explorer restarted: the icon is gone, add it back
        {
            Add();
            return IntPtr.Zero;
        }
        if (msg != WM_TRAY) return IntPtr.Zero;

        handled = true;
        switch ((int)(lParam.ToInt64() & 0xFFFF)) // version 4: event in LOWORD(lParam)
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
                _toggle();
                break;
            case WM_CONTEXTMENU:
                ShowMenu();
                break;
        }
        return IntPtr.Zero;
    }

    void ShowMenu()
    {
        _autostart.IsChecked = Autostart.IsEnabled;
        // Standard tray-menu rule: own the foreground first, or the menu won't close on outside clicks.
        Native.SetForegroundWindow(_window.Handle);
        _menu.IsOpen = true;
    }

    /// <summary>Outline checkbox glyph, drawn with WPF at the shell's small-icon size.</summary>
    static IntPtr DrawIcon(bool lightTaskbar)
    {
        var dpi = Native.GetDpiForSystem();
        var size = Native.GetSystemMetricsForDpi(SM_CXSMICON, dpi);
        if (size <= 0) size = 16;
        var s = size / 16.0;

        var pen = new Pen(lightTaskbar ? new SolidColorBrush(Color.FromRgb(28, 28, 28)) : Brushes.White, 1.5 * s)
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
        };
        var check = new StreamGeometry();
        using (var g = check.Open())
        {
            g.BeginFigure(new Point(4.6 * s, 8.2 * s), false, false);
            g.PolyLineTo(new[] { new Point(7 * s, 10.6 * s), new Point(11.4 * s, 5.6 * s) }, true, true);
        }

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRoundedRectangle(null, pen, new Rect(1.5 * s, 1.5 * s, 13 * s, 13 * s), 3.5 * s, 3.5 * s);
            dc.DrawGeometry(null, pen, check);
        }
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);

        var dib = IconPacking.Dib(IconPacking.Pixels(bmp, out _), size);
        return Native.CreateIconFromResourceEx(dib, (uint)dib.Length, true, 0x00030000, size, size, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _menu.IsOpen = false;
        Notify(NIM_DELETE, 0);
        if (_hIcon != IntPtr.Zero) Native.DestroyIcon(_hIcon);
        _hIcon = IntPtr.Zero;
        _window.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion; // union with uTimeout
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATAW data);
}
