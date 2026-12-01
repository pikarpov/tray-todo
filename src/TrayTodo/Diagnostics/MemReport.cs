using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace TrayTodo;

/// <summary>
/// Diagnostics: `TrayTodo.exe --mem-report &lt;file&gt;` builds the popup like a normal start, shows and hides
/// it offscreen, trims, then writes how much of the process's private memory is .NET's GC heap.
/// </summary>
static class MemReport
{
    public static void Run(string outFile)
    {
        Theme.Apply();
        var store = new TaskStore { ReadOnly = true };
        store.TodayItems.Add(new TaskItem { Text = "Sample task" });
        var win = new MainWindow(store) { Left = -20000, Top = -20000, ShowActivated = false };
        win.Show();

        var step = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            if (step++ == 0) { win.Hide(); MemoryTrim.Run(); return; }
            timer.Stop();
            var gc = GC.GetGCMemoryInfo();
            using var p = Process.GetCurrentProcess();
            File.WriteAllLines(outFile, new[]
            {
                $"render mode      : {System.Windows.Media.RenderOptions.ProcessRenderMode} (tier {System.Windows.Media.RenderCapability.Tier >> 16})",
                $"private bytes    : {p.PrivateMemorySize64 / 1048576.0:N1} MB",
                $"working set      : {p.WorkingSet64 / 1048576.0:N1} MB",
                $"GC heap size     : {gc.HeapSizeBytes / 1048576.0:N1} MB",
                $"GC committed     : {gc.TotalCommittedBytes / 1048576.0:N1} MB",
                $"non-GC private   : {(p.PrivateMemorySize64 - gc.TotalCommittedBytes) / 1048576.0:N1} MB",
            });
            win.AllowClose = true;
            win.Close();
            Application.Current.Shutdown();
        };
        timer.Start();
    }
}
