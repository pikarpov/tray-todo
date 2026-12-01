using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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

        SourceInitialized += (_, _) => Native.StylePopup(this);
        Deactivated += (_, _) => HidePopup();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Reposition);
    }

    // ---------- show / hide ----------

    public void ShowPopup()
    {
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

    void ShowToday()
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

    /// <summary>There is always exactly one blank "Add a task" line at the bottom.</summary>
    void EnsureTrailingEmpty()
    {
        if (Items.Count == 0 || !Items[^1].IsEmpty) Items.Add(new TaskItem());

        // Typing on the blank line spawns a new blank below it; clearing that text again would
        // leave two blanks stacked at the bottom. Collapse them, keeping the one being edited.
        while (Items.Count >= 2 && Items[^1].IsEmpty && Items[^2].IsEmpty)
        {
            var focused = (Keyboard.FocusedElement as FrameworkElement)?.DataContext;
            Items.RemoveAt(ReferenceEquals(focused, Items[^1]) ? Items.Count - 2 : Items.Count - 1);
        }
    }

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
                if (!item.IsEmpty && idx < Items.Count - 2) // never below the blank last line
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

    void Blank_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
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
        Items.Insert(Math.Max(0, Items.Count - 1), item); // just above the blank line
        RefreshHistory();
    }
}
