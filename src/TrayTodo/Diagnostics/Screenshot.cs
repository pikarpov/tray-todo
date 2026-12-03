using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace TrayTodo;

/// <summary>
/// `TrayTodo.exe --render-screenshot &lt;dir&gt;` renders the popup offscreen with sample tasks to
/// popup-dark.png and popup-light.png (for the README). Never touches the real tasks file.
/// </summary>
static class Screenshot
{
    const double Scale = 2; // render at 2x for crisp images

    public static void Render(string dir)
    {
        Directory.CreateDirectory(dir);
        RenderOne(Path.Combine(dir, "popup-dark.png"), light: false, accent: 0x60CDFF);
        RenderOne(Path.Combine(dir, "popup-light.png"), light: true, accent: 0x005FB8);
        RenderOne(Path.Combine(dir, "popup-pinned-dark.png"), light: false, accent: 0x60CDFF, pinned: true);
        RenderOne(Path.Combine(dir, "popup-pinned-light.png"), light: true, accent: 0x005FB8, pinned: true);
        RenderOne(Path.Combine(dir, "history-dark.png"), light: false, accent: 0x60CDFF, history: true);
        RenderOne(Path.Combine(dir, "history-open-dark.png"), light: false, accent: 0x60CDFF, history: true,
            setup: w => w.ToggleDay(DateOnly.FromDateTime(DateTime.Now).AddDays(-1)));
        RenderOne(Path.Combine(dir, "history-open-light.png"), light: true, accent: 0x005FB8, history: true,
            setup: w => w.ToggleDay(DateOnly.FromDateTime(DateTime.Now).AddDays(-1)));
        RenderOne(Path.Combine(dir, "many-dark.png"), light: false, accent: 0x60CDFF, many: true);
        RenderOne(Path.Combine(dir, "many-light.png"), light: true, accent: 0x005FB8, many: true);
        RenderOne(Path.Combine(dir, "many-middle.png"), light: false, accent: 0x60CDFF, many: true, scrollTo: 90);
        // 1280x720 at 150%: 448 DIPs above a 48 px taskbar, so the popup shrinks to fit.
        RenderOne(Path.Combine(dir, "short-dark.png"), light: false, accent: 0x60CDFF, many: true,
            height: MainWindow.FitHeight(720 - 72 - 2 * 18, 1.5));
        RenderOne(Path.Combine(dir, "carried-dark.png"), light: false, accent: 0x60CDFF, carried: true);
        RenderOne(Path.Combine(dir, "carried-light.png"), light: true, accent: 0x005FB8, carried: true);
        RenderOne(Path.Combine(dir, "undo-dark.png"), light: false, accent: 0x60CDFF,
            setup: w => w.RemoveTask(w.TodayTasks[2]));
        foreach (var (light, accent, name) in new[] { (false, 0x60CDFFu, "dark"), (true, 0x005FB8u, "light") })
            RenderOne(Path.Combine(dir, $"links-{name}.png"), light, accent, setup: w =>
            {
                w.TodayTasks[1].Text = "Read https://example.com/post later";
                w.TodayTasks[3].Text = "Notes at www.example.org/meeting-notes/2026/december-planning-session";
            });
        RenderOne(Path.Combine(dir, "text150-dark.png"), light: false, accent: 0x60CDFF, carried: true, textScale: 1.5);
        // Windows 11's "Night sky" and "Desert" contrast themes.
        RenderOne(Path.Combine(dir, "contrast-nightsky.png"), light: false, accent: 0, carried: true,
            contrast: new Theme.Contrast(0x000000, 0xFFFFFF, 0x8EE3F0, 0x263B50, 0xA6A6A6), setup: w => w.SetPinned(true));
        RenderOne(Path.Combine(dir, "contrast-desert.png"), light: true, accent: 0, carried: true,
            contrast: new Theme.Contrast(0xFFFAEF, 0x3D3D3D, 0x903909, 0xFFF5E3, 0x6D6D6D), setup: w => w.SetPinned(true));
        foreach (var (light, accent, name) in new[] { (false, 0x60CDFFu, "dark"), (true, 0x005FB8u, "light") })
        {
            RenderOne(Path.Combine(dir, $"repeat-{name}.png"), light, accent, data: SampleRepeats, setup: w => w.SetWaitingOpen(true));
            RenderOne(Path.Combine(dir, $"repeat-editor-{name}.png"), light, accent, data: SampleRepeats,
                setup: w => w.OpenRepeat(w.TodayTasks[1]));
        }
        // The tallest editor: a month that spans six weeks.
        RenderOne(Path.Combine(dir, "repeat-editor-6weeks-dark.png"), false, 0x60CDFF, setup: w =>
        {
            var first = (int)System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
            var m = DateOnly.FromDateTime(DateTime.Now).AddMonths(1);
            m = new DateOnly(m.Year, m.Month, 1);
            while (((int)m.DayOfWeek - first + 7) % 7 + DateTime.DaysInMonth(m.Year, m.Month) <= 35) m = m.AddMonths(1);
            w.TodayTasks[3].Repeat = new Repeat(Repeat.Weekdays, m.AddDays(27));
            w.OpenRepeat(w.TodayTasks[3]);
        });
        RenderOne(Path.Combine(dir, "repeat-editor-new-dark.png"), false, 0x60CDFF, setup: w => w.OpenRepeat(w.TodayTasks[3]));
        RenderOne(Path.Combine(dir, "repeat-editor-text150-dark.png"), false, 0x60CDFF, data: SampleRepeats, textScale: 1.5,
            setup: w => w.OpenRepeat(w.TodayTasks[1]));
        RenderOne(Path.Combine(dir, "repeat-contrast-nightsky.png"), light: false, accent: 0, data: SampleRepeats,
            contrast: new Theme.Contrast(0x000000, 0xFFFFFF, 0x8EE3F0, 0x263B50, 0xA6A6A6), setup: w => w.SetWaitingOpen(true));
        RenderOne(Path.Combine(dir, "repeat-editor-contrast-nightsky.png"), light: false, accent: 0, data: SampleRepeats,
            contrast: new Theme.Contrast(0x000000, 0xFFFFFF, 0x8EE3F0, 0x263B50, 0xA6A6A6), setup: w => w.OpenRepeat(w.TodayTasks[1]));
        foreach (var closed in new[] { false, true })
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(HandCursors.Render(4, closed)));
            using var fs = File.Create(Path.Combine(dir, closed ? "cursor-closed.png" : "cursor-open.png"));
            png.Save(fs);
        }
    }

    /// <summary>A task repeating on three days until a date, and two waiting for their day.</summary>
    static void SampleRepeats(TaskStore store)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        int Bit(DateOnly d) => Repeat.Bit(d.DayOfWeek);
        store.TodayItems[1].Text = "Study for the exam: chapter review";
        store.TodayItems[1].Repeat = new Repeat(Bit(today) | Bit(today.AddDays(2)) | Bit(today.AddDays(4)), today.AddDays(18));
        store.WaitingItems.Add(new TaskItem { Text = "Practice test", Repeat = new Repeat(Bit(today.AddDays(1)) | Bit(today.AddDays(5))) });
        store.WaitingItems.Add(new TaskItem { Text = "Water the plants", Repeat = new Repeat(Bit(today.AddDays(3))) });
    }

    static void RenderOne(string path, bool light, uint accent, bool history = false, bool many = false, double scrollTo = 0,
        bool pinned = false, double? height = null, bool carried = false, double textScale = 1, Theme.Contrast? contrast = null,
        Action<MainWindow>? setup = null, Action<TaskStore>? data = null)
    {
        Theme.Apply(light, accent, contrast);
        TextSize.Apply(textScale);

        TaskStore store;
        string? tmp = null;
        if (history)
        {
            // History needs past days, which only come from a file: use a throwaway one.
            var today = DateOnly.FromDateTime(DateTime.Now);
            tmp = Path.Combine(Path.GetTempPath(), $"traytodo-shot-{Environment.ProcessId}.md");
            var md = new StringBuilder();
            for (var d = 1; d <= 3; d++)
            {
                md.Append($"# {today.AddDays(-d):yyyy-MM-dd}\n");
                for (var i = 1; i <= 3; i++) md.Append($"- [x] Item {d * 10 + i}\n");
                md.Append('\n');
            }
            File.WriteAllText(tmp, md.ToString());
            store = new TaskStore(tmp) { ReadOnly = true };
            store.Load();
        }
        else
        {
            store = new TaskStore { ReadOnly = true };
            store.TodayItems.Add(new TaskItem { Text = "Item 1", Done = true });
            store.TodayItems.Add(new TaskItem { Text = "Item 2" });
            store.TodayItems.Add(new TaskItem { Text = "Item 3", Done = true });
            store.TodayItems.Add(new TaskItem { Text = "Item 4" });
            store.TodayItems.Add(new TaskItem { Text = "Item 5" });
            if (many)
                for (var i = 6; i <= 14; i++) store.TodayItems.Add(new TaskItem { Text = $"Item {i}" });
            if (carried)
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                store.TodayItems[1].Since = today.AddDays(-1);
                store.TodayItems[3].Since = today.AddDays(-3);
                store.TodayItems[4].Text = "A longer task that wraps onto a second line, carried over";
                store.TodayItems[4].Since = today.AddDays(-12);
            }
        }

        data?.Invoke(store);
        var win = new MainWindow(store);
        if (pinned) win.SetPinned(true);
        win.FitToTextSize();
        win.Height = height ?? Math.Round(MainWindow.PopupHeight * TextSize.PopupScale);
        if (tmp != null) File.Delete(tmp);
        if (history) win.ShowHistory(); else win.ShowToday();
        setup?.Invoke(win);
        var content = (UIElement)win.Content;
        win.Content = null;

        var res = Application.Current.Resources;
        var panel = new Border
        {
            Width = win.Width,
            Height = win.Height,
            CornerRadius = new CornerRadius(8),
            Background = (Brush)res["Bg"],
            BorderBrush = (Brush)res["TipBorder"],
            BorderThickness = new Thickness(1),
            Child = content,
        };
        TextElement.SetFontFamily(panel, win.FontFamily);
        TextElement.SetFontSize(panel, win.FontSize);
        TextElement.SetForeground(panel, (Brush)res["Fg"]);

        // Soft shadow like a Windows 11 flyout, on a transparent canvas.
        var shadow = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = (Brush)res["Bg"],
            Effect = new DropShadowEffect { BlurRadius = 32, ShadowDepth = 8, Direction = 270, Opacity = light ? 0.18 : 0.45 },
        };
        var root = new Grid { Margin = new Thickness(32, 24, 32, 44) };
        root.Children.Add(shadow);
        root.Children.Add(panel);

        root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        root.Arrange(new Rect(root.DesiredSize));
        root.UpdateLayout();
        if (scrollTo > 0)
        {
            ((ScrollViewer)win.FindName("TodayView")).ScrollToVerticalOffset(scrollTo);
            root.UpdateLayout();
        }
        win.UpdateMoreHints(); // normally driven by scroll events after layout
        root.UpdateLayout();

        var w = root.DesiredSize.Width;
        var h = root.DesiredSize.Height;
        var bmp = new RenderTargetBitmap((int)(w * Scale), (int)(h * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        bmp.Render(root);

        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        png.Save(fs);

        win.AllowClose = true;
        win.Close();
        TextSize.Apply(1);
    }
}
