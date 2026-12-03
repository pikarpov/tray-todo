using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace TrayTodo;

/// <summary>
/// Sets up how a task repeats: which days of the week, and optionally a last day. Shown over the
/// popup's content; the window decides what Save, Stop repeating and Cancel do with the task.
/// </summary>
public partial class RepeatEditor : UserControl
{
    public event Action<Repeat>? Saved;
    public event Action? Stopped;
    public event Action? Cancelled;

    readonly ToggleButton[] _chips = new ToggleButton[7];  // by DayOfWeek
    readonly ToggleButton[] _cells = new ToggleButton[42]; // 6 weeks
    readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    DateOnly _today, _month;
    DateOnly? _until;

    public RepeatEditor()
    {
        InitializeComponent();
        var f = _culture.DateTimeFormat;
        foreach (var day in Repeat.Week(_culture))
        {
            var chip = new ToggleButton
            {
                Style = (Style)Resources["DayChip"],
                Content = f.GetAbbreviatedDayName(day), // "Tue" and "Thu", not two "T"s
                ToolTip = f.GetDayName(day),
            };
            AutomationProperties.SetName(chip, f.GetDayName(day));
            chip.Click += (_, _) => Refresh();
            _chips[(int)day] = chip;
            DayChips.Children.Add(chip);

            DayNames.Children.Add(new DecorativeText
            {
                Text = f.GetShortestDayName(day),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 1),
            });
        }
        // The muted day names follow theme changes.
        foreach (FrameworkElement name in DayNames.Children) name.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");

        for (var k = 0; k < _cells.Length; k++)
        {
            var cell = new ToggleButton { Style = (Style)Resources["CalDay"] };
            cell.Click += Cell_Click;
            _cells[k] = cell;
            MonthGrid.Children.Add(cell);
        }
    }

    /// <summary>Shows the editor for a task: its text, how it repeats now (null for a one-off task), and today.</summary>
    public void Open(string text, Repeat? current, DateOnly today)
    {
        _today = today;
        TaskText.Text = text;
        var repeat = current ?? new Repeat(Repeat.EveryDay);
        for (var d = 0; d < 7; d++) _chips[d].IsChecked = repeat.On((DayOfWeek)d);
        _until = repeat.Until is { } u && u >= today ? u : null;
        _month = FirstOfMonth(_until ?? today);
        StopButton.Visibility = current != null ? Visibility.Visible : Visibility.Hidden;
        Refresh();
    }

    /// <summary>Puts keyboard focus on the first day, for keyboard and screen-reader users.</summary>
    public void FocusFirst() => Dispatcher.InvokeAsync(() => DayChips.Children[0].Focus(),
        System.Windows.Threading.DispatcherPriority.Input);

    int Mask => Enumerable.Range(0, 7).Where(d => _chips[d].IsChecked == true).Sum(d => 1 << d);

    public Repeat Current => new(Mask, _until);

    static DateOnly FirstOfMonth(DateOnly d) => new(d.Year, d.Month, 1);

    void Refresh()
    {
        var repeat = Current;
        SaveButton.IsEnabled = repeat.Days != 0;
        NoEndButton.Visibility = _until != null ? Visibility.Visible : Visibility.Hidden;
        if (repeat.Days == 0)
        {
            Summary.Text = "Pick at least one day.";
            NextText.Text = "";
        }
        else
        {
            Summary.Text = repeat.Sentence(_culture) + ".";
            NextText.Text = repeat.Next(_today.AddDays(1)) is { } next
                ? "Next: " + next.ToString(next == _today.AddDays(1) ? "'tomorrow'" : "ddd, MMM d", _culture) + "."
                : "Not again after today.";
        }
        RenderMonth();
        // Screen readers hear the new summary (it is a polite live region).
        if (IsVisible)
            System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(SummaryText)
                ?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    void RenderMonth()
    {
        MonthText.Text = _month.ToString("MMMM yyyy", _culture);
        PrevMonth.IsEnabled = _month > FirstOfMonth(_today);
        var first = (int)_culture.DateTimeFormat.FirstDayOfWeek;
        var lead = ((int)_month.DayOfWeek - first + 7) % 7;
        var start = _month.AddDays(-lead);
        // Only as many weeks as the month spans (4 to 6), so the editor stays short.
        var weeks = (lead + DateTime.DaysInMonth(_month.Year, _month.Month) + 6) / 7;
        MonthGrid.Rows = weeks;
        for (var k = 0; k < _cells.Length; k++)
        {
            var date = start.AddDays(k);
            var cell = _cells[k];
            cell.Visibility = k < weeks * 7 ? Visibility.Visible : Visibility.Collapsed;
            cell.DataContext = date;
            cell.Content = date.Day.ToString(_culture);
            cell.IsEnabled = date >= _today;
            cell.IsChecked = date == _until;
            cell.Tag = date == _today ? "today" : null;
            cell.Opacity = date.Month == _month.Month ? 1 : 0.5; // the neighbouring months' days, faded
            var name = date.ToString("dddd, MMMM d", _culture) + (date == _today ? ", today" : "");
            AutomationProperties.SetName(cell, name);
        }
    }

    void Cell_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { DataContext: DateOnly date }) return;
        _until = _until == date ? null : date; // clicking the last day again clears it
        if (FirstOfMonth(date) != _month) _month = FirstOfMonth(date);
        Refresh();
    }

    void SetDays(int mask)
    {
        for (var d = 0; d < 7; d++) _chips[d].IsChecked = (mask & (1 << d)) != 0;
        Refresh();
    }

    void EveryDay_Click(object sender, RoutedEventArgs e) => SetDays(Repeat.EveryDay);
    void Weekdays_Click(object sender, RoutedEventArgs e) => SetDays(Repeat.Weekdays);

    void NoEnd_Click(object sender, RoutedEventArgs e)
    {
        _until = null;
        Refresh();
    }

    void PrevMonth_Click(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(-1);
        RenderMonth();
    }

    void NextMonth_Click(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(1);
        RenderMonth();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Mask != 0) Saved?.Invoke(Current);
    }

    void Stop_Click(object sender, RoutedEventArgs e) => Stopped?.Invoke();

    void Cancel_Click(object sender, RoutedEventArgs e) => Cancelled?.Invoke();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        // Ctrl+Enter saves from anywhere in the editor, as Ctrl+Enter finishes a task in the list.
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Save_Click(this, e);
        }
    }
}
