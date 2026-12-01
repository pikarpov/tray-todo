using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Diagnostics: `TrayTodo.exe --bench &lt;file&gt;` runs the real popup offscreen against a large
/// synthetic history and measures drag rendering cost, History realization and reopen latency.
/// Uses a temporary tasks file; never touches the real one.
/// </summary>
static class Bench
{
    public static async void Run(string outFile)
    {
        var lines = new StringBuilder();
        var tmp = Path.Combine(Path.GetTempPath(), $"traytodo-bench-{Environment.ProcessId}.md");
        try
        {
            Theme.Apply();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var md = new StringBuilder($"# {today:yyyy-MM-dd}\n");
            for (var i = 1; i <= 6; i++) md.Append($"- [ ] Task number {i} for today\n");
            for (var d = 1; d <= 200; d++)
            {
                md.Append($"\n# {today.AddDays(-d):yyyy-MM-dd}\n");
                for (var i = 1; i <= 5; i++) md.Append($"- [x] Finished task {i} on day {d}\n");
            }
            File.WriteAllText(tmp, md.ToString());

            var store = new TaskStore(tmp) { ReadOnly = true };
            store.Load();
            var win = new MainWindow(store) { Left = -20000, Top = -20000, ShowActivated = false };
            win.Show();
            win.ShowToday();
            await Idle();

            // 1. Drag: move the ghost one step per rendered frame, baked shadow vs live DropShadowEffect.
            var row = (FrameworkElement)win.TaskListContainer(store.TodayItems[0])!;
            var layer = (Canvas)win.FindName("DragLayer");
            var baked = win.MakeGhost(row, out var h);
            var live = new Border
            {
                Width = row.ActualWidth, Height = h, CornerRadius = new CornerRadius(6),
                Background = Brushes.Gray,
                Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.3 },
            };
            foreach (var (name, ghost) in new (string, FrameworkElement)[] { ("live shadow", live), ("baked shadow", baked) })
            {
                layer.Children.Add(ghost);
                var cpu = await CpuOverFrames(240, f => Canvas.SetTop(ghost, 20 + f % 200));
                layer.Children.Remove(ghost);
                lines.AppendLine($"drag, {name,-13}: {cpu,6:N0} ms CPU over 240 frames");
            }

            // 2. History: rows in the list vs UI rows actually created.
            win.ShowHistory();
            await Idle();
            var list = (ItemsControl)win.FindName("HistoryList");
            var realized = Enumerable.Range(0, list.Items.Count)
                .Count(i => list.ItemContainerGenerator.ContainerFromIndex(i) != null);
            lines.AppendLine($"history: {list.Items.Count} rows, {realized} realized");
            win.ShowToday();
            lines.AppendLine($"history after leaving it: {(list.ItemsSource == null ? "released" : "still held")}");

            // 3. Reopen latency: show -> laid out -> idle, after a trim (cold) vs without (warm).
            foreach (var trim in new[] { true, false })
            {
                var times = new double[5];
                for (var i = 0; i < times.Length; i++)
                {
                    win.Hide();
                    await Idle();
                    if (trim) MemoryTrim.Run();
                    var sw = Stopwatch.StartNew();
                    win.Show();
                    win.UpdateLayout();
                    await Idle();
                    times[i] = sw.Elapsed.TotalMilliseconds;
                }
                Array.Sort(times);
                lines.AppendLine($"reopen {(trim ? "after trim" : "warm      ")}: median {times[2],5:N1} ms");
            }

            win.AllowClose = true;
            win.Close();
        }
        catch (Exception ex)
        {
            lines.AppendLine("ERROR: " + ex);
        }
        finally
        {
            File.Delete(tmp);
            File.WriteAllText(outFile, lines.ToString());
            Application.Current.Shutdown();
        }
    }

    static Task Idle() => Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    /// <summary>Runs <paramref name="step"/> once per rendered frame and returns process CPU ms used.</summary>
    static Task<double> CpuOverFrames(int frames, Action<int> step)
    {
        var done = new TaskCompletionSource<double>();
        using var p = Process.GetCurrentProcess();
        var start = p.TotalProcessorTime;
        var f = 0;
        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            if (f < frames) { step(f++); return; }
            CompositionTarget.Rendering -= onFrame;
            using var q = Process.GetCurrentProcess();
            done.SetResult((q.TotalProcessorTime - start).TotalMilliseconds);
        };
        CompositionTarget.Rendering += onFrame;
        return done.Task;
    }
}
