using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TrayTodo;

/// <summary>Notification-area icon with a dark right-click menu.</summary>
sealed class TrayIcon : IDisposable
{
    readonly NotifyIcon _icon;
    readonly ToolStripMenuItem _autostart;
    IntPtr _hIcon;

    public TrayIcon(Action open, Action toggle, Action history, Action openFolder, Action exit)
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new DarkRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Segoe UI", 9.5f),
        };

        var openItem = new ToolStripMenuItem("Open", null, (_, _) => open()) { Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        _autostart = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true };
        _autostart.Click += (_, _) => Autostart.Set(_autostart.Checked);

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripMenuItem("History", null, (_, _) => history()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Open data folder", null, (_, _) => openFolder()));
        menu.Items.Add(_autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => exit()));
        menu.Opening += (_, _) => _autostart.Checked = Autostart.IsEnabled;

        _icon = new NotifyIcon { Text = "Tray Todo", ContextMenuStrip = menu };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) toggle(); };
        RefreshIcon();
        _icon.Visible = true;

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void SetOpenCount(int open) =>
        _icon.Text = open switch { 0 => "Tray Todo", 1 => "Tray Todo · 1 to do", _ => $"Tray Todo · {open} to do" };

    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => RefreshIcon();

    /// <summary>Taskbar may be light or dark; pick a glyph colour that shows up on it.</summary>
    void RefreshIcon()
    {
        var old = _hIcon;
        _icon.Icon = DrawIcon(LightTaskbar(), out _hIcon);
        if (old != IntPtr.Zero) Native.DestroyIcon(old);
    }

    static bool LightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    static Icon DrawIcon(bool light, out IntPtr hIcon)
    {
        var size = SystemInformation.SmallIconSize.Width;
        var s = size / 16f;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var color = light ? Color.FromArgb(28, 28, 28) : Color.White;
            using var pen = new Pen(color, 1.5f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var box = RoundedRect(new RectangleF(1.5f * s, 1.5f * s, 13f * s, 13f * s), 3.5f * s);
            g.DrawPath(pen, box);
            g.DrawLines(pen, new[] { new PointF(4.6f * s, 8.2f * s), new PointF(7f * s, 10.6f * s), new PointF(11.4f * s, 5.6f * s) });
        }
        hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _icon.Visible = false;
        _icon.Dispose();
        if (_hIcon != IntPtr.Zero) Native.DestroyIcon(_hIcon);
        _hIcon = IntPtr.Zero;
    }

    sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color.FromArgb(240, 240, 240);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            using var pen = new Pen(Color.FromArgb(96, 205, 255), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new[] { new PointF(cx - 4, cy), new PointF(cx - 1, cy + 3), new PointF(cx + 4, cy - 3) });
        }
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        static readonly Color Bg = Color.FromArgb(43, 43, 43);
        static readonly Color Hi = Color.FromArgb(61, 61, 61);
        static readonly Color Line = Color.FromArgb(70, 70, 70);

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hi;
        public override Color MenuItemSelected => Hi;
        public override Color MenuItemSelectedGradientBegin => Hi;
        public override Color MenuItemSelectedGradientEnd => Hi;
        public override Color MenuItemPressedGradientBegin => Hi;
        public override Color MenuItemPressedGradientEnd => Hi;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Bg;
        public override Color CheckBackground => Bg;
        public override Color CheckSelectedBackground => Hi;
        public override Color CheckPressedBackground => Hi;
    }
}
