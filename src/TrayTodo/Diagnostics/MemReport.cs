using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Diagnostics: `TrayTodo.exe --mem-report &lt;file&gt; [trimAfter [reportAfter]] [background]` builds the popup
/// like a normal start, shows and hides it offscreen, trims, then writes how much of the process's private
/// memory is .NET's GC heap. trimAfter (default 0) is the seconds from hiding to the trim (the app waits 45);
/// reportAfter (default 2) the seconds from the trim to the report, to see the steady state in the tray.
/// `background` never shows the popup, like a `--background` start (the app trims 5 s after start).
/// </summary>
static class MemReport
{
    public static void Run(string outFile, int trimAfter = 0, int reportAfter = 2, bool background = false)
    {
        Theme.Apply();
        var store = new TaskStore { ReadOnly = true };
        store.TodayItems.Add(new TaskItem { Text = "Sample task" });
        var win = new MainWindow(store) { Left = -20000, Top = -20000, ShowActivated = false };
        if (background) new WindowInteropHelper(win).EnsureHandle();
        else win.Show();

        var step = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            switch (step++)
            {
                case 0:
                    win.Hide();
                    if (trimAfter > 0) { timer.Interval = TimeSpan.FromSeconds(trimAfter); return; }
                    step++;
                    goto case 1;
                case 1:
                    MemoryTrim.Run();
                    timer.Interval = TimeSpan.FromSeconds(Math.Max(1, reportAfter));
                    return;
            }
            timer.Stop();
            // Read the counters first, with a cheap call: Process.GetCurrentProcess() snapshots every
            // process on the machine, which adds several MB to the very numbers it reports.
            var c = new ProcessMemoryCounters { cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
            GetProcessMemoryInfo(Native.GetCurrentProcess(), ref c, c.cb);
            var gc = GC.GetGCMemoryInfo();
            using var p = Process.GetCurrentProcess();
            File.WriteAllLines(outFile, new[]
            {
                $"render mode      : {System.Windows.Media.RenderOptions.ProcessRenderMode} (tier {System.Windows.Media.RenderCapability.Tier >> 16})",
                $"private bytes    : {c.PrivateUsage / 1048576.0:N1} MB",
                $"working set      : {c.WorkingSetSize / 1048576.0:N1} MB",
                $"GC heap size     : {gc.HeapSizeBytes / 1048576.0:N1} MB",
                $"GC committed     : {gc.TotalCommittedBytes / 1048576.0:N1} MB",
                $"non-GC private   : {((long)c.PrivateUsage - gc.TotalCommittedBytes) / 1048576.0:N1} MB",
                $"threads, handles : {p.Threads.Count}, {p.HandleCount}",
                $"CPU since start  : {p.TotalProcessorTime.TotalMilliseconds:N0} ms",
                $"scenario         : {(background ? "background start" : "shown and hidden")}, trim {trimAfter} s after hiding, report {Math.Max(1, reportAfter)} s after the trim",
            });
            win.AllowClose = true;
            win.Close();
            Application.Current.Shutdown();
        };
        timer.Start();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessMemoryCounters
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("psapi.dll")]
    static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);
}
