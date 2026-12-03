using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace TrayTodo;

/// <summary>
/// Tasks grouped by day, persisted as Markdown (%APPDATA%\TrayTodo\tasks.md):
///
///   # 2026-12-01
///   - [ ] open task
///   - [ ] carried-over task <!-- since 2026-11-28 -->
///   - [x] finished task
///   - [ ] repeating task <!-- repeat mon,wed,fri until 2026-12-20 -->
///
///   # Repeating
///   - [ ] repeating task not due today <!-- repeat sat,sun -->
///
/// Rules: today's list is editable. When the day changes, unchecked tasks move
/// to the new day; checked tasks stay attached to the day they were finished on.
/// A moved task remembers the day it was first on, in a comment Markdown viewers hide.
///
/// A repeating task is one task that comes back on its days: when the day changes, a finished
/// copy stays on the old day (as history), and the task itself, unchecked, goes to the new day if
/// it is due then, else waits under "# Repeating" until it is. Missed days don't pile up, and it
/// is gone after its last day.
/// </summary>
public sealed class TaskStore
{
    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrayTodo");

    public static string DefaultFilePath => Path.Combine(DataDir, "tasks.md");

    /// <summary>The Markdown file this store reads and writes.</summary>
    public string FilePath { get; }

    readonly Func<DateOnly> _clock;
    bool _swept; // past days hold no unchecked tasks (true after the first rollover following a load)

    /// <param name="filePath">Tasks file; defaults to %APPDATA%\TrayTodo\tasks.md.</param>
    /// <param name="clock">Today's date; defaults to the local clock (tests pass their own).</param>
    public TaskStore(string? filePath = null, Func<DateOnly>? clock = null)
    {
        FilePath = filePath ?? DefaultFilePath;
        _clock = clock ?? (() => DateOnly.FromDateTime(DateTime.Now));
        Today = _clock();
    }

    const string DateFormat = "yyyy-MM-dd";

    readonly SortedDictionary<DateOnly, List<TaskItem>> _past = new();
    DateTime _lastWriteUtc;

    /// <summary>When true, <see cref="Save"/> does nothing (screenshot rendering with sample data).</summary>
    public bool ReadOnly { get; init; }

    public DateOnly Today { get; private set; }
    public ObservableCollection<TaskItem> TodayItems { get; } = new();

    /// <summary>Repeating tasks that are not due today, waiting for their next day.</summary>
    public ObservableCollection<TaskItem> WaitingItems { get; } = new();

    const string WaitingHeading = "# Repeating";


