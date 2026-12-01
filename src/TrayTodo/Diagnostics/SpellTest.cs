using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Diagnostics: `TrayTodo.exe --spell-test &lt;file&gt;` spell-checks sample text in an offscreen text
/// box (same setup as the task rows) and writes the words it flags to the file.
/// </summary>
static class SpellTest
{
    public static void Run(string outFile)
    {
        var samples = new (string Lang, string Text)[]
        {
            ("en-US", "Call the bank about the mortgage tomorrow mornng"),
            ("ru-RU", "Позвонить в банк завтра утрм"),
        };
        var panel = new StackPanel();
        var boxes = new List<(string Lang, TextBox Box)>();
        foreach (var (lang, text) in samples)
        {
            var tb = new TextBox { Text = text, Language = XmlLanguage.GetLanguage(lang), Width = 600 };
            SpellCheck.SetIsEnabled(tb, true);
            panel.Children.Add(tb);
            boxes.Add((lang, tb));
        }
        var win = new Window
        {
            Content = panel, Left = -20000, Top = -20000, Width = 700, Height = 200,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        win.Show();

        // The real popup, offscreen, with sample tasks (read-only store).
        var store = new TaskStore { ReadOnly = true };
        store.TodayItems.Add(new TaskItem { Text = "Call the bank about the mortgage tomorrow mornng" });
        store.TodayItems.Add(new TaskItem { Text = "Позвонить в банк завтра утрм" });
        store.TodayItems.Add(new TaskItem { Text = "Review the quarterly report", Done = true });
        var popup = new MainWindow(store) { Left = -20000, Top = -20000, ShowActivated = false };
        popup.Show();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var lines = new List<string>();
            foreach (var (lang, tb) in boxes)
            {
                var flagged = new List<string>();
                var i = 0;
                while (i < tb.Text.Length)
                {
                    var next = tb.GetNextSpellingErrorCharacterIndex(i, LogicalDirection.Forward);
                    if (next < 0) break;
                    var len = Math.Max(1, tb.GetSpellingErrorLength(next));
                    flagged.Add(tb.Text.Substring(next, len));
                    i = next + len;
                }
                lines.Add($"{lang} | {tb.Text} | flagged: {string.Join(", ", flagged)}");
            }
            foreach (var item in store.TodayItems)
            {
                if (popup.TaskListContainer(item) is not { } c || MainWindow.FindChild<TextBox>(c) is not { } tb) continue;
                var flagged = new List<string>();
                var i = 0;
                while (i < tb.Text.Length)
                {
                    var next = tb.GetNextSpellingErrorCharacterIndex(i, LogicalDirection.Forward);
                    if (next < 0) break;
                    var len = Math.Max(1, tb.GetSpellingErrorLength(next));
                    flagged.Add(tb.Text.Substring(next, len));
                    i = next + len;
                }
                lines.Add($"ROW {tb.Language} | spell={SpellCheck.GetIsEnabled(tb)} | {tb.Text} | flagged: {string.Join(", ", flagged)}");
            }
            File.WriteAllLines(outFile, lines);
            popup.AllowClose = true;
            popup.Close();
            win.Close();
            Application.Current.Shutdown();
        };
        timer.Start();
    }
}
