using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TrayTodo;

/// <summary>
/// Frame cadence of a drag. With TRAYTODO_DRAGSTATS=1 each drag appends one line to
/// %TEMP%\traytodo-drag.txt: frames per second, mouse moves per second, the longest frame gap,
/// CPU split by thread (overlay, UI, the busiest other one: WPF's render thread), and what the
/// overlay's frames cost (compose, upload). Otherwise it only counts (no I/O, no allocation).
/// </summary>
sealed class DragStats
{
    static readonly bool EnvEnabled = Environment.GetEnvironmentVariable("TRAYTODO_DRAGSTATS") == "1";

    /// <summary>Measures (thread CPU, frame costs) even without the environment variable (the bench).</summary>
    public bool Enabled { get; init; } = EnvEnabled;

    readonly Stopwatch _clock = new();
    TimeSpan _cpuStart;
    long _privateStart;
    Dictionary<int, TimeSpan>? _threadsStart;
    int _uiThread;
    int _frames;
    double _maxGap;
    public int MouseMoves;

    // Written by the overlay thread (only when Enabled).
    public int OverlayThread;
    public long ComposeTicks, UploadTicks, GhostTicks, BusyTicks; // Stopwatch ticks
    public long UploadLines;
    public int Redraws, ScrolledFrames, ScrollPosts, GhostMoves, GhostChecked, GhostMisplaced;

    public void Start()
    {
        _frames = 0;
        _maxGap = 0;
        MouseMoves = 0;
        ComposeTicks = UploadTicks = GhostTicks = BusyTicks = UploadLines = 0;
        Redraws = ScrolledFrames = ScrollPosts = GhostMoves = GhostChecked = GhostMisplaced = 0;
        if (Enabled)
        {
            using var p = Process.GetCurrentProcess();
            _cpuStart = p.TotalProcessorTime;
            _privateStart = p.PrivateMemorySize64;
            _uiThread = GetCurrentThreadId();
            _threadsStart = ThreadTimes(p);
        }
        _clock.Restart();
    }

    public void Frame(double dt)
    {
        _frames++;
        if (dt > _maxGap) _maxGap = dt;
    }

    /// <summary>Ends the measurement; writes the line to the drag log when TRAYTODO_DRAGSTATS=1 and returns it when measuring.</summary>
    public string? Finish(string renderMode)
    {
        _clock.Stop();
        if (!Enabled || _clock.Elapsed.TotalSeconds < 0.3) return null;
        var s = _clock.Elapsed.TotalSeconds;
        using var p = Process.GetCurrentProcess();
        var cpuPct = (p.TotalProcessorTime - _cpuStart).TotalSeconds / s * 100; // % of one core
        var memDelta = (p.PrivateMemorySize64 - _privateStart) / 1048576.0;
        var line = $"{DateTime.Now:HH:mm:ss} {renderMode,-12} {s,5:N1}s  frames {_frames / s,5:N0}/s  " +
                   $"mouse moves {MouseMoves / s,5:N0}/s  longest gap {_maxGap * 1000,4:N0} ms  CPU {cpuPct,4:N0}% of a core  private {memDelta:+0.0;-0.0} MB" +
                   $"  |  {ThreadSplit(p, s)}  |  {FrameCosts()}";
        if (EnvEnabled)
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "traytodo-drag.txt"), line + Environment.NewLine); }
            catch (IOException) { }
        return line;
    }

    string FrameCosts()
    {
        var f = Math.Max(1, _frames);
        double Us(long ticks) => ticks * 1e6 / Stopwatch.Frequency / f;
        return $"overlay per frame: busy {Us(BusyTicks):N0} µs, compose {Us(ComposeTicks):N0} µs, upload {Us(UploadTicks):N0} µs, ghost move {Us(GhostTicks):N0} µs " +
               $"({Redraws * 100 / f}% of frames redrawn, {ScrolledFrames * 100 / f}% scrolled, {GhostMoves * 100 / f}% ghost moved, avg {UploadLines / f} lines uploaded); scroll syncs {ScrollPosts}" +
               (GhostMisplaced > 0 ? $"; GHOST NOT WHERE MOVED in {GhostMisplaced} of {GhostChecked} checks" : "");
    }

    /// <summary>CPU per thread over the drag, % of one core: overlay, UI, the busiest others, and the rest.</summary>
    string ThreadSplit(Process p, double seconds)
    {
        var end = ThreadTimes(p);
        var start = _threadsStart ?? new();
        var delta = end.Select(t => (Id: t.Key, Cpu: (t.Value - start.GetValueOrDefault(t.Key)).TotalSeconds / seconds * 100))
                       .OrderByDescending(t => t.Cpu).ToList();
        double Of(int id) => delta.FirstOrDefault(t => t.Id == id).Cpu;
        var sb = new StringBuilder($"threads: overlay {Of(Volatile.Read(ref OverlayThread)),4:N1}%  UI {Of(_uiThread),4:N1}%");
        var others = delta.Where(t => t.Id != OverlayThread && t.Id != _uiThread).ToList();
        foreach (var (id, cpu) in others.Take(2))
            sb.Append($"  {Describe(id)} {cpu,4:N1}%");
        sb.Append($"  rest {others.Skip(2).Sum(t => t.Cpu),4:N1}%");
        return sb.ToString();
    }

    static Dictionary<int, TimeSpan> ThreadTimes(Process p)
    {
        var map = new Dictionary<int, TimeSpan>();
        p.Refresh();
        foreach (ProcessThread t in p.Threads)
            try { map[t.Id] = t.TotalProcessorTime; }
            catch (Exception) { } // exited meanwhile
        return map;
    }

    /// <summary>A thread's name, or else the module it started in (WPF's render thread: wpfgfx).</summary>
    static string Describe(int id)
    {
        var h = OpenThread(0x0040 | 0x1000 /* THREAD_QUERY_INFORMATION | _LIMITED_ */, false, id);
        if (h == IntPtr.Zero) return $"thread {id}";
        try
        {
            if (GetThreadDescription(h, out var text) >= 0 && text != IntPtr.Zero)
            {
                var name = Marshal.PtrToStringUni(text);
                LocalFree(text);
                if (!string.IsNullOrEmpty(name)) return $"'{name}'";
            }
            if (NtQueryInformationThread(h, 9 /* ThreadQuerySetWin32StartAddress */, out var start, IntPtr.Size, IntPtr.Zero) == 0 &&
                GetModuleHandleEx(0x4 | 0x2 /* FROM_ADDRESS | UNCHANGED_REFCOUNT */, start, out var module))
            {
                var path = new StringBuilder(260);
                if (GetModuleFileName(module, path, path.Capacity) > 0)
                    return $"{Path.GetFileNameWithoutExtension(path.ToString())} {id}";
            }
            return $"thread {id}";
        }
        finally { CloseHandle(h); }
    }

    [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr thread, int infoClass, out IntPtr info, int size, IntPtr returned);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")] static extern bool GetModuleHandleEx(int flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", CharSet = CharSet.Unicode)] static extern int GetModuleFileName(IntPtr module, StringBuilder name, int size);
    [DllImport("kernel32.dll")] public static extern int GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(int access, bool inherit, int id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr h, out IntPtr description);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);
}
