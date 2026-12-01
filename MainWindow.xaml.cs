using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace TrayTodo;

public partial class MainWindow : Window
{
    readonly TaskStore _store;
    readonly DispatcherTimer _saveTimer;
    readonly DispatcherTimer _dayTimer;
    bool _dirty, _hiding, _historyMode;
    Forms.Screen? _screen;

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
        _dayTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _dayTimer.Tick += (_, _) => DayTick();
        _dayTimer.Start();

        TaskList.ItemsSource = Items;
        foreach (var i in Items) i.PropertyChanged += Item_Changed;
        Items.CollectionChanged += Items_CollectionChanged;
        EnsureTrailingEmpty();
        _dirty = false;
        _saveTimer.Stop();

        SourceInitialized += (_, _) =>
        {
            Native.StylePopup(this);
            HandCursors.Update(VisualTreeHelper.GetDpi(this).DpiScaleX);
        };
        Deactivated += (_, _) => HidePopup();
        DpiChanged += (_, e) =>
        {
            HandCursors.Update(e.NewDpi.DpiScaleX);
            Dispatcher.InvokeAsync(Reposition);
        };
    }

    // ---------- show / hide ----------

    public void ShowPopup()
    {
        // Cheap registry read; catches theme/accent changes even if the change notification was missed.
        Theme.Apply();
        Native.ApplyFrameTheme(this);

        if (!_dirty && _store.ChangedOnDisk()) _store.Load(); // picked up a hand edit of tasks.md
        _store.Rollover();
        EnsureTrailingEmpty();
        ShowToday();

        _screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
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
        }
        finally { _hiding = false; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose) { e.Cancel = true; HidePopup(); }
        base.OnClosing(e);
    }

    /// <summary>Anchor to the corner next to the notification area, like the built-in flyouts.</summary>
    void Reposition()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var screen = _screen ?? Forms.Screen.PrimaryScreen!;
        var work = screen.WorkingArea;
        var bounds = screen.Bounds;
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
        TitleText.Text = "Today";
        SubText.Text = DateTime.Now.ToString("dddd, MMMM d");
        RefreshFooter();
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
        HistoryView.ScrollToTop();
        HistoryView.Focus();
    }

    void RefreshHistory()
    {
        var today = _store.Today;
        var days = _store.History()
            .Select(d => new HistoryDay(d.Day, DayLabel(d.Day, today), d.Items))
            .ToList();
        HistoryList.ItemsSource = days;
        HistoryEmpty.Visibility = days.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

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
        if (IsVisible) return; // don't reshuffle the list under the cursor; ShowPopup rolls over too
        if (_store.Rollover())
        {
            EnsureTrailingEmpty();
            SaveNow();
        }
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

    static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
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

    static readonly XmlLanguage DefaultLanguage = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag);
    static readonly XmlLanguage Russian = XmlLanguage.GetLanguage("ru-RU"); // full tag: the Windows speller wants it

    /// <summary>
    /// Spell check runs in one language per text box, so pick it per task: Cyrillic means Russian,
    /// otherwise the Windows display language.
    /// </summary>
    void Task_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox tb) return;
        var lang = tb.Text.Any(c => c is >= '\u0400' and <= '\u04FF') ? Russian : DefaultLanguage;
        if (!Equals(tb.Language, lang)) tb.Language = lang;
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

    // ---------- drag to reorder ----------

    TaskItem? _dragItem;

    void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem { IsEmpty: false } item) return;
        e.Handled = true;
        _dragItem = item;
        item.IsDragging = true;
        Mouse.OverrideCursor = HandCursors.Closed ?? Cursors.Hand;
        // Capture on the list, not the grip: moving an item can regenerate its row.
        Mouse.Capture(TaskList, CaptureMode.SubTree);
    }

    void TaskList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem == null) return;

        // Auto-scroll near the top/bottom edge of the list viewport.
        var yView = e.GetPosition(TodayView).Y;
        if (yView < 24) TodayView.ScrollToVerticalOffset(TodayView.VerticalOffset - 8);
        else if (yView > TodayView.ViewportHeight - 24) TodayView.ScrollToVerticalOffset(TodayView.VerticalOffset + 8);

        var y = e.GetPosition(TaskList).Y;
        var idx = Items.IndexOf(_dragItem);
        var last = Items.Count > 0 && Items[^1].IsEmpty ? Items.Count - 2 : Items.Count - 1; // stay above "Add a task"

        // Swap with a neighbor once the pointer passes that neighbor's midpoint. Stable even when
        // rows have different heights (wrapped text).
        if (idx < last && y > RowMid(idx + 1)) Items.Move(idx, idx + 1);
        else if (idx > 0 && y < RowMid(idx - 1)) Items.Move(idx, idx - 1);
    }

    double RowMid(int index)
    {
        if (TaskList.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement c) return double.NaN;
        var top = c.TranslatePoint(new Point(0, 0), TaskList).Y;
        return top + c.ActualHeight / 2;
    }

    void TaskList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragItem == null) return;
        e.Handled = true;
        TaskList.ReleaseMouseCapture(); // ends the drag via LostMouseCapture
    }

    void TaskList_LostMouseCapture(object sender, MouseEventArgs e) => EndDrag();

    void EndDrag()
    {
        if (_dragItem == null) return;
        _dragItem.IsDragging = false;
        _dragItem = null;
        Mouse.OverrideCursor = null;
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
        if (sender is not CheckBox { DataContext: TaskItem item, Tag: DateOnly day }) return;
        _store.RemoveFromHistory(day, item);
        item.Done = false;
        Items.Insert(EndInsertIndex(), item);
        RefreshHistory();
    }
}