    /// <summary>Loads the file, then rolls over. Returns true if rollover changed anything.</summary>
    public bool Load()
    {
        _past.Clear();
        TodayItems.Clear();
        WaitingItems.Clear();
        Today = _clock();
        _swept = false;

        var days = new SortedDictionary<DateOnly, List<TaskItem>>();
        var waiting = new List<TaskItem>();
        if (File.Exists(FilePath))
        {
            List<TaskItem>? current = null;
            foreach (var raw in File.ReadAllLines(FilePath))
            {
                var line = raw.Trim();
                if (line == WaitingHeading) current = waiting;
                else if (line.StartsWith("# ") &&
                    DateOnly.TryParseExact(line[2..].Trim(), DateFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                {
                    if (!days.TryGetValue(day, out current)) days[day] = current = new();
                }
                else if (current != null && line.Length > 6 && line.StartsWith("- ["))
                {
                    var mark = line[3];
                    if (line[4] != ']' || line[5] != ' ') continue;
                    var (text, since, repeat) = SplitMarkers(line[6..].Trim());
                    if (text.Length == 0) continue;
                    current.Add(new TaskItem { Text = text, Done = mark is 'x' or 'X', Since = repeat == null ? since : null, Repeat = repeat });
                }
            }
            _lastWriteUtc = File.GetLastWriteTimeUtc(FilePath);
        }

        foreach (var (day, items) in days)
        {
            // Anything dated today or later (clock changes) is treated as today.
            if (day >= Today)
                foreach (var i in items)
                {
                    if (i.Since >= Today) i.Since = null; // clock moved back: not carried after all
                    TodayItems.Add(i);
                }
            else _past[day] = items;
        }
        foreach (var i in waiting)
        {
            if (i.Repeats) { i.Done = false; WaitingItems.Add(i); }
            else TodayItems.Add(i); // a one-off task under "# Repeating" (hand edit): keep it, on today
        }

        return Rollover();
    }

    /// <summary>
    /// If the date moved on, archive today's list and carry unchecked tasks forward; repeating
    /// tasks come back on their days. Also sweeps any unchecked or repeating tasks left on past
    /// days. Returns true if anything moved.
    /// </summary>
    public bool Rollover()
    {
        var now = _clock();
        // Same day and history already swept: nothing can have moved, so do no work at all.
        if (now <= Today && _swept) return false;
        var changed = false;

        if (now > Today)
        {
            var real = TodayItems.Where(i => !i.IsEmpty).ToList();
            if (real.Count > 0) _past[Today] = real;
            TodayItems.Clear();
            Today = now;
            changed = true;
        }

        var series = WaitingItems.ToList();
        WaitingItems.Clear();
        var carry = new List<TaskItem>();
        foreach (var day in _past.Keys.ToList())
        {
            var keep = new List<TaskItem>();
            foreach (var i in _past[day])
            {
                if (i.IsEmpty) continue;
                if (i.Repeats)
                {
                    // That day's copy, if finished, stays there; the task itself moves on, unchecked.
                    if (i.Done) keep.Add(new TaskItem { Text = i.Text, Done = true });
                    i.Done = false;
                    series.Add(i);
                    changed = true;
                }
                else if (i.Done) keep.Add(i);
                else
                {
                    i.Since ??= day;
                    carry.Add(i);
                }
            }
            if (keep.Count == 0) _past.Remove(day);
            else _past[day] = keep;
        }

        var due = new List<TaskItem>();
        foreach (var i in series)
        {
            var repeat = i.Repeat!.Value;
            if (repeat.EndedBy(Today)) changed = true; // after its last day: gone
            else if (repeat.DueOn(Today)) { due.Add(i); changed = true; }
            else WaitingItems.Add(i);
        }

        var incoming = due.Concat(carry).ToList();
        for (var k = 0; k < incoming.Count; k++) TodayItems.Insert(k, incoming[k]);
        _swept = true;
        return changed || carry.Count > 0;
    }

    /// <summary>Past days, newest first.</summary>
    public List<(DateOnly Day, List<TaskItem> Items)> History() =>
        _past.Reverse().Select(kv => (kv.Key, kv.Value.ToList())).ToList();

    public void RemoveFromHistory(DateOnly day, TaskItem item)
    {
        if (!_past.TryGetValue(day, out var list)) return;
        list.Remove(item);
        if (list.Count == 0) _past.Remove(day);
    }

    const string CommentStart = "<!-- ";
    const string CommentEnd = " -->";

    /// <summary>
    /// A task line's text and the hidden comments it ends with: a "since" date and a repeat rule.
    /// A trailing comment that is neither stays part of the text.
    /// </summary>
    static (string Text, DateOnly? Since, Repeat? Repeat) SplitMarkers(string text)
    {
        DateOnly? since = null;
        Repeat? repeat = null;
        while (text.EndsWith(CommentEnd, StringComparison.Ordinal))
        {
            var at = text.LastIndexOf(CommentStart, StringComparison.Ordinal);
            if (at < 0) break;
            var inner = text[(at + CommentStart.Length)..^CommentEnd.Length].Trim();
            if (since == null && inner.StartsWith("since ", StringComparison.Ordinal) &&
                DateOnly.TryParseExact(inner[6..].Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                since = d;
            else if (repeat == null && Repeat.Parse(inner) is { } r)
                repeat = r;
            else break;
            text = text[..at].TrimEnd();
        }
        return (text, since, repeat);
    }

    static string Comment(string inner) => " " + CommentStart + inner + CommentEnd;

    public bool ChangedOnDisk() =>
        File.Exists(FilePath) && File.GetLastWriteTimeUtc(FilePath) != _lastWriteUtc;

    public void Save()
    {
        if (ReadOnly) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        var sb = new StringBuilder();

        void WriteDay(string heading, IEnumerable<TaskItem> items)
        {
            var real = items.Where(i => !i.IsEmpty).ToList();
            if (real.Count == 0) return;
            sb.Append(heading).Append('\n');
            foreach (var i in real)
            {
                sb.Append(i.Done ? "- [x] " : "- [ ] ").Append(i.Text.Trim());
                if (i.Repeat is { } repeat) sb.Append(Comment(repeat.Format()));
                else if (i.Since is { } since) sb.Append(Comment("since " + since.ToString(DateFormat, CultureInfo.InvariantCulture)));
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        void WriteDate(DateOnly day, IEnumerable<TaskItem> items) =>
            WriteDay("# " + day.ToString(DateFormat, CultureInfo.InvariantCulture), items);

        WriteDate(Today, TodayItems);
        WriteDay(WaitingHeading, WaitingItems);
        foreach (var day in _past.Keys.Reverse()) WriteDate(day, _past[day]);

        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmp, FilePath, overwrite: true);
        _lastWriteUtc = File.GetLastWriteTimeUtc(FilePath);
    }
}
