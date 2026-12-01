using System.Collections.Generic;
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
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Reposition);
    }

    // ---------- show / hide ----------

    public void ShowPopup()
    {
        _trimTimer.Stop();
        // Cheap registry read; catches theme/accent changes even if the change notification was missed.
        if (Theme.Apply()) Native.ApplyFrameTheme(this);

        if (!_dirty && _store.ChangedOnDisk()) _store.Load(); // picked up a hand edit of tasks.md
        _store.Rollover();
        EnsureTrailingEmpty();
        ShowToday();

        _monitor = Native.MonitorAtCursor();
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

    /// <summary>Anchor to the corner next to the notification area, like the built-in flyouts.</summary>
    void Reposition()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var (work, bounds) = _monitor ?? Native.MonitorAtCursor();
        Native.GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var m = (int)Math.Round(12 * VisualTreeHelper.GetDpi(this).DpiScaleX);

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
        FooterText.Text = "Uncheck a task to move it back to today";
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
            rows.Add(new HistoryHeader(DayLabel(day, today), First: rows.Count == 0));
            foreach (var item in items) rows.Add(new HistoryEntry(day, item));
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
        if (e.PropertyName is nameof(TaskItem.Text) or nameof(TaskItem.Done)) MarkDirty();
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
            if (Items[i].IsEmpty) Items.RemoveAt(i);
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
            HidePopup();
        }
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
                if (tb.Text.Length == 0 && idx > 0)
                {
                    e.Handled = true;
                    var prev = Items[idx - 1];
                    Items.RemoveAt(idx);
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
                if (tb.Text.Length == 0 && idx < Items.Count - 1)
                {
                    e.Handled = true;
                    var next = Items[idx + 1];
                    Items.RemoveAt(idx);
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
    /// Right-click menu for spelling only: suggestions for the misspelled word under the cursor and
    /// "Ignore all". No menu on correctly spelled words. Replaces WPF's internal editor menu, which
    /// ignores app styles.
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
        else
        {
            e.Handled = true; // nothing to fix here: no menu
        }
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
    const double GhostPad = 24; // room around the row for the baked-in shadow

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
        var ghostImage = MakeGhostBitmap(row, out _);

        _dragItem = item;
        var setup = LiftForDrag(item, row);

        // Screen geometry, in device pixels.
        var view = TodayView.PointToScreen(new Point(0, 0));
        var rowScreen = row.PointToScreen(new Point(0, 0));
        Native.POINT cursor;
        if (cursorY != null) cursor = new Native.POINT { Y = cursorY() };
        else Native.GetCursorPos(out cursor);
        var pad = Px(GhostPad);
        var ghost = new DragOverlay.Ghost
        {
            Pixels = Pixels(ghostImage), Width = ghostImage.PixelWidth, Height = ghostImage.PixelHeight,
            X = (int)Math.Round(rowScreen.X) - pad, Y = (int)Math.Round(rowScreen.Y) - pad,
            Pad = pad, Grab = cursor.Y - (int)Math.Round(rowScreen.Y),
        };

        _activeStats = stats;
        stats.Start();
        DragOverlay? overlay = null;
        overlay = _overlay = new DragOverlay(setup, (int)Math.Round(view.X), (int)Math.Round(view.Y), scale, ghost,
            onScroll: px =>
            {
                TodayView.ScrollToVerticalOffset(px / scale);
                PrefetchAround(px);
            }, stats, cursorY,
            onShown: () =>
            {
                // EXPERIMENT (TRAYTODO_DRAGHIDE=1): the opaque overlay covers the list's content, so
                // WPF needn't rasterize it each time the scroll sync moves it; the scrollbar (outside
                // the content) still follows. Only once the overlay is on screen, and back on drop.
                if (HideListWhileDragging && ReferenceEquals(_overlay, overlay) && _dragItem != null)
                    ((UIElement)TodayView.Content).Opacity = 0;
            });
        var startScroll = (int)Math.Round(setup.Scroll);
        Dispatcher.InvokeAsync(() => PrefetchAround(startScroll), DispatcherPriority.Background);

        // Rows under the moving pointer must not take on a hover look: strips rendered later in the
        // drag would show it. The list still gets the mouse through capture.
        SetRowsHitTestable(false);
    }

    DragStats _activeStats = new();

    internal static bool HideListWhileDragging = Environment.GetEnvironmentVariable("TRAYTODO_DRAGHIDE") == "1";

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
    void PrefetchAround(int scrollPx)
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
    /// pixels, premultiplied BGRA. Includes <see cref="GhostPad"/> on every side for the shadow.
    /// </summary>
    internal BitmapSource MakeGhostBitmap(FrameworkElement row, out double rowHeight)
    {
        var del = (row as ContentPresenter)?.ContentTemplate?.FindName("del", (ContentPresenter)row) as UIElement;
        del?.SetCurrentValue(VisibilityProperty, Visibility.Hidden);
        row.UpdateLayout();

        var dpi = VisualTreeHelper.GetDpi(row);
        double w = row.ActualWidth, h = row.ActualHeight;
        var bmp = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(w * dpi.DpiScaleX)), Math.Max(1, (int)Math.Ceiling(h * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Draw through a VisualBrush so the row's offset in its parent doesn't shift the image.
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new VisualBrush(row), null, new Rect(0, 0, w, h));
        bmp.Render(dv);
        del?.InvalidateProperty(VisibilityProperty); // let the hover trigger own it again

        // Compose card + shadow once, offscreen.
        var card = new Border
        {
            Width = w,
            Height = h,
            Margin = new Thickness(GhostPad),
            CornerRadius = new CornerRadius(6),
            Background = new ImageBrush(bmp),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.3 },
        };
        var host = new Grid { Children = { card } };
        double fw = w + 2 * GhostPad, fh = h + 2 * GhostPad;
        host.Measure(new Size(fw, fh));
        host.Arrange(new Rect(0, 0, fw, fh));
        var baked = new RenderTargetBitmap(
            (int)Math.Ceiling(fw * dpi.DpiScaleX), (int)Math.Ceiling(fh * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        baked.Render(host);
        baked.Freeze();

        rowHeight = h;
        return baked;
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
        ((UIElement)TodayView.Content).ClearValue(OpacityProperty);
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
        Items.Remove(item);
        EnsureTrailingEmpty();
    }

    // ---------- pin ----------

    /// <summary>Stays open (and on top) when clicking elsewhere; Esc or the tray icon still close it. Until unpinned or the app restarts.</summary>
    internal bool Pinned { get; private set; }

    void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!Pinned);

    internal void SetPinned(bool pinned)
    {
        Pinned = pinned;
        PinButton.ToolTip = pinned ? "Unpin (close when clicking elsewhere)" : "Keep open on top";
        if (pinned) PinButton.SetResourceReference(ForegroundProperty, "Accent");
        else PinButton.ClearValue(ForegroundProperty);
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
