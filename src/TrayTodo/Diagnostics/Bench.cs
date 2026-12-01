using System;
using System.Collections.Generic;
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
            var first = Stopwatch.StartNew();
            win.Show();
            win.ShowToday();
            await Idle();
            lines.AppendLine($"first show: {first.Elapsed.TotalMilliseconds:N0} ms (process start to here {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:N0} ms)");

            // G. What picking up a task costs, step by step (as Grip_MouseDown does it), on a short
            //    list and a long one, first grab vs later ones (median of 15).
            {
                lines.AppendLine("grab, ms. UI thread: snapshot row | bake ghost | lift | overlay ctor || overlay thread, since ctor: running | list wnd | ghost wnd | surfaces | list drawn | list up | ghost up | shown || prefetch (UI, deferred) || UI wall total | UI CPU | overlay CPU || [old: bake with effect] | process CPU (15.6 ms clock: mean) || overlay CPU per step: list wnd | ghost wnd | surfaces | list drawn | list up | ghost up | shown");
                async Task Series(string name, TaskItem item)
                {
                    var first = await Grab(win, item);
                    var later = new List<double[]>();
                    for (var i = 0; i < 15; i++) later.Add(await Grab(win, item));
                    var med = Enumerable.Range(0, first.Length).Select(c => later.Select(x => x[c]).OrderBy(v => v).ElementAt(later.Count / 2)).ToArray();
                    med[17] = later.Average(x => x[17]); // CPU: the clock is coarse (15.6 ms), so the mean
                    string Fmt(double[] v) => string.Join(" ", v.Select(x => $"{x,5:N1}"));
                    lines.AppendLine($"  {name,-12} 1st  {Fmt(first)}");
                    lines.AppendLine($"  {name,-12} med  {Fmt(med)}");
                }
                // The ghost made with the cached shadow vs through the effect, pixel by pixel: every
                // row (one with three lines too), at the screen's scale and at others.
                var tall = new TaskItem { Text = "A long task that wraps onto more than one line, so its row is taller than the others are, and the shadow has to fit it" };
                store.TodayItems.Insert(2, tall);
                await Idle();
                var scales = new[] { VisualTreeHelper.GetDpi(win).DpiScaleY, 1.0, 1.25, 1.75, 2.0 };
                var dir0 = Path.GetDirectoryName(Path.GetFullPath(outFile))!;
                foreach (var hovered in new[] { true, false })
                foreach (var scale in scales)
                {
                    var sdpi = new DpiScale(scale, scale);
                    int rowsSeen = 0, fast = 0, differ = 0, worst = 0, total = 0;
                    foreach (var it in store.TodayItems)
                    {
                        if (win.TaskListContainer(it) is not FrameworkElement rr) continue;
                        Hover(rr, hovered);
                        var snapshot = DragGhost.Snapshot(rr, sdpi);
                        Hover(rr, false);
                        // At a scale other than the screen's, layout isn't rounded to its pixels: size
                        // the card to the snapshot's pixels, as layout rounding would.
                        double gw = scale == scales[0] ? rr.ActualWidth : snapshot.PixelWidth / scale;
                        double gh = scale == scales[0] ? rr.ActualHeight : snapshot.PixelHeight / scale;
                        var a = DragGhost.Bake(snapshot, gw, gh, sdpi);
                        if (DragGhost.LastWasCached) fast++;
                        var b = DragGhost.BakeWithEffect(snapshot, gw, gh, sdpi);
                        rowsSeen++;
                        if (a.Width != b.Width || a.Height != b.Height) { lines.AppendLine($"  ghost size differs at {scale}: {a.Width}x{a.Height} vs {b.Width}x{b.Height}"); continue; }
                        total += a.Pixels.Length;
                        for (var i = 0; i < a.Pixels.Length; i++)
                        {
                            var d = 0;
                            for (var c = 0; c < 32; c += 8) d = Math.Max(d, Math.Abs(((a.Pixels[i] >> c) & 0xFF) - ((b.Pixels[i] >> c) & 0xFF)));
                            if (d > 0) differ++;
                            worst = Math.Max(worst, d);
                        }
                        if (hovered && scale == scales[0] && (it == tall || it == store.TodayItems[1]))
                        {
                            var name = it == tall ? "tall" : "row";
                            SavePng(Path.Combine(dir0, $"ghost-{name}-cached.png"), a.Pixels, a.Width, a.Height, sdpi, premultiplied: true);
                            SavePng(Path.Combine(dir0, $"ghost-{name}-effect.png"), b.Pixels, b.Width, b.Height, sdpi, premultiplied: true);
                        }
                    }
                    lines.AppendLine($"ghost cached vs effect, {(hovered ? "hovered" : "plain  ")} rows, scale {scale:0.##}: {rowsSeen} rows ({fast} via cache), {differ} of {total} px differ, largest channel difference {worst}");
                }
                store.TodayItems.Remove(tall);
                await Idle();

                await Series("short (7)", store.TodayItems[1]);
                lines.AppendLine("  " + await Hold(win, store.TodayItems[1]));

                var extras = Enumerable.Range(0, 200).Select(i => new TaskItem { Text = $"Extra {i}" }).ToList();
                foreach (var x in extras) store.TodayItems.Insert(store.TodayItems.Count - 1, x);
                await Idle();
                win.TodayView.ScrollToEnd();
                await Idle();
                await Task.Delay(300);
                await Series($"long ({store.TodayItems.Count})", store.TodayItems[^8]);
                foreach (var x in extras) store.TodayItems.Remove(x);
                win.TodayView.ScrollToHome();
                await Idle();
            }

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

    /// <summary>One grab of <paramref name="item"/>, the steps Grip_MouseDown takes, timed (ms); then dropped again.</summary>
    static async Task<double[]> Grab(MainWindow win, TaskItem item)
    {
        await Idle();
        var row = (FrameworkElement)win.TaskListContainer(item)!;
        Hover(row, true); // the pointer is on the row's grip when it is grabbed
        var dpi = VisualTreeHelper.GetDpi(win);
        var old = Stopwatch.StartNew(); // the old way, for comparison: not part of the grab
        DragGhost.BakeWithEffect(DragGhost.Snapshot(row), row.ActualWidth, row.ActualHeight, dpi);
        var oldMs = old.Elapsed.TotalMilliseconds;
        await Idle();

        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var cycles0 = DragOverlay.ThreadCycles();
        var clock = Stopwatch.StartNew();
        var t = new double[4];
        var mark = 0.0;
        double Lap() { var now = clock.Elapsed.TotalMilliseconds; var d = now - mark; mark = now; return d; }
        var snap = DragGhost.Snapshot(row);
        t[0] = Lap();
        var ghostImage = DragGhost.Bake(snap, row.ActualWidth, row.ActualHeight, dpi);
        t[1] = Lap();
        var setup = win.LiftForDrag(item, row);
        t[2] = Lap();
        var view = win.TodayView.PointToScreen(new Point(0, 0));
        var rowScreen = row.PointToScreen(new Point(0, 0));
        var pad = (int)Math.Round(DragGhost.Pad * dpi.DpiScaleY);
        var ghost = new DragOverlay.Ghost
        {
            Pixels = ghostImage.Pixels, Width = ghostImage.Width, Height = ghostImage.Height,
            X = (int)Math.Round(rowScreen.X) - pad, Y = (int)Math.Round(rowScreen.Y) - pad, Pad = pad, Grab = 10,
        };
        var overlay = new DragOverlay(setup, (int)Math.Round(view.X), (int)Math.Round(view.Y), dpi.DpiScaleY, ghost, _ => { }, null);
        t[3] = Lap();
        var uiCycles = DragOverlay.ThreadCycles() - cycles0;
        overlay.Shown.Wait(2000);
        var sw = Stopwatch.StartNew();
        var c1 = DragOverlay.ThreadCycles();
        win.PrefetchAround((int)Math.Round(setup.Scroll)); // queued at Background priority right after the grab
        var prefetch = sw.Elapsed.TotalMilliseconds;
        uiCycles += DragOverlay.ThreadCycles() - c1;
        var cpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds; // the overlay's frame loop runs on from here: excluded as far as possible
        overlay.Dispose();
        Hover(row, false);
        item.IsDragging = false;
        win.ReleaseLift();
        await Idle();
        await Task.Delay(50);
        return [.. t, .. overlay.StartupMs, prefetch, t.Sum() + prefetch, uiCycles / CyclesPerMs, overlay.StartupCycles / CyclesPerMs, oldMs, cpu,
            .. overlay.StartupStepCycles.Skip(1).Select(c => c / CyclesPerMs)];
    }

    /// <summary>For scale: a grab held still for 1 s (no pointer movement: the overlay idles at the display rate), CPU used.</summary>
    static async Task<string> Hold(MainWindow win, TaskItem item)
    {
        await Idle();
        var proc = Process.GetCurrentProcess();
        var idleCpu = "";
        for (var k = 0; k < 3; k++)
        {
            var idle0 = proc.TotalProcessorTime;
            await Task.Delay(1000);
            proc.Refresh();
            idleCpu += $" {(proc.TotalProcessorTime - idle0).TotalMilliseconds:N0}";
        }
        var row = (FrameworkElement)win.TaskListContainer(item)!;
        var dpi = VisualTreeHelper.GetDpi(win);
        var cpu0 = proc.TotalProcessorTime;
        var ui0 = DragOverlay.ThreadCycles();
        var ghostImage = DragGhost.Bake(DragGhost.Snapshot(row), row.ActualWidth, row.ActualHeight, dpi);
        var setup = win.LiftForDrag(item, row);
        var view = win.TodayView.PointToScreen(new Point(0, 0));
        var pad = (int)Math.Round(DragGhost.Pad * dpi.DpiScaleY);
        var rowScreen = row.PointToScreen(new Point(0, 0));
        var ghost = new DragOverlay.Ghost
        {
            Pixels = ghostImage.Pixels, Width = ghostImage.Width, Height = ghostImage.Height,
            X = (int)Math.Round(rowScreen.X) - pad, Y = (int)Math.Round(rowScreen.Y) - pad, Pad = pad, Grab = 10,
        };
        var overlay = new DragOverlay(setup, (int)Math.Round(view.X), (int)Math.Round(view.Y), dpi.DpiScaleY, ghost, _ => { }, null);
        await Task.Delay(1000);
        overlay.Dispose();
        await Task.Delay(100);
        var cpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
        var ui = (DragOverlay.ThreadCycles() - ui0) / CyclesPerMs;
        item.IsDragging = false;
        win.ReleaseLift();
        await Idle();
        return $"held 1 s: process CPU {cpu:N0} ms, of which UI thread {ui:N0} ms, overlay thread {overlay.RunCycles / CyclesPerMs:N0} ms; before it, three idle seconds: process{idleCpu} ms";
    }

    static double _cyclesPerMs;
    /// <summary>Thread cycles per ms of busy time, measured once by spinning.</summary>
    static double CyclesPerMs
    {
        get
        {
            if (_cyclesPerMs > 0) return _cyclesPerMs;
            var best = 0.0;
            for (var k = 0; k < 5; k++)
            {
                var c0 = DragOverlay.ThreadCycles();
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalMilliseconds < 20) { }
                best = Math.Max(best, (DragOverlay.ThreadCycles() - c0) / sw.Elapsed.TotalMilliseconds);
            }
            return _cyclesPerMs = best;
        }
    }

    /// <summary>Gives a row its hover look (as when the pointer is on it), or takes it away.</summary>
    static void Hover(FrameworkElement container, bool on)
    {
        var cp = (ContentPresenter)container;
        var row = (Border)cp.ContentTemplate.FindName("row", cp);
        var grip = (UIElement)cp.ContentTemplate.FindName("grip", cp);
        if (on)
        {
            row.SetCurrentValue(Border.BackgroundProperty, row.FindResource("RowHover"));
            grip.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
        }
        else
        {
            row.InvalidateProperty(Border.BackgroundProperty);
            grip.InvalidateProperty(UIElement.VisibilityProperty);
        }
        container.UpdateLayout();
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
        for (var rep = 0; rep < 2; rep++)
        {
            lines.AppendLine("  pointer still:                    " + await Drag(() => Task.Delay(3000)));
            lines.AppendLine("  pointer moving (rows sliding):    " + await Drag(() => Hold(1)));
            lines.AppendLine("  auto-scroll, pointer still:       " + await Drag(() => Hold(2, 3)));
            lines.AppendLine("  auto-scroll, pointer moving:      " + await Drag(() => Hold(4, 5)));
            lines.AppendLine("  wheel 20 notches/s, still:        " + await Drag(() => Wheel(false)));
            lines.AppendLine("  wheel 20 notches/s, moving:       " + await Drag(() => Wheel(true)));
        }

        foreach (var x in extras) store.TodayItems.Remove(x);
        win.TodayView.ScrollToHome();
        await Idle();
    }

    static void SavePng(string path, int[] pixels, int w, int h, DpiScale dpi, bool premultiplied = false)
    {
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
            w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, premultiplied ? PixelFormats.Pbgra32 : PixelFormats.Bgra32, null, pixels, w * 4)));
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
