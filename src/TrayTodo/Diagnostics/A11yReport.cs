using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// `TrayTodo.exe --a11y-report &lt;file&gt;` shows the popup off-screen (not activated) with sample
/// tasks and writes the UI Automation tree a screen reader gets (control type, name, help text,
/// state), read through the same client API Narrator uses. Never touches the real tasks file.
/// </summary>
static class A11yReport
{
    public static void Run(string file)
    {
        Theme.Apply(false, 0x60CDFF);
        var store = new TaskStore { ReadOnly = true };
        store.TodayItems.Add(new TaskItem { Text = "Buy milk", Done = true });
        store.TodayItems.Add(new TaskItem { Text = "Call the bank", Since = DateOnly.FromDateTime(DateTime.Now).AddDays(-2) });
        store.TodayItems.Add(new TaskItem { Text = "Read https://example.com/post" });
        store.TodayItems.Add(new TaskItem { Text = "Study", Repeat = new Repeat(Repeat.Weekdays, DateOnly.FromDateTime(DateTime.Now).AddDays(10)) });
        store.TodayItems.Add(new TaskItem());
        store.WaitingItems.Add(new TaskItem { Text = "Water the plants", Repeat = new Repeat(Repeat.Bit(DateTime.Now.AddDays(2).DayOfWeek)) });

        var win = new MainWindow(store)
        {
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000,
        };
        win.ShowToday();
        win.SetWaitingOpen(true);
        win.Show();
        var hwnd = new WindowInteropHelper(win).Handle;

        // A UIA client must not block the UI thread it reads from: walk on another thread.
        var dispatcher = Application.Current.Dispatcher;
        new Thread(() =>
        {
            var sb = new StringBuilder();
            try
            {
                Walk(AutomationElement.FromHandle(hwnd), 0, sb);
                // Then with the repeat editor open.
                dispatcher.Invoke(() => win.OpenRepeat(win.TodayTasks[3]));
                Thread.Sleep(300);
                sb.Append("\n--- repeat editor open ---\n");
                Walk(AutomationElement.FromHandle(hwnd), 0, sb);
            }
            catch (Exception ex) { sb.Append("FAILED: ").Append(ex).Append('\n'); }
            File.WriteAllText(file, sb.ToString());
            dispatcher.InvokeAsync(() =>
            {
                win.AllowClose = true;
                win.Close();
                Application.Current.Shutdown();
            });
        }) { IsBackground = true }.Start();
    }

    static void Walk(AutomationElement element, int depth, StringBuilder sb)
    {
        var c = element.Current;
        sb.Append(new string(' ', depth * 2)).Append(c.ControlType.ProgrammaticName.Replace("ControlType.", ""));
        sb.Append(" name=\"").Append(Printable(c.Name)).Append('"');
        if (c.HelpText is { Length: > 0 } help) sb.Append(" help=\"").Append(help).Append('"');
        if (c.ItemStatus is { Length: > 0 } status) sb.Append(" status=\"").Append(status).Append('"');
        if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) sb.Append(" toggle=").Append(((TogglePattern)t).Current.ToggleState);
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) sb.Append(" value=\"").Append(((ValuePattern)v).Current.Value).Append('"');
        if (!c.IsKeyboardFocusable) sb.Append(" (not focusable)");
        if (c.IsOffscreen) sb.Append(" (offscreen: skipped by readers)");
        sb.Append('\n');
        for (var child = TreeWalker.ControlViewWalker.GetFirstChild(element); child != null;
             child = TreeWalker.ControlViewWalker.GetNextSibling(child))
            Walk(child, depth + 1, sb);
    }

    /// <summary>Icon-font glyphs (private use area) shown as code points: that is what a reader would get.</summary>
    static string Printable(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s) sb.Append(ch is >= '\uE000' and <= '\uF8FF' ? $"<U+{(int)ch:X4}>" : ch.ToString());
        return sb.ToString();
    }
}
