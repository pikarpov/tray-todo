using System;
using System.Runtime;

namespace TrayTodo;

/// <summary>
/// Gives memory back to Windows while the app idles in the tray: a full compacting GC that returns
/// free heap to the OS, then an emptied working set. Pages come back on demand when the popup opens.
/// </summary>
static class MemoryTrim
{
    public static void Run()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        Native.SetProcessWorkingSetSizeEx(Native.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
    }
}
