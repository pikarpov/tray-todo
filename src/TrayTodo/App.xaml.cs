using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TrayTodo;

public partial class App : Application
{
    EventWaitHandle? _showSignal;
    TrayIcon? _tray;
    MainWindow? _win;
    TaskStore? _store;
    volatile bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Software rendering: for a 360x480 popup the CPU cost is negligible, and it avoids loading
        // the GPU driver into the process, which reserves ~85 MB of memory on its own (measured
        // with --mem-report: 114 MB private with GPU rendering vs 29 MB without).
        // Set TRAYTODO_RENDER=gpu to opt back into hardware rendering.
        if (!string.Equals(Environment.GetEnvironmentVariable("TRAYTODO_RENDER"), "gpu", StringComparison.OrdinalIgnoreCase))
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // WPF tags all text as en-US unless told otherwise, which also picks the spell-check
        // dictionary. Use the Windows display language instead. Must run before any element exists.
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag)));

        if (e.Args.Length == 2 && e.Args[0] == "--bench")
        {
            Bench.Run(e.Args[1]); // shuts down when done
            return;
        }

        if (e.Args.Length >= 2 && e.Args[0] == "--mem-report")
        {
            // Optional: [trimAfter [reportAfter]] seconds and "background"; see MemReport.
            var nums = e.Args.Skip(2).Select(a => int.TryParse(a, out var v) ? v : -1).Where(v => v >= 0).ToArray();
            MemReport.Run(e.Args[1], nums.Length > 0 ? nums[0] : 0, nums.Length > 1 ? nums[1] : 2,
                background: e.Args.Contains("background", StringComparer.OrdinalIgnoreCase)); // shuts down when done
            return;
        }

        if (e.Args.Length == 2 && e.Args[0] == "--spell-test")
        {
            SpellTest.Run(e.Args[1]); // shuts down when done
            return;
        }

        if (e.Args.Length == 2 && e.Args[0] == "--a11y-report")
        {
            A11yReport.Run(e.Args[1]); // shuts down when done
            return;
        }

        if (e.Args.Length == 2 && e.Args[0] == "--render-screenshot")
        {
            Screenshot.Render(e.Args[1]);
            Shutdown();
            return;
        }

        // Single instance: a second launch just asks the running one to open its popup.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TrayTodo.Show", out var createdNew);
        if (!createdNew)
        {
            Native.AllowSetForegroundWindow(-1);
            _showSignal.Set();
            Shutdown();
            return;
        }

        Theme.Apply();
        TextSize.Apply();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _store = new TaskStore();
        var rolled = _store.Load();

        _win = new MainWindow(_store);
        new WindowInteropHelper(_win).EnsureHandle(); // create the HWND now so the first open is instant

        _tray = new TrayIcon(
            open: () => ShowDeferred(history: false),
            toggle: Toggle,
            history: () => ShowDeferred(history: true),
            openFolder: OpenDataFolder,
            exit: ExitApp);

        _win.OpenCountChanged += n => _tray.SetOpenCount(n);
        _win.RefreshFooter();
        if (rolled) _win.MarkDirty();

        FirstRunSetup();
        Dispatcher.InvokeAsync(EnsureStartMenuShortcut, DispatcherPriority.ApplicationIdle);

        var listener = new Thread(() =>
        {
            while (_showSignal.WaitOne() && !_exiting)
                Dispatcher.InvokeAsync(() => ShowDeferred(history: false));
        }) { IsBackground = true, Name = "TrayTodo.ShowSignal" };
        listener.Start();

        SessionEnding += (_, _) => _win.SaveNow();

        if (!e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase))
            ShowDeferred(history: false);

        // Drop startup residue once things settle, if the popup isn't open by then.
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            if (_win is { IsVisible: false }) MemoryTrim.Run();
        };
        settle.Start();
    }

    // Fires for light/dark, accent, contrast theme and text size changes (WM_SETTINGCHANGE), possibly off the UI thread.
    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (TextSize.Apply()) _win?.FitToTextSize(); // the next open places it for the new size
            var wasLight = Theme.IsLight;
            if (!Theme.Apply()) return; // most preference changes are unrelated to colors
            if (_win != null) Native.ApplyFrameTheme(_win);
            if (Theme.IsLight != wasLight) _tray?.RefreshIcon();
        });

    void Toggle()
    {
        if (_win == null) return;
        if (_win.IsVisible) _win.HidePopup();
        // Clicking the tray icon while open first deactivates (hides) the popup, then delivers
        // the click — don't immediately reopen it.
        else if ((DateTime.UtcNow - _win.LastHiddenUtc).TotalMilliseconds < 400) { }
        else _win.ShowPopup();
    }

    void ShowDeferred(bool history) =>
        // Deferred so a closing tray menu can't steal activation and instantly hide the popup.
        Dispatcher.InvokeAsync(() =>
        {
            if (_win == null) return;
            if (!_win.IsVisible) _win.ShowPopup();
            if (history) _win.ShowHistory();
        }, DispatcherPriority.Background);

    static void FirstRunSetup()
    {
        Directory.CreateDirectory(TaskStore.DataDir);
        var marker = Path.Combine(TaskStore.DataDir, ".installed");
        if (!File.Exists(marker))
        {
            Autostart.Set(true);
            File.WriteAllText(marker, DateTime.Now.ToString("O"));
        }
        else
        {
            Autostart.RefreshPath();
        }
    }

    /// <summary>
    /// Start menu entry so the app shows up in Windows search; launching it while running just opens
    /// the popup. Written only when missing or pointing at another exe (the path it was written for
    /// is remembered next to the tasks file), so a normal start does no work here.
    /// </summary>
    static void EnsureStartMenuShortcut()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            var lnkPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Tray Todo.lnk");
            var stamp = Path.Combine(TaskStore.DataDir, ".shortcut");
            if (File.Exists(lnkPath) && File.Exists(stamp) &&
                string.Equals(File.ReadAllText(stamp), exe, StringComparison.OrdinalIgnoreCase))
                return;

            ShellLink.Save(lnkPath, exe, "Minimal to-do list in the system tray");
            Directory.CreateDirectory(TaskStore.DataDir);
            File.WriteAllText(stamp, exe);
        }
        catch { /* cosmetic; never block startup */ }
    }

    static void OpenDataFolder()
    {
        Directory.CreateDirectory(TaskStore.DataDir);
        var file = TaskStore.DefaultFilePath;
        var args = File.Exists(file) ? $"/select,\"{file}\"" : $"\"{TaskStore.DataDir}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
    }

    void ExitApp()
    {
        _exiting = true;
        if (_win != null)
        {
            _win.SaveNow();
            _win.AllowClose = true;
            _win.Close();
        }
        _tray?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _win?.SaveNow();
        _tray?.Dispose();
        base.OnExit(e);
    }
}
