using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;
using System;
using Microsoft.Win32;

namespace TrayTodo;

public partial class MainWindow : Window
{
    readonly TaskStore _store;
    readonly DispatcherTimer _saveTimer;
    readonly DispatcherTimer _dayTimer;
    readonly DispatcherTimer _trimTimer;
    bool _dirty, _hiding, _historyMode;
    (Native.RECT Work, Native.RECT Bounds)? _monitor;

    public DateTime LastHiddenUtc { get; private set; }
    public bool AllowClose { get; set; }
    public event Action<int>? OpenCountChanged;

    ObservableCollection<TaskItem> Items => _store.TodayItems;

    internal IReadOnlyList<TaskItem> TodayTasks => Items;

    public MainWindow(TaskStore store)
    {
        InitializeComponent();
        _store = store;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };
        // Wakes once, just after local midnight, instead of polling.
        _dayTimer = new DispatcherTimer();
        _dayTimer.Tick += (_, _) => DayTick();
        ArmDayTimer();
        // Clock changes and waking from sleep can skip past midnight: check, then re-arm.
        SystemEvents.TimeChanged += OnClockMoved;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // Memory goes back to Windows a while after the popup closes, not on every close, so a
        // quick reopen stays fast.
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer.Stop();
            if (!IsVisible) MemoryTrim.Run();
        };

        TaskList.ItemsSource = Items;
        foreach (var i in Items) i.PropertyChanged += Item_Changed;
        Items.CollectionChanged += Items_CollectionChanged;
        EnsureTrailingEmpty();
        _dirty = false;
        _saveTimer.Stop();

        SourceInitialized += (_, _) => Native.StylePopup(this);
        Deactivated += (_, _) =>
        {
            if (!Pinned) HidePopup(); // a pinned popup stays open, on top, while you work elsewhere
        };
        // Back to its corner for the new scale, unless moved by hand (while pinned) onto another monitor.
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => { if (!_moved) Reposition(); });

        _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _undoTimer.Tick += (_, _) => ClearUndo();
        FitToTextSize();

        WaitingList.ItemsSource = _store.WaitingItems;
        _store.WaitingItems.CollectionChanged += (_, _) => RefreshWaiting();
        RefreshWaiting();
        RepeatPanel.Saved += RepeatSaved;
        RepeatPanel.Stopped += RepeatStopped;
        RepeatPanel.Cancelled += CloseRepeat;
    }

    // ---------- show / hide ----------

    public void ShowPopup()
    {
        _trimTimer.Stop();
        // Cheap registry read; catches theme/accent changes even if the change notification was missed.
        if (Theme.Apply()) Native.ApplyFrameTheme(this);
        if (TextSize.Apply()) FitToTextSize();

        if (!_dirty && _store.ChangedOnDisk()) _store.Load(); // picked up a hand edit of tasks.md
        _store.Rollover();
        EnsureTrailingEmpty();
        SetWaitingOpen(false); // every visit starts with it closed, like history's days
        ShowToday();

        _monitor = Native.MonitorAtCursor();
        _moved = false; // a popup moved while pinned opens in its corner again
        Reposition();
        Show();
        Activate();
        Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
        FocusItem(Items[^1], 0);
    }

    public void HidePopup()
    {
        if (_hiding || !IsVisible) return;
        _hiding = true;
        try
        {
            EndDrag();       // a drag in progress still lands where it was dropped,
            DisposeOverlay(); // but without the glide
            _hintCache.Clear(); // drag-only images: don't keep them while idle
            ClearUndo();
            CloseRepeat();
            foreach (var item in Items) KeepRepeatingText(item);
            DragGhost.Trim();   // but one ghost shadow (~130 KB): the next grab is then as cheap as the last
            PruneEmpty();
            SaveNow();
            LastHiddenUtc = DateTime.UtcNow;
            Hide();
            ReleaseHistory();
            _trimTimer.Stop();
            _trimTimer.Start();
        }
        finally { _hiding = false; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose) { e.Cancel = true; HidePopup(); }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.TimeChanged -= OnClockMoved;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _dayTimer.Stop();
        _trimTimer.Stop();
        base.OnClosed(e);
    }

    internal const double PopupWidth = 360;  // DIPs, at 100% text size
    internal const double PopupHeight = 480; // DIPs, at 100% text size, when the screen has room

    /// <summary>The popup's height (DIPs) for <paramref name="availablePx"/> device pixels of room: <paramref name="max"/> if it fits, else all the room there is (but never uselessly small).</summary>
    internal static double FitHeight(int availablePx, double scale, double max = PopupHeight) =>
        Math.Clamp(Math.Floor(availablePx / scale), 200, max);

    /// <summary>Larger Windows text makes the popup larger too (by half as much), so tasks still fit.</summary>
    internal void FitToTextSize() => Width = Math.Round(PopupWidth * TextSize.PopupScale);

    /// <summary>Anchor to the corner next to the notification area, like the built-in flyouts.</summary>
    void Reposition()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var (work, bounds) = _monitor ?? Native.MonitorAtCursor();
        var dpi = VisualTreeHelper.GetDpi(this);
        var m = (int)Math.Round(12 * dpi.DpiScaleX);

        // On a short screen (small, or scaled up a lot) shrink to fit above the taskbar; the list scrolls.
        var height = FitHeight(work.Bottom - work.Top - 2 * m, dpi.DpiScaleY, Math.Round(PopupHeight * TextSize.PopupScale));
        if (Math.Abs(Height - height) > 0.5)
        {
            Height = height;
            UpdateLayout(); // resizes the window now, so its rect below is current
        }

        Native.GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;

        int x = work.Right - w - m, y = work.Bottom - h - m;   // taskbar at bottom (or right / auto-hide)
        if (work.Top > bounds.Top) y = work.Top + m;           // taskbar at top
        else if (work.Left > bounds.Left) x = work.Left + m;   // taskbar at left

        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    // ---------- views ----------

    internal void ShowToday()
    {
        _historyMode = false;
        TodayView.Visibility = Visibility.Visible;
        HistoryView.Visibility = Visibility.Collapsed;
        HistoryButton.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Collapsed;
        ReleaseHistory();
        TitleText.Text = "Today";
        SubText.Text = DateTime.Now.ToString("dddd, MMMM d");
        RefreshFooter();
        Dispatcher.InvokeAsync(UpdateMoreHints, DispatcherPriority.Loaded);
    }

    public void ShowHistory()
    {
        _historyMode = true;
        TodayView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Visible;
        HistoryButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        TitleText.Text = "History";
        SubText.Text = "Completed tasks by day";
        FooterText.Text = "Click a day to see its tasks";
        _openDays.Clear(); // every visit starts with the days collapsed
        RefreshHistory();
        if (HistoryScroll is { } scroll)
        {
            scroll.ScrollToTop();
            scroll.Focus();
        }
    }

    internal ScrollViewer? HistoryScroll
    {
        get
        {
            HistoryList.ApplyTemplate();
            return HistoryList.Template.FindName("HistoryScroll", HistoryList) as ScrollViewer;
        }
    }

    void RefreshHistory()
    {
        var today = _store.Today;
        var rows = new List<HistoryRow>();
        foreach (var (day, items) in _store.History())
        {
            var open = _openDays.Contains(day);
            rows.Add(new HistoryHeader(day, DayLabel(day, today), items.Count, open));
            if (open) foreach (var item in items) rows.Add(new HistoryEntry(day, item));
        }
        HistoryList.ItemsSource = rows;
        HistoryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.InvokeAsync(UpdateMoreHints, DispatcherPriority.Loaded);
    }

    // ---------- "more above / below" hints ----------

    ScrollViewer? ActiveScroller => _historyMode ? HistoryScroll : TodayView;

    void View_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Text boxes have scroll viewers of their own; only the list's matters.
        if (ReferenceEquals(e.OriginalSource, ActiveScroller)) UpdateMoreHints();
    }

    /// <summary>Shows the fade + arrow at each edge that has more content to scroll to.</summary>
    internal void UpdateMoreHints() => UpdateMoreHints(animate: IsVisible);

    /// <summary>The hints' end state at once, no animation.</summary>
    void SnapMoreHints() => UpdateMoreHints(animate: false);

    void UpdateMoreHints(bool animate)
    {
        var sv = ActiveScroller;
        SetHint(MoreAbove, sv != null && sv.VerticalOffset > 1, animate);
        SetHint(MoreBelow, sv != null && sv.VerticalOffset < sv.ScrollableHeight - 1, animate);
    }

    void SetHint(FrameworkElement hint, bool show, bool animate)
    {
        if (!animate) // offscreen (screenshots), or catching up after a drag: just the end state
        {
            hint.IsHitTestVisible = show;
            hint.BeginAnimation(OpacityProperty, null);
            hint.Opacity = show ? 1 : 0;
            return;
        }
        if (hint.IsHitTestVisible == show) return;
        hint.IsHitTestVisible = show;
        hint.BeginAnimation(OpacityProperty, new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(150)));
    }

    void MoreAbove_Click(object sender, RoutedEventArgs e) => ScrollPage(-1);

    void MoreBelow_Click(object sender, RoutedEventArgs e) => ScrollPage(+1);

    /// <summary>Smoothly scrolls about 80% of a screen up (-1) or down (+1).</summary>
    void ScrollPage(int direction)
    {
        if (ActiveScroller is not { } sv) return;
        var from = sv.VerticalOffset;
        var to = Math.Clamp(from + direction * sv.ViewportHeight * 0.8, 0, sv.ScrollableHeight);
        var start = DateTime.UtcNow;
        EventHandler? frame = null;
        frame = (_, _) =>
        {
            var t = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 220);
            sv.ScrollToVerticalOffset(from + (to - from) * (1 - Math.Pow(1 - t, 3))); // ease-out
            if (t >= 1) CompositionTarget.Rendering -= frame;
        };
        CompositionTarget.Rendering += frame;
    }

    readonly HashSet<DateOnly> _openDays = new(); // History days shown expanded

    void HistoryHeader_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is HistoryHeader header) ToggleDay(header.Day);
    }

    /// <summary>Shows or hides a History day's tasks, keeping the place in the list.</summary>
    internal void ToggleDay(DateOnly day)
    {
        if (!_openDays.Remove(day)) _openDays.Add(day);
        var offset = HistoryScroll?.VerticalOffset ?? 0;
        RefreshHistory();
        HistoryScroll?.ScrollToVerticalOffset(offset);
    }

    /// <summary>Drops the History rows so their UI can be collected while it isn't shown.</summary>
    void ReleaseHistory() => HistoryList.ItemsSource = null;

    static string DayLabel(DateOnly day, DateOnly today)
    {
        if (day == today.AddDays(-1)) return "Yesterday · " + day.ToString("ddd, MMM d");
        return day.Year == today.Year ? day.ToString("dddd, MMM d") : day.ToString("ddd, MMM d, yyyy");
    }

    public void RefreshFooter()
    {
        var open = Items.Count(i => !i.Done && !i.IsEmpty);
        var done = Items.Count(i => i.Done && !i.IsEmpty);
        if (!_historyMode)
            FooterText.Text = open + done == 0 ? "Nothing planned yet" : $"{open} to do · {done} done";
        OpenCountChanged?.Invoke(open);
    }

    // ---------- data plumbing ----------

    void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
            foreach (TaskItem i in e.NewItems)
            {
                i.PropertyChanged -= Item_Changed;
                i.PropertyChanged += Item_Changed;
            }
        MarkDirty();
    }

    void Item_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskItem.Text)) EnsureTrailingEmpty();
        if (e.PropertyName is nameof(TaskItem.Text) or nameof(TaskItem.Done) or nameof(TaskItem.Repeat)) MarkDirty();
    }

    public void MarkDirty()
    {
        _dirty = true;
        _saveTimer.Stop();
        _saveTimer.Start();
        RefreshFooter();
    }

    public void SaveNow()
    {
        _saveTimer.Stop();
        if (!_dirty) return;
        try
        {
            _store.Save();
            _dirty = false;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _saveTimer.Start(); // file busy (sync client, editor) — retry shortly
        }
    }

    void DayTick()
    {
        ArmDayTimer();
        if (IsVisible) return; // don't reshuffle the list under the cursor; ShowPopup rolls over too
        if (_store.Rollover())
        {
            EnsureTrailingEmpty();
            SaveNow();
        }
    }

    void ArmDayTimer()
    {
        _dayTimer.Stop();
        var now = DateTime.Now;
        _dayTimer.Interval = now.Date.AddDays(1) - now + TimeSpan.FromSeconds(2);
        _dayTimer.Start();
    }

    // SystemEvents fire on their own thread.
    void OnClockMoved(object? sender, EventArgs e) => Dispatcher.InvokeAsync(DayTick);

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Dispatcher.InvokeAsync(DayTick);
    }

    /// <summary>
    /// Keeps exactly one blank "Add a task" line at the bottom, always — including while the task
    /// above it is being typed.
    /// </summary>
    void EnsureTrailingEmpty()
    {
        if (Items.Count == 0 || !Items[^1].IsEmpty) Items.Add(new TaskItem());

        // Clearing the text of the task just above the blank line would leave two blanks stacked
        // at the bottom. Collapse them, keeping the one being edited.
        while (Items.Count >= 2 && Items[^1].IsEmpty && Items[^2].IsEmpty)
        {
            var focused = (Keyboard.FocusedElement as FrameworkElement)?.DataContext;
            Items.RemoveAt(ReferenceEquals(focused, Items[^1]) ? Items.Count - 2 : Items.Count - 1);
        }
    }

    /// <summary>Insert position for a task that should land at the end, above a blank last line if any.</summary>
    int EndInsertIndex() => Items.Count > 0 && Items[^1].IsEmpty ? Items.Count - 1 : Items.Count;

    void PruneEmpty()
    {
        for (var i = Items.Count - 2; i >= 0; i--)
            if (Items[i].IsEmpty && !Items[i].Repeats) Items.RemoveAt(i);
        EnsureTrailingEmpty();
    }

    // ---------- focus helpers ----------

    /// <param name="caret">Caret index; negative means end of text.</param>
    void FocusItem(TaskItem item, int caret)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not DependencyObject container) return;
            if (FindChild<TextBox>(container) is not { } tb) return;
            tb.Focus();
            tb.CaretIndex = caret < 0 ? tb.Text.Length : Math.Min(caret, tb.Text.Length);
            tb.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    internal static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    static bool OnFirstLine(TextBox tb)
    {
        try { return tb.GetLineIndexFromCharacterIndex(tb.CaretIndex) <= 0; }
        catch (ArgumentOutOfRangeException) { return true; }
    }

    static bool OnLastLine(TextBox tb)
    {
        try { return tb.LineCount <= 0 || tb.GetLineIndexFromCharacterIndex(tb.CaretIndex) >= tb.LineCount - 1; }
        catch (ArgumentOutOfRangeException) { return true; }
    }

    // ---------- input ----------

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (RepeatPanel.IsVisible) CloseRepeat();
            else HidePopup();
        }
        // While "Deleted … Undo" shows, Ctrl+Z brings the task back (rather than undoing typing).
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && _deleted.Count > 0 && !_historyMode)
        {
            e.Handled = true;
            Undo();
        }
        else if (e.Key is Key.LeftCtrl or Key.RightCtrl) RefreshLinkHover();
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) RefreshLinkHover();
    }

    void Task_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: TaskItem item } tb) return;
        var idx = Items.IndexOf(item);
        if (idx < 0) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        switch (key)
        {
            case Key.Enter when ctrl:
                e.Handled = true;
                if (!item.IsEmpty) item.Done = !item.Done;
                break;

            case Key.R when ctrl:
                e.Handled = true;
                if (!item.IsEmpty) OpenRepeat(item);
                break;

            case Key.Enter:
            {
                e.Handled = true;
                if (item.IsEmpty) break;
                var caret = tb.CaretIndex;
                var text = tb.Text;
                if (caret == 0)
                {
                    // Like an editor: open a blank line above, keep the cursor with this text.
                    Items.Insert(idx, new TaskItem());
                    FocusItem(item, 0);
                    break;
                }
                var head = text[..caret].TrimEnd();
                var tail = text[caret..].Trim();
                if (tail.Length == 0)
                {
                    if (idx + 1 < Items.Count && Items[idx + 1].IsEmpty) FocusItem(Items[idx + 1], -1);
                    else
                    {
                        var blank = new TaskItem();
                        Items.Insert(idx + 1, blank);
                        FocusItem(blank, 0);
                    }
                }
                else
                {
                    item.Text = head;
                    var split = new TaskItem { Text = tail };
                    Items.Insert(idx + 1, split);
                    FocusItem(split, 0);
                }
                break;
            }

            case Key.Back when tb.SelectionLength == 0 && tb.CaretIndex == 0:
                if (tb.Text.Length == 0 && idx > 0 && !item.Repeats) // a repeating task stays until it stops repeating
                {
                    e.Handled = true;
                    var prev = Items[idx - 1];
                    RemoveTask(item);
                    EnsureTrailingEmpty();
                    FocusItem(prev, -1);
                }
                else if (idx > 0 && Items[idx - 1].IsEmpty)
                {
                    e.Handled = true;
                    Items.RemoveAt(idx - 1);
                    FocusItem(item, 0);
                }
                break;

            case Key.Delete when tb.SelectionLength == 0 && tb.CaretIndex == tb.Text.Length:
                if (tb.Text.Length == 0 && idx < Items.Count - 1 && !item.Repeats)
                {
                    e.Handled = true;
                    var next = Items[idx + 1];
                    RemoveTask(item);
                    FocusItem(next, 0);
                }
                break;

            case Key.Up when alt:
                e.Handled = true;
                if (!item.IsEmpty && idx > 0)
                {
                    Items.Move(idx, idx - 1);
                    FocusItem(item, tb.CaretIndex);
                }
                break;

            case Key.Down when alt:
                e.Handled = true;
                if (!item.IsEmpty && idx < Items.Count - 1 && !Items[idx + 1].IsEmpty)
                {
                    Items.Move(idx, idx + 1);
                    FocusItem(item, tb.CaretIndex);
                }
                break;

            case Key.Up:
                if (idx > 0 && OnFirstLine(tb))
                {
                    e.Handled = true;
                    FocusItem(Items[idx - 1], -1);
                }
                break;

            case Key.Down:
                if (idx < Items.Count - 1 && OnLastLine(tb))
                {
                    e.Handled = true;
                    FocusItem(Items[idx + 1], -1);
                }
                break;
        }
    }


        /// <summary>
    /// Right-click menu: suggestions for the misspelled word under the cursor and "Ignore all", then
    /// Repeat (and Stop repeating). Replaces WPF's internal editor menu, which ignores app styles.
    /// </summary>
    void Task_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not TextBox tb || tb.ContextMenu is not { } menu) return;
        menu.Items.Clear();
        menu.PlacementTarget = tb;

        // Mouse: the word under the pointer. Keyboard (Shift+F10 / menu key): the caret.
        var index = e.CursorLeft >= 0
            ? tb.GetCharacterIndexFromPoint(new Point(e.CursorLeft, e.CursorTop), snapToText: true)
            : tb.CaretIndex;
        if (index < 0) index = tb.CaretIndex;

        if (tb.GetSpellingError(index) is { } error)
        {
            var any = false;
            foreach (var suggestion in error.Suggestions.Take(5))
            {
                menu.Items.Add(new MenuItem
                {
                    Header = suggestion,
                    FontWeight = FontWeights.SemiBold,
                    Command = EditingCommands.CorrectSpellingError,
                    CommandParameter = suggestion,
                    CommandTarget = tb,
                });
                any = true;
            }
            if (!any) menu.Items.Add(new MenuItem { Header = "No suggestions", IsEnabled = false });
            var start = tb.GetSpellingErrorStart(index);
            var word = start >= 0 ? tb.Text.Substring(start, tb.GetSpellingErrorLength(index)) : "";
            var lang = tb.Language.IetfLanguageTag;

            menu.Items.Add(new Separator());
            var add = new MenuItem { Header = "Add to dictionary", ToolTip = $"Adds \u201c{word}\u201d to your Windows dictionary ({lang})" };
            add.Click += (_, _) =>
            {
                WindowsDictionary.Add(word, lang);
                error.IgnoreAll(); // immediate effect even if the Windows call failed
                RecheckSpelling();
            };
            menu.Items.Add(add);
            menu.Items.Add(new MenuItem { Header = "Ignore all", Command = EditingCommands.IgnoreSpellingError, CommandTarget = tb });
        }

        // Then how the task repeats (not for the blank "Add a task" line).
        if (tb.DataContext is TaskItem { IsEmpty: false } item)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            var repeat = new MenuItem { Header = item.Repeats ? "Change repeat\u2026" : "Repeat\u2026", InputGestureText = "Ctrl+R" };
            repeat.Click += (_, _) => OpenRepeat(item);
            menu.Items.Add(repeat);
            if (item.Repeats)
            {
                var stop = new MenuItem { Header = "Stop repeating", ToolTip = "Makes it a one-off task again, which can then be deleted" };
                stop.Click += (_, _) => StopRepeating(item);
                menu.Items.Add(stop);
            }
        }
        if (menu.Items.Count == 0) e.Handled = true; // nothing to offer here: no menu
    }

        /// <summary>Re-runs spell check on every task so a newly added dictionary word clears everywhere.</summary>
    void RecheckSpelling()
    {
        foreach (var item in Items)
        {
            if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not DependencyObject c) continue;
            if (FindChild<TextBox>(c) is not { } box) continue;
            SpellCheck.SetIsEnabled(box, false);
            SpellCheck.SetIsEnabled(box, true);
        }
    }

    internal DependencyObject? TaskListContainer(TaskItem item) => TaskList.ItemContainerGenerator.ContainerFromItem(item);

    // ---------- drag to reorder ----------
    //
    // Like dragging in File Explorer: the row lifts out as a floating snapshot that follows the
    // pointer, an empty slot marks where it will land, the other rows slide out of the way, and on
    // release the snapshot glides into the slot.
    //
    // While dragging, everything that moves is drawn by DragOverlay, outside WPF, once per display
    // refresh: WPF's own frame pacing is too uneven for rows sliding at 120 Hz. The list itself is
    // not touched until release, when the move happens once, underneath the overlay.

    TaskItem? _dragItem;
    DragOverlay? _overlay;

    void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem { IsEmpty: false } item) return;
        if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement row) return;
        e.Handled = true;
        StartDrag(item, row, null, _dragStats);
        Mouse.OverrideCursor = HandCursors.Closed;
        // Capture on the list, not the grip: the grip's row is regenerated by the move on drop.
        Mouse.Capture(TaskList, CaptureMode.SubTree);
    }

    /// <summary>
    /// Lifts <paramref name="row"/> and starts the overlay. <paramref name="cursorY"/> scripts the
    /// pointer (screen y, device px) instead of the real one (the bench, which also skips the mouse capture).
    /// </summary>
    internal void StartDrag(TaskItem item, FrameworkElement row, Func<int>? cursorY, DragStats stats)
    {
        DisposeOverlay(); // a previous drop may still be settling

        var scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        int Px(double dip) => (int)Math.Round(dip * scale);
        var ghostImage = MakeGhost(row);

        _dragItem = item;
        var setup = LiftForDrag(item, row);

        // Screen geometry, in device pixels.
        var view = TodayView.PointToScreen(new Point(0, 0));
        var rowScreen = row.PointToScreen(new Point(0, 0));
        Native.POINT cursor;
        if (cursorY != null) cursor = new Native.POINT { Y = cursorY() };
        else Native.GetCursorPos(out cursor);
        var pad = Px(DragGhost.Pad);
        var ghost = new DragOverlay.Ghost
        {
            Pixels = ghostImage.Pixels, Width = ghostImage.Width, Height = ghostImage.Height,
            X = (int)Math.Round(rowScreen.X) - pad, Y = (int)Math.Round(rowScreen.Y) - pad,
            Pad = pad, Grab = cursor.Y - (int)Math.Round(rowScreen.Y),
        };

        _activeStats = stats;
        stats.Start();
        _overlay = new DragOverlay(setup, (int)Math.Round(view.X), (int)Math.Round(view.Y), scale, ghost,
            onScroll: px =>
            {
                TodayView.ScrollToVerticalOffset(px / scale);
                PrefetchAround(px);
            }, stats, cursorY);
        var startScroll = (int)Math.Round(setup.Scroll);
        Dispatcher.InvokeAsync(() => PrefetchAround(startScroll), DispatcherPriority.Background);

        // Rows under the moving pointer must not take on a hover look: strips rendered later in the
        // drag would show it. The list still gets the mouse through capture.
        SetRowsHitTestable(false);
    }

    DragStats _activeStats = new();

    /// <summary>
    /// Empties <paramref name="item"/>'s slot and captures the list for <see cref="DragListRenderer"/>:
    /// a snapshot of all of it, and where each row sits (device px, content coordinates).
    /// </summary>
    internal DragListRenderer.Setup LiftForDrag(TaskItem item, FrameworkElement row)
    {
        var content = (FrameworkElement)TodayView.Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var scale = dpi.DpiScaleY;
        int Px(double dip) => (int)Math.Round(dip * scale);
        item.IsDragging = true; // after the ghost snapshot (if any): this empties the row's slot
        content.UpdateLayout();

        // Where each row sits (content coordinates); the moving ones also in device px.
        var from = Items.IndexOf(item);
        List<int> index = new(), top = new(), height = new();
        List<(Visual, Rect)> rows = new();
        for (var i = 0; i < Items.Count; i++)
        {
            if (i == from) continue; // its slot stays empty
            if (TaskList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c) continue;
            var at = c.TranslatePoint(new Point(0, 0), content);
            rows.Add((c, new Rect(at, new Size(c.ActualWidth, c.ActualHeight))));
            if (i == Items.Count - 1 && Items[i].IsEmpty) continue; // "Add a task" stays last
            index.Add(i);
            top.Add(Px(at.Y));
            height.Add(Px(at.Y + c.ActualHeight) - Px(at.Y));
        }
        var dragAt = row.TranslatePoint(new Point(0, 0), content).Y;

        var bg = TryFindResource("Bg") as SolidColorBrush ?? Brushes.Black;
        _snapshot = new DragSnapshot(rows, bg, dpi, content.ActualWidth, content.ActualHeight);
        var scroll = Px(TodayView.VerticalOffset);
        var view = Math.Min(_snapshot.Tiles.Height, Px(TodayView.ViewportHeight));
        _snapshot.Ensure(scroll, scroll + view); // what shows right away; the rest on demand

        var (above, aboveHeight) = HintPixels(MoreAbove, _snapshot.Tiles.Width);
        var (below, belowHeight) = HintPixels(MoreBelow, _snapshot.Tiles.Width);
        return new DragListRenderer.Setup
        {
            Content = _snapshot.Tiles, Width = _snapshot.Tiles.Width, ContentHeight = _snapshot.Tiles.Height, ViewHeight = view,
            Background = unchecked((int)0xFF000000) | (bg.Color.R << 16) | (bg.Color.G << 8) | bg.Color.B,
            Index = index.ToArray(), Top = top.ToArray(), Height = height.ToArray(),
            From = from, DragTop = Px(dragAt), DragHeight = Px(dragAt + row.ActualHeight) - Px(dragAt),
            Scroll = scroll,
            HintAbove = above, HintAboveHeight = aboveHeight, HintAboveAlpha = MoreAbove.Opacity,
            HintBelow = below, HintBelowHeight = belowHeight, HintBelowAlpha = MoreBelow.Opacity,
        };
    }

    DragSnapshot? _snapshot;

    /// <summary>Drops a snapshot taken by <see cref="LiftForDrag"/> outside a real drag (diagnostics).</summary>
    internal void ReleaseLift() => _snapshot = null;

    internal DragSnapshot? CurrentDragSnapshot => _snapshot;

    /// <summary>Keeps the list rendered a screen beyond the view each way, as the drag scrolls it.</summary>
    internal void PrefetchAround(int scrollPx)
    {
        if (_snapshot == null) return;
        var view = (int)Math.Round(TodayView.ViewportHeight * VisualTreeHelper.GetDpi(this).DpiScaleY);
        _snapshot.Ensure(scrollPx - view, scrollPx + 2 * view);
    }

    void TaskList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_overlay == null || _dragItem == null) return;
        e.Handled = true; // scroll what's shown (the overlay), not the hidden list
        DragWheel(e.Delta);
    }

    internal void DragWheel(int delta) =>
        _overlay?.ScrollBy(-delta / 120.0 * 48 * VisualTreeHelper.GetDpi(this).DpiScaleY); // like a ScrollViewer notch

    /// <summary>Builds the drag cursors the first time a handle is hovered, not at startup.</summary>
    void Grip_MouseEnter(object sender, MouseEventArgs e) =>
        HandCursors.Ensure(VisualTreeHelper.GetDpi(this).DpiScaleX);

    /// <summary>
    /// A lifted snapshot of the row (without its delete button) with its shadow baked in, in device
    /// pixels, premultiplied BGRA. Includes <see cref="DragGhost.Pad"/> on every side for the shadow.
    /// </summary>
    static DragGhost.Image MakeGhost(FrameworkElement row)
    {
        var del = (row as ContentPresenter)?.ContentTemplate?.FindName("del", (ContentPresenter)row) as UIElement;
        del?.SetCurrentValue(VisibilityProperty, Visibility.Hidden);
        row.UpdateLayout();
        var snapshot = DragGhost.Snapshot(row);
        del?.InvalidateProperty(VisibilityProperty); // let the hover trigger own it again
        return DragGhost.Bake(snapshot, row.ActualWidth, row.ActualHeight, VisualTreeHelper.GetDpi(row));
    }

    readonly Dictionary<FrameworkElement, (bool Light, int Width, int Height, int[] Pixels)> _hintCache = new();

    /// <summary>An edge hint ("more above/below") at full opacity, cropped to the list width; null if it has no size. Cached: it only changes with the theme and size.</summary>
    (int[]? Pixels, int Height) HintPixels(FrameworkElement hint, int width)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var height = (int)Math.Ceiling(hint.ActualHeight * dpi.DpiScaleY);
        if (height <= 0 || width <= 0) return (null, 0);
        if (_hintCache.TryGetValue(hint, out var c) && c.Light == Theme.IsLight && c.Width == width && c.Height == height)
            return (c.Pixels, height);

        var bmp = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // The parts one by one, so the hint's current (animated) opacity doesn't apply.
            foreach (var part in LogicalTreeHelper.GetChildren(hint).OfType<FrameworkElement>())
            {
                var at = part.TranslatePoint(new Point(0, 0), hint);
                var area = new Rect(at, new Size(part.ActualWidth, part.ActualHeight));
                if (area.IsEmpty || area.Width <= 0 || area.Height <= 0) continue;
                dc.DrawRectangle(DragSnapshot.Brush(part, area.Size), null, area);
            }
        }
        bmp.Render(dv);
        var pixels = Pixels(bmp);
        _hintCache[hint] = (Theme.IsLight, width, height, pixels); // one per hint: the current theme and size
        return (pixels, height);
    }

    static int[] Pixels(BitmapSource bmp)
    {
        var pixels = new int[bmp.PixelWidth * bmp.PixelHeight];
        bmp.CopyPixels(pixels, bmp.PixelWidth * 4, 0);
        return pixels;
    }

    readonly DragStats _dragStats = new();

    void TaskList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem != null) _activeStats.MouseMoves++;
    }

    void TaskList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragItem == null) return;
        e.Handled = true;
        TaskList.ReleaseMouseCapture(); // ends the drag via LostMouseCapture
    }

    void TaskList_LostMouseCapture(object sender, MouseEventArgs e) => EndDrag();

    /// <summary>
    /// Applies the drop under the overlay (one real move, scrolled to where the overlay was), then
    /// lets the ghost glide into the slot; the overlay goes away once everything has settled, by
    /// which time WPF underneath shows exactly the same picture.
    /// </summary>
    internal string? EndDrag()
    {
        if (_dragItem == null) return null;
        var item = _dragItem;
        _dragItem = null;
        Mouse.OverrideCursor = null;
        var stats = _activeStats.Finish(RenderOptions.ProcessRenderMode.ToString());
        var overlay = _overlay;
        var glide = overlay != null && IsVisible;
        var (target, scrollPx) = overlay?.Drop(glide ? () => DisposeOverlay(overlay) : null)
                                 ?? (Items.IndexOf(item), -1);

        // Never past the blank "Add a task" line, whatever the list did meanwhile.
        var from = Items.IndexOf(item);
        var last = Items.Count - 1 - (Items[^1].IsEmpty && !ReferenceEquals(Items[^1], item) ? 1 : 0);
        target = Math.Clamp(target, 0, Math.Max(0, last));
        if (from >= 0 && target != from) Items.Move(from, target);
        item.IsDragging = false;
        SetRowsHitTestable(true);
        if (scrollPx >= 0) TodayView.ScrollToVerticalOffset(scrollPx / VisualTreeHelper.GetDpi(this).DpiScaleY);
        TodayView.UpdateLayout();
        // The overlay's fades are already where they belong; the list's own (animated, and started
        // late) must be too by the time the overlay goes.
        SnapMoreHints();

        if (!glide) DisposeOverlay();
        return stats;
    }

    void SetRowsHitTestable(bool on)
    {
        for (var i = 0; i < Items.Count; i++)
            if (TaskList.ItemContainerGenerator.ContainerFromIndex(i) is UIElement c)
            {
                if (on) c.ClearValue(IsHitTestVisibleProperty);
                else c.IsHitTestVisible = false;
            }
    }

    /// <summary>Removes the drag overlay (all of it, or only if it is still <paramref name="which"/>).</summary>
    void DisposeOverlay(DragOverlay? which = null)
    {
        if (_overlay == null || (which != null && !ReferenceEquals(_overlay, which))) return;
        _overlay.Dispose();
        _overlay = null;
        _snapshot = null;
    }

    void Blank_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        EnsureTrailingEmpty(); // clicking below the list starts a new task
        FocusItem(Items[^1], 0);
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem item) return;
        RemoveTask(item);
        EnsureTrailingEmpty();
    }

    // ---------- undo delete ----------
    //
    // Deleting a task (its x, or clearing its text and removing the line) shows "Deleted ... Undo"
    // in the footer for a few seconds; Undo or Ctrl+Z puts it back where it was. Several deletes in a
    // row come back one by one. Gone once the bar goes or the popup closes.

    readonly Stack<(TaskItem Item, int Index, string Text)> _deleted = new();
    readonly DispatcherTimer _undoTimer;
    (TaskItem? Item, string Text) _editStart; // the focused task and its text when focus arrived

    void Task_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TaskItem item }) _editStart = (item, item.Text);
    }

    /// <summary>Removes a task, offering Undo if it had text (or had text when you started editing it and cleared it).</summary>
    internal void RemoveTask(TaskItem item)
    {
        var index = Items.IndexOf(item);
        if (index < 0 || item.Repeats) return; // a repeating task has to stop repeating first
        var text = !item.IsEmpty ? item.Text
                 : ReferenceEquals(_editStart.Item, item) ? _editStart.Text : "";
        Items.RemoveAt(index);
        if (string.IsNullOrWhiteSpace(text)) return;
        _deleted.Push((item, index, text));
        ShowUndo();
    }

    void ShowUndo()
    {
        var (_, _, text) = _deleted.Peek();
        UndoText.Text = $"Deleted \u201c{text.Trim()}\u201d";
        FooterText.Visibility = Visibility.Hidden;
        UndoBar.Visibility = Visibility.Visible;
        _undoTimer.Stop();
        _undoTimer.Start();
        // Screen readers announce the change (the text is a polite live region).
        UIElementAutomationPeer.FromElement(UndoText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void ClearUndo()
    {
        _undoTimer.Stop();
        _deleted.Clear();
        UndoBar.Visibility = Visibility.Collapsed;
        FooterText.Visibility = Visibility.Visible;
    }

    void Undo_Click(object sender, RoutedEventArgs e) => Undo();

    /// <summary>Puts the last deleted task back where it was and focuses it.</summary>
    internal void Undo()
    {
        if (_deleted.Count == 0) return;
        var (item, index, text) = _deleted.Pop();
        item.Text = text;
        Items.Insert(Math.Min(index, EndInsertIndex()), item);
        EnsureTrailingEmpty();
        FocusItem(item, -1);
        if (_deleted.Count > 0) ShowUndo(); else ClearUndo();
    }

    // ---------- repeating tasks ----------
    //
    // Ctrl+R, the right-click menu, or a repeating task's repeat button (where the x would be) opens
    // the editor over the popup. A repeating task can't be deleted, or emptied: Stop repeating first.

    TaskItem? _repeatItem; // the task the editor is open for
    readonly List<UIElement> _coveredByRepeat = new();

    internal void OpenRepeat(TaskItem item)
    {
        KeepRepeatingText(item);
        if (item.IsEmpty) return;
        _repeatItem = item;
        RepeatPanel.Open(item.Text.Trim(), item.Repeat, _store.Today);
        RepeatPanel.Visibility = Visibility.Visible;
        // What's underneath is covered: hide it from Tab and screen readers too.
        _coveredByRepeat.Clear();
        foreach (UIElement child in ((Grid)Content).Children)
            if (child != RepeatPanel && child.Visibility == Visibility.Visible)
            {
                child.Visibility = Visibility.Hidden;
                _coveredByRepeat.Add(child);
            }
        RepeatPanel.FocusFirst();
    }

    void CloseRepeat()
    {
        if (!RepeatPanel.IsVisible && _repeatItem == null) return;
        RepeatPanel.Visibility = Visibility.Collapsed;
        foreach (var child in _coveredByRepeat) child.Visibility = Visibility.Visible;
        _coveredByRepeat.Clear();
        var item = _repeatItem;
        _repeatItem = null;
        if (item != null && Items.Contains(item) && IsVisible) FocusItem(item, -1);
    }

    void RepeatSaved(Repeat repeat)
    {
        if (_repeatItem is { } item)
        {
            item.Repeat = repeat;
            // Waiting for another day, now due today: back on today's list.
            if (_store.WaitingItems.Remove(item))
            {
                if (repeat.DueOn(_store.Today)) Items.Insert(0, item);
                else _store.WaitingItems.Add(item);
            }
            MarkDirty();
        }
        CloseRepeat();
    }

    void RepeatStopped()
    {
        if (_repeatItem is { } item) StopRepeating(item);
        CloseRepeat();
    }

    /// <summary>Makes it a one-off task again (on today's list, so it can then be deleted).</summary>
    void StopRepeating(TaskItem item)
    {
        item.Repeat = null;
        if (_store.WaitingItems.Remove(item))
        {
            Items.Insert(EndInsertIndex(), item);
            EnsureTrailingEmpty();
        }
        MarkDirty();
    }

    void RepeatButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TaskItem item) OpenRepeat(item);
    }

    void Task_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TaskItem item }) KeepRepeatingText(item);
    }

    /// <summary>Emptying a repeating task's text doesn't delete it: the text comes back when you leave it.</summary>
    void KeepRepeatingText(TaskItem item)
    {
        if (item.Repeats && item.IsEmpty && ReferenceEquals(_editStart.Item, item) && !string.IsNullOrWhiteSpace(_editStart.Text))
            item.Text = _editStart.Text;
    }

    bool _waitingOpen;

    void RefreshWaiting()
    {
        var n = _store.WaitingItems.Count;
        WaitingPanel.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        WaitingHeader.Tag = n.ToString(CultureInfo.CurrentCulture);
        AutomationProperties.SetName(WaitingHeader, $"Repeating, not today, {n}, {(_waitingOpen ? "expanded" : "collapsed")}");
    }

    internal void SetWaitingOpen(bool open)
    {
        _waitingOpen = open;
        WaitingList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        WaitingHeader.Content = open ? "\uE70D" : "\uE76C";
        RefreshWaiting();
        Dispatcher.InvokeAsync(UpdateMoreHints, DispatcherPriority.Loaded);
    }

    void WaitingHeader_Click(object sender, RoutedEventArgs e) => SetWaitingOpen(!_waitingOpen);

    void WaitingItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TaskItem item) OpenRepeat(item);
    }

    internal IReadOnlyList<TaskItem> WaitingTasks => _store.WaitingItems;

    // ---------- links ----------
    //
    // Ctrl+click on a web address in a task opens it in the browser; a plain click still edits.
    // Hovering one with Ctrl held shows the hand cursor; hovering one at all shows how to open it.

    TextBox? _linkBox; // the task the pointer is over, if its text has a link

    void Task_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || sender is not TextBox tb) return;
        if (LinkAt(tb, e.GetPosition(tb)) is not { } link) return;
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(link) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    void Task_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not TextBox tb) return;
        if (!Links.MayContain(tb.Text)) { if (_linkBox == tb) Task_MouseLeave(tb, e); return; }
        _linkBox = tb;
        UpdateLinkHover(tb, e.GetPosition(tb));
    }

    void Task_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not TextBox tb) return;
        tb.ClearValue(CursorProperty);
        tb.ClearValue(ToolTipProperty);
        if (_linkBox == tb) _linkBox = null;
    }

    void RefreshLinkHover()
    {
        if (_linkBox is { IsMouseOver: true } tb) UpdateLinkHover(tb, Mouse.GetPosition(tb));
    }

    void UpdateLinkHover(TextBox tb, Point at)
    {
        var over = LinkAt(tb, at) != null;
        if (over && Keyboard.Modifiers == ModifierKeys.Control) tb.Cursor = Cursors.Hand;
        else tb.ClearValue(CursorProperty);
        if (over) { if (tb.ToolTip == null) tb.ToolTip = "Ctrl+click to open link"; }
        else tb.ClearValue(ToolTipProperty);
    }

    static string? LinkAt(TextBox tb, Point at)
    {
        if (!Links.MayContain(tb.Text)) return null;
        return Links.At(tb.Text, tb.GetCharacterIndexFromPoint(at, snapToText: false));
    }

    // ---------- pin ----------

    /// <summary>Stays open (and on top) when clicking elsewhere; Esc or the tray icon still close it. Until unpinned or the app restarts.</summary>
    internal bool Pinned { get; private set; }

    void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!Pinned);

    internal void SetPinned(bool pinned)
    {
        Pinned = pinned;
        PinButton.ToolTip = pinned ? "Unpin (close when clicking elsewhere). While pinned, drag the title to move it." : "Keep open on top";
        AutomationProperties.SetName(PinButton, pinned ? "Unpin" : "Keep open on top");
        if (pinned) PinButton.SetResourceReference(ForegroundProperty, "Accent");
        else PinButton.ClearValue(ForegroundProperty);
        if (!pinned && _moved && IsVisible)
        {
            _moved = false; // back to its corner
            Reposition();
        }
    }

    bool _moved; // dragged away from its corner while pinned

    /// <summary>While pinned, the header moves the popup (anywhere, any monitor). Unpinning or reopening puts it back in its corner.</summary>
    void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!Pinned || e.ButtonState != MouseButtonState.Pressed) return;
        e.Handled = true;
        _moved = true;
        DragMove(); // returns when the button is released
    }

    void History_Click(object sender, RoutedEventArgs e)
    {
        PruneEmpty();
        ShowHistory();
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        ShowToday();
        FocusItem(Items[^1], 0);
    }

    /// <summary>Unchecking a finished task in history brings it back to today as open.</summary>
    void HistoryCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: HistoryEntry entry }) return;
        _store.RemoveFromHistory(entry.Day, entry.Item);
        entry.Item.Done = false;
        Items.Insert(EndInsertIndex(), entry.Item);
        var offset = HistoryScroll?.VerticalOffset ?? 0;
        RefreshHistory();
        HistoryScroll?.ScrollToVerticalOffset(offset); // keep the place in a long history
    }
}
