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
        Deactivated += (_, _) => HidePopup();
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
    internal void UpdateMoreHints()
    {
        var sv = ActiveScroller;
        SetHint(MoreAbove, sv != null && sv.VerticalOffset > 1);
        SetHint(MoreBelow, sv != null && sv.VerticalOffset < sv.ScrollableHeight - 1);
    }

    void SetHint(FrameworkElement hint, bool show)
    {
        if (hint.IsHitTestVisible == show) return;
        hint.IsHitTestVisible = show;
        if (!IsVisible) // offscreen (screenshots): no animation, just the end state
        {
            hint.BeginAnimation(OpacityProperty, null);
            hint.Opacity = show ? 1 : 0;
            return;
        }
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

    TaskItem? _dragItem;
    GhostWindow? _ghost;
    double _ghostRowHeight;
    int _ghostPadPx;
    const double GhostPad = 24; // room around the row for the baked-in shadow
    Panel? _dragPanel;
    double _grabOffsetY;

    // During a drag the list is not reordered; rows only slide visually to open a gap at the drop
    // position (no container rebuilds or layout per crossing, so fast drags stay smooth). The real
    // move happens once, on release, when the rows are already where they belong.
    int _dragFrom, _dragTarget;
    double _dragHeight;
    readonly List<(TaskItem Item, int Index, double Mid)> _dragOthers = new();
    readonly Dictionary<TaskItem, double> _dragShift = new();       // target offset per row
    readonly Dictionary<TaskItem, TranslateTransform> _dragOffset = new(); // its transform, eased each frame
    const double SlideTau = 0.045; // s; time constant of the slide (about 95% there after ~135 ms)

    static readonly IEasingFunction Ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

    void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem { IsEmpty: false } item) return;
        if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement row) return;
        e.Handled = true;

        _dragItem = item;
        _dragPanel = VisualTreeHelper.GetParent(row) as Panel;
        _grabOffsetY = e.GetPosition(row).Y;

        // Original layout, which stays put for the whole drag.
        _dragFrom = _dragTarget = Items.IndexOf(item);
        _dragHeight = LayoutInformation.GetLayoutSlot(row).Height;
        _dragOthers.Clear();
        _dragShift.Clear();
        _dragOffset.Clear();
        for (var i = 0; i < Items.Count; i++)
        {
            var other = Items[i];
            if (ReferenceEquals(other, item) || (i == Items.Count - 1 && other.IsEmpty)) continue; // "Add a task" stays last
            if (TaskList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c) continue;
            var slot = LayoutInformation.GetLayoutSlot(c);
            _dragOthers.Add((other, i, slot.Top + slot.Height / 2));
            var tt = new TranslateTransform();
            c.RenderTransform = tt;
            _dragOffset[other] = tt;
        }

        // The ghost is its own layered window, positioned in screen pixels.
        var image = MakeGhostBitmap(row, out _ghostRowHeight);
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        _ghostPadPx = (int)Math.Round(GhostPad * scale);
        var rowTop = row.PointToScreen(new Point(0, 0));
        var listTop = TodayView.PointToScreen(new Point(0, 0)).Y;
        var listBottom = TodayView.PointToScreen(new Point(0, TodayView.ActualHeight)).Y;
        Native.GetCursorPos(out var cursor);
        var grabPx = (int)Math.Round(cursor.Y - rowTop.Y) + _ghostPadPx;
        _ghost = new GhostWindow(image,
            x: (int)Math.Round(rowTop.X) - _ghostPadPx,
            y: (int)Math.Round(rowTop.Y) - _ghostPadPx,
            grabOffset: grabPx,
            minY: (int)Math.Round(listTop) - _ghostPadPx,
            maxY: (int)Math.Round(listBottom - _ghostRowHeight * scale) - _ghostPadPx);

        item.IsDragging = true; // after the snapshot: this hides the row's content, leaving the slot
        Mouse.OverrideCursor = HandCursors.Closed;
        // Capture on the list, not the grip: moving an item can regenerate its row.
        Mouse.Capture(TaskList, CaptureMode.SubTree);

        _lastFrame = TimeSpan.Zero;
        _dragStats.Start();
        CompositionTarget.Rendering += DragFrame;
    }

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

    // The ghost window moves itself (see GhostWindow). Here, once per WPF frame: auto-scroll and
    // reordering, from the live cursor position.

    TimeSpan _lastFrame;
    readonly DragStats _dragStats = new();

    void TaskList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem != null) _dragStats.MouseMoves++;
    }

    void DragFrame(object? sender, EventArgs e)
    {
        if (_dragItem == null || _dragPanel == null) return;
        var time = ((RenderingEventArgs)e).RenderingTime;
        if (time == _lastFrame) return; // Rendering can fire more than once per frame
        var dt = _lastFrame == TimeSpan.Zero ? 0 : (time - _lastFrame).TotalSeconds;
        _lastFrame = time;
        _dragStats.Frame(dt);

        // Live cursor position from Windows, not WPF's last processed mouse event.
        Native.GetCursorPos(out var cursor);
        var screen = new Point(cursor.X, cursor.Y);

        // Auto-scroll near the top/bottom edge of the list viewport, at a steady speed.
        var yView = TodayView.PointFromScreen(screen).Y;
        var step = 600 * Math.Min(dt, 0.05); // px per second, frame-rate independent
        if (yView < 24) TodayView.ScrollToVerticalOffset(TodayView.VerticalOffset - step);
        else if (yView > TodayView.ViewportHeight - 24) TodayView.ScrollToVerticalOffset(TodayView.VerticalOffset + step);

        // Drop position: how many other rows' (original) midpoints lie above the ghost's center.
        // Jumps straight there however fast the pointer moves.
        var center = _dragPanel.PointFromScreen(screen).Y - _grabOffsetY + _ghostRowHeight / 2;
        var target = 0;
        foreach (var o in _dragOthers) if (o.Mid < center) target++;
        if (target != _dragTarget)
        {
            _dragTarget = target;
            ShiftRowsForGap();
        }
        EaseRows(dt);
    }

    /// <summary>Sets each row's target offset: rows between the original and the current drop position move by one dragged-row height.</summary>
    void ShiftRowsForGap()
    {
        foreach (var (item, index, _) in _dragOthers)
            _dragShift[item] = index < _dragFrom && index >= _dragTarget ? _dragHeight
                             : index > _dragFrom && index <= _dragTarget ? -_dragHeight
                             : 0;
    }

    /// <summary>
    /// Moves every row a time-scaled fraction of the way to its target offset (exponential easing).
    /// Retargeting mid-slide never jumps the speed, and a late frame just takes a bigger step.
    /// </summary>
    void EaseRows(double dt)
    {
        if (dt <= 0) return;
        var k = 1 - Math.Exp(-Math.Min(dt, 0.1) / SlideTau);
        foreach (var (item, tt) in _dragOffset)
        {
            var target = _dragShift.TryGetValue(item, out var t) ? t : 0;
            var y = tt.Y + (target - tt.Y) * k;
            tt.Y = Math.Abs(target - y) < 0.25 ? target : y;
        }
    }

    /// <summary>Applies the drop: one real move, and the visual offsets go away in the same layout pass.</summary>
    void CommitDrop()
    {
        if (_dragTarget != _dragFrom) Items.Move(_dragFrom, _dragTarget);
        foreach (var tt in _dragOffset.Values) tt.Y = 0;
        _dragOthers.Clear();
        _dragShift.Clear();
        _dragOffset.Clear();
        TaskList.UpdateLayout();
    }

    void TaskList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragItem == null) return;
        e.Handled = true;
        TaskList.ReleaseMouseCapture(); // ends the drag via LostMouseCapture
    }

    void TaskList_LostMouseCapture(object sender, MouseEventArgs e) => EndDrag();

    /// <summary>Glide the ghost into the slot, then reveal the real row.</summary>
    void EndDrag()
    {
        if (_dragItem == null) return;
        var item = _dragItem;
        var ghost = _ghost;
        _dragItem = null;
        _ghost = null;
        _dragPanel = null;
        Mouse.OverrideCursor = null;
        CompositionTarget.Rendering -= DragFrame;
        _dragStats.Finish(RenderOptions.ProcessRenderMode.ToString());
        CommitDrop();

        void Finish()
        {
            item.IsDragging = false; // reveal the real row first,
            ghost?.Dispose();        // then remove the ghost sitting on top of it
        }

        if (ghost == null || !IsVisible ||
            TaskList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement row)
        {
            Finish();
            return;
        }

        // Glide into the slot, then swap the ghost for the real row.
        var target = (int)Math.Round(row.PointToScreen(new Point(0, 0)).Y) - _ghostPadPx;
        ghost.GlideTo(target, Finish);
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
