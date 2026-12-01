using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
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

            // 1. Drag overlay: does its first frame match what WPF shows (no jump when a row is
            //    grabbed), and what does composing a frame cost while rows slide?
            {
                var item = store.TodayItems[1];
                var row = (FrameworkElement)win.TaskListContainer(item)!;
                var setup = win.LiftForDrag(item, row);
                await Idle(); // WPF renders the emptied slot
                var r = new DragListRenderer(setup);
                r.Render();

                var (shot, sw, _) = Capture(win);
                var dpi = VisualTreeHelper.GetDpi(win);
                var at = win.TodayView.TranslatePoint(new Point(0, 0), win);
                int ox = (int)Math.Round(at.X * dpi.DpiScaleX), oy = (int)Math.Round(at.Y * dpi.DpiScaleY);
                int w = setup.Width, vh = setup.ViewHeight, differ = 0, worst = 0;
                var crop = new int[w * vh];
                for (var y = 0; y < vh; y++)
                    for (var x = 0; x < w; x++)
                    {
                        int a = r.Frame[y * w + x], b = crop[y * w + x] = shot[(oy + y) * sw + ox + x] | unchecked((int)0xFF000000);
                        var d = 0;
                        for (var c = 0; c < 24; c += 8) d = Math.Max(d, Math.Abs(((a >> c) & 0xFF) - ((b >> c) & 0xFF)));
                        if (d > 0) differ++;
                        worst = Math.Max(worst, d);
                    }
                var dir = Path.GetDirectoryName(Path.GetFullPath(outFile))!;
                SavePng(Path.Combine(dir, "drag-overlay.png"), r.Frame, w, vh, dpi);
                SavePng(Path.Combine(dir, "drag-window.png"), crop, w, vh, dpi);
                lines.AppendLine($"drag seam vs WPF render (scale {dpi.DpiScaleY:0.##}): {differ} of {w * vh} px differ, largest channel difference {worst}");

                // Dragged two rows down and settled: the old slot should be closed, the gap two rows lower.
                r.Aim(setup.DragTop + 2 * setup.DragHeight);
                for (var i = 0; i < 60; i++) r.Step(1 / 120.0);
                r.Render();
                SavePng(Path.Combine(dir, "drag-settled.png"), r.Frame, w, vh, dpi);
                lines.AppendLine($"drag settled: target {r.Target}, settled {r.Settled}");

                // Every row sliding back and forth, the way a fast drag does.
                var clock = Stopwatch.StartNew();
                var redraws = 0;
                const int frames = 480;
                for (var f = 0; f < frames; f++)
                {
                    if (f % 30 == 0) r.Aim(f / 30 % 2 == 0 ? setup.ContentHeight : 0);
                    r.Step(1 / 120.0);
                    if (r.Render()) redraws++;
                }
                lines.AppendLine($"drag compose: {clock.Elapsed.TotalMilliseconds * 1000 / frames:N0} µs per frame ({w}x{vh} px, {redraws} of {frames} frames redrawn)");
                item.IsDragging = false;
                win.ReleaseLift();

                // Long list (200 tasks), scrolled to the bottom: the overlay must start from the same
                // picture there too; and what a grab costs (time, memory) and a frame costs there.
                var extras = Enumerable.Range(0, 200).Select(i => new TaskItem { Text = $"Extra {i}" }).ToList();
                foreach (var x in extras) store.TodayItems.Insert(store.TodayItems.Count - 1, x);
                await Idle();
                win.TodayView.ScrollToEnd();
                await Idle();
                await Task.Delay(300); // edge fades finish animating
                var mid = store.TodayItems[^8];
                var sc = VisualTreeHelper.GetDpi(win).DpiScaleY;
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var proc = Process.GetCurrentProcess();
                proc.Refresh();
                var before = proc.PrivateMemorySize64;
                var grab = Stopwatch.StartNew();
                var s2 = win.LiftForDrag(mid, (FrameworkElement)win.TaskListContainer(mid)!);
                var grabMs = grab.Elapsed.TotalMilliseconds;
                proc.Refresh();
                lines.AppendLine($"long list grab ({store.TodayItems.Count} rows, content {s2.Width}x{s2.ContentHeight} px): {grabMs:N0} ms, private +{(proc.PrivateMemorySize64 - before) / 1048576.0:N1} MB");
                var r2 = new DragListRenderer(s2);
                await Idle();
                r2.Render();
                SavePng(Path.Combine(dir, "drag-long-start.png"), r2.Frame, s2.Width, s2.ViewHeight, VisualTreeHelper.GetDpi(win));
                var (shot2, sw2, _) = Capture(win);
                var at2 = win.TodayView.TranslatePoint(new Point(0, 0), win);
                int ox2 = (int)Math.Round(at2.X * sc), oy2 = (int)Math.Round(at2.Y * sc), differ2 = 0;
                var crop2 = new int[s2.Width * s2.ViewHeight];
                for (var y = 0; y < s2.ViewHeight; y++)
                    for (var x = 0; x < s2.Width; x++)
                        if (r2.Frame[y * s2.Width + x] != (crop2[y * s2.Width + x] = shot2[(oy2 + y) * sw2 + ox2 + x] | unchecked((int)0xFF000000))) differ2++;
                var blank2 = r2.Frame.All(p => p == s2.Background);
                SavePng(Path.Combine(dir, "drag-long-window.png"), crop2, s2.Width, s2.ViewHeight, VisualTreeHelper.GetDpi(win));
                lines.AppendLine($"long list seam: {differ2} of {s2.Width * s2.ViewHeight} px differ{(blank2 ? " (overlay frame is BLANK)" : "")}");

                // A typical drag: a couple of rows up and down, rows easing all the time.
                var clock2 = Stopwatch.StartNew();
                var redraws2 = 0;
                for (var f = 0; f < frames; f++)
                {
                    if (f % 30 == 0) r2.Aim(s2.DragTop + (f / 30 % 2 == 0 ? -2 : 2) * s2.DragHeight);
                    r2.Step(1 / 120.0);
                    if (r2.Render()) redraws2++;
                }
                lines.AppendLine($"long list compose, 2-row moves: {clock2.Elapsed.TotalMilliseconds * 1000 / frames:N0} µs per frame ({redraws2} of {frames} frames redrawn)");
                // Auto-scrolling up at the edge (600 DIP/s), the strips coming in ahead of it.
                var snap = win.CurrentDragSnapshot!;
                var clock3 = Stopwatch.StartNew();
                var strips = 0.0;
                var renderMs = 0.0;
                var lines3 = 0;
                for (var f = 0; f < frames; f++)
                {
                    r2.ScrollBy(-600 * sc / 120);
                    if (f % 8 == 0) // the 15 Hz scroll sync's prefetch
                    {
                        var t0 = clock3.Elapsed.TotalMilliseconds;
                        snap.Ensure(r2.ScrollPx - s2.ViewHeight, r2.ScrollPx + 2 * s2.ViewHeight);
                        strips += clock3.Elapsed.TotalMilliseconds - t0;
                    }
                    r2.Aim(r2.ScrollPx + 10);
                    r2.Step(1 / 120.0);
                    var t1 = clock3.Elapsed.TotalMilliseconds;
                    r2.Render(r2.Frame, out var dt0, out var db0);
                    renderMs += clock3.Elapsed.TotalMilliseconds - t1;
                    lines3 += db0 - dt0;
                }
                lines.AppendLine($"  of which Render {renderMs * 1000 / frames:N0} µs, upload span avg {lines3 / frames} lines");
                lines.AppendLine($"long list compose, auto-scrolling: {(clock3.Elapsed.TotalMilliseconds - strips) * 1000 / frames:N0} µs per frame, plus {strips:N0} ms rendering strips (UI thread) over {frames / 120.0:N0} s");

                r2.Aim(s2.DragTop + 2 * s2.DragHeight);
                for (var i = 0; i < 60; i++) r2.Step(1 / 120.0);
                r2.Render();
                SavePng(Path.Combine(dir, "drag-long-settled.png"), r2.Frame, s2.Width, s2.ViewHeight, VisualTreeHelper.GetDpi(win));
                mid.IsDragging = false;
                win.ReleaseLift();

                // Back to the original list, so the sections below measure the same thing as before.
                foreach (var x in extras) store.TodayItems.Remove(x);
                win.TodayView.ScrollToHome();
                await Idle();
            }

            // 1b. A real drag overlay (offscreen, like the popup) over a 60-task list, with a scripted
            //     pointer: where does the overlay thread's time go while rows slide, the list
            //     auto-scrolls or the wheel scrolls it? Not covered: WPF's handling of the real mouse
            //     moves, and WPF re-rendering the hidden list as it scrolls (WPF rasterizes a window
            //     only where it meets a display: scrolling this offscreen popup at 60 Hz costs ~1%).
            await DragCpu(win, store, lines);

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

    static async Task DragCpu(MainWindow win, TaskStore store, StringBuilder lines)
    {
        var extras = Enumerable.Range(0, 54).Select(i => new TaskItem { Text = $"Extra task {i}" }).ToList();
        foreach (var x in extras) store.TodayItems.Insert(store.TodayItems.Count - 1, x);
        win.TodayView.ScrollToHome();
        await Idle();
        var scale = VisualTreeHelper.GetDpi(win).DpiScaleY;
        var listTop = (int)Math.Round(win.TodayView.PointToScreen(new Point(0, 0)).Y);
        var vh = (int)Math.Round(win.TodayView.ViewportHeight * scale);
        var mid = listTop + vh / 2;
        lines.AppendLine($"drag CPU, real overlay offscreen, {store.TodayItems.Count} rows, view {vh} px, scale {scale:0.##}:");

        var clock = Stopwatch.StartNew();
        var mode = new int[1];
        double Wave() => Math.Abs(Math.Sin(clock.Elapsed.TotalSeconds * 2 * Math.PI * 1.5));
        int Cursor() => Volatile.Read(ref mode[0]) switch
        {
            1 => mid + (int)(60 * scale * Math.Sin(clock.Elapsed.TotalSeconds * 2 * Math.PI * 1.5)), // rows sliding
            2 => listTop + vh - (int)(4 * scale), // held at the bottom edge
            3 => listTop + (int)(4 * scale),      // held at the top edge
            4 => listTop + vh - (int)((4 + 18 * Wave()) * scale), // moving within the bottom edge zone (24 DIP)
            5 => listTop + (int)((4 + 18 * Wave()) * scale),      // ... the top one
            _ => mid,
        };

        async Task<string> Drag(Func<Task> script)
        {
            win.TodayView.ScrollToHome();
            await Idle();
            await Task.Delay(300);
            var item = store.TodayItems[3];
            var row = (FrameworkElement)win.TaskListContainer(item)!;
            Volatile.Write(ref mode[0], 0);
            win.StartDrag(item, row, Cursor, new DragStats { Enabled = true });
            await script();
            var line = win.EndDrag() ?? "";
            await Task.Delay(400); // the glide, and the overlay going away
            await Idle();
            var at = line.IndexOf("|  threads", StringComparison.Ordinal);
            return at < 0 ? line : line[(at + 3)..];
        }
        async Task Hold(int m1, int m2 = -1)
        {
            Volatile.Write(ref mode[0], m1); await Task.Delay(2500);
            if (m2 >= 0) { Volatile.Write(ref mode[0], m2); await Task.Delay(2500); }
        }
        async Task Wheel(bool wiggle)
        {
            if (wiggle) Volatile.Write(ref mode[0], 1);
            for (var i = 0; i < 80; i++) { win.DragWheel(i / 20 % 2 == 0 ? -120 : 120); await Task.Delay(50); }
        }

        await Task.Delay(2000); // let the inserted rows' background work (spell check) settle
        await Drag(() => Task.Delay(1000)); // warm-up
        {
            // Strips rendered while the list content is hidden (TRAYTODO_DRAGHIDE) must not differ.
            var item = store.TodayItems[3];
            var content = (UIElement)win.TodayView.Content;
            int[][] Strips(bool hidden)
            {
                if (hidden) content.Opacity = 0;
                var setup = win.LiftForDrag(item, (FrameworkElement)win.TaskListContainer(item)!);
                var snap = win.CurrentDragSnapshot!;
                snap.Ensure(0, setup.ContentHeight);
                var tiles = Enumerable.Range(0, snap.Tiles.Count).Select(t =>
                {
                    var px = new int[snap.Tiles.Width * snap.Tiles.Rows(t)];
                    snap.Tiles.CopyLines(t * ContentTiles.TileHeight, snap.Tiles.Rows(t), px, 0);
                    return px;
                }).ToArray();
                item.IsDragging = false;
                win.ReleaseLift();
                content.ClearValue(UIElement.OpacityProperty);
                return tiles;
            }
            var shown = Strips(false);
            await Idle();
            var hiddenStrips = Strips(true);
            await Idle();
            var differ = shown.Zip(hiddenStrips, (a, b) => a.Zip(b).Count(p => p.First != p.Second)).Sum();
            lines.AppendLine($"  strips rendered with the list content hidden: {differ} of {shown.Sum(t => t.Length)} px differ");
        }
        for (var rep = 0; rep < 4; rep++)
        {
            MainWindow.HideListWhileDragging = rep % 2 == 1;
            lines.AppendLine($" list content hidden during the drag: {MainWindow.HideListWhileDragging}");
            lines.AppendLine("  pointer still:                    " + await Drag(() => Task.Delay(3000)));
            lines.AppendLine("  pointer moving (rows sliding):    " + await Drag(() => Hold(1)));
            lines.AppendLine("  auto-scroll, pointer still:       " + await Drag(() => Hold(2, 3)));
            lines.AppendLine("  auto-scroll, pointer moving:      " + await Drag(() => Hold(4, 5)));
            lines.AppendLine("  wheel 20 notches/s, still:        " + await Drag(() => Wheel(false)));
            lines.AppendLine("  wheel 20 notches/s, moving:       " + await Drag(() => Wheel(true)));
        }

        MainWindow.HideListWhileDragging = false;
        foreach (var x in extras) store.TodayItems.Remove(x);
        win.TodayView.ScrollToHome();
        await Idle();
    }

    static void SavePng(string path, int[] pixels, int w, int h, DpiScale dpi)
    {
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
            w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Bgra32, null, pixels, w * 4)));
        using var fs = File.Create(path);
        png.Save(fs);
    }

    /// <summary>The whole popup as WPF renders it right now: BGRA, width × height device pixels.</summary>
    static (int[] Pixels, int Width, int Height) Capture(Window win)
    {
        var dpi = VisualTreeHelper.GetDpi(win);
        var root = (FrameworkElement)win.Content;
        int w = (int)Math.Ceiling(win.ActualWidth * dpi.DpiScaleX), h = (int)Math.Ceiling(win.ActualHeight * dpi.DpiScaleY);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var area = new Rect(0, 0, win.ActualWidth, win.ActualHeight);
            dc.DrawRectangle(win.Background, null, area);
            dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area, Stretch = Stretch.Fill }, null, area);
        }
        bmp.Render(dv);
        var pixels = new int[w * h];
        bmp.CopyPixels(pixels, w * 4, 0);
        return (pixels, w, h);
    }

    static Task Idle() => Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
}
