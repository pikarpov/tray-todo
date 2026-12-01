using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Diagnostics: `TrayTodo.exe --bench &lt;file&gt;` runs the real popup offscreen against a large
/// synthetic history and measures History realization and reopen latency.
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

            // 0. Slide animation pacing: all today rows slide at once (like making room during a
            //    drag); count distinct frames and the longest gap between them.
            {
                var rows = store.TodayItems.Select(t => (FrameworkElement?)win.TaskListContainer(t)).OfType<FrameworkElement>().ToList();
                var tts = rows.Select(r => { var t = new TranslateTransform(); r.RenderTransform = t; return t; }).ToList();
                var probe = tts[0];
                var seen = 0;
                var last = double.NaN;
                var gap = 0.0;
                var clock = Stopwatch.StartNew();
                var lastAt = 0.0;
                EventHandler count = (_, _) =>
                {
                    if (probe.Y == last) return;
                    last = probe.Y;
                    var now = clock.Elapsed.TotalMilliseconds;
                    if (seen++ > 0) gap = Math.Max(gap, now - lastAt);
                    lastAt = now;
                };
                CompositionTarget.Rendering += count;
                var finished = new TaskCompletionSource();
                for (var k = 0; k < tts.Count; k++)
                {
                    var anim = new System.Windows.Media.Animation.DoubleAnimation(0, 40, TimeSpan.FromSeconds(1)) { AutoReverse = false };
                    if (k == 0) anim.Completed += (_, _) => finished.SetResult();
                    tts[k].BeginAnimation(TranslateTransform.YProperty, anim);
                }
                await finished.Task;
                CompositionTarget.Rendering -= count;
                foreach (var r in rows) r.RenderTransform = Transform.Identity;
                lines.AppendLine($"slide {rows.Count} rows ({RenderOptions.ProcessRenderMode}): {seen} frames in 1 s, longest gap {gap:N0} ms, CPU {(Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds):N0} ms total");
            }

            // 1. History: rows in the list vs UI rows actually created.
            win.ShowHistory();
            await Idle();
            var list = (ItemsControl)win.FindName("HistoryList");
            var realized = Enumerable.Range(0, list.Items.Count)
                .Count(i => list.ItemContainerGenerator.ContainerFromIndex(i) != null);
            lines.AppendLine($"history: {list.Items.Count} rows, {realized} realized");
            win.ShowToday();
            lines.AppendLine($"history after leaving it: {(list.ItemsSource == null ? "released" : "still held")}");

            // 2. Reopen latency: show -> laid out -> idle, after a trim (cold) vs without (warm).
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
}
