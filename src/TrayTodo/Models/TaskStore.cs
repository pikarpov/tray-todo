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
///
/// Rules: today's list is editable. When the day changes, unchecked tasks move
/// to the new day; checked tasks stay attached to the day they were finished on.
/// A moved task remembers the day it was first on, in a comment Markdown viewers hide.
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


    /// <summary>Loads the file, then rolls over. Returns true if rollover changed anything.</summary>
    public bool Load()
    {
        _past.Clear();
        TodayItems.Clear();
        Today = _clock();
        _swept = false;

        var days = new SortedDictionary<DateOnly, List<TaskItem>>();
        if (File.Exists(FilePath))
        {
            List<TaskItem>? current = null;
            foreach (var raw in File.ReadAllLines(FilePath))
            {
                var line = raw.Trim();
                if (line.StartsWith("# ") &&
                    DateOnly.TryParseExact(line[2..].Trim(), DateFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                {
                    if (!days.TryGetValue(day, out current)) days[day] = current = new();
                }
                else if (current != null && line.Length > 6 && line.StartsWith("- ["))
                {
                    var mark = line[3];
                    if (line[4] != ']' || line[5] != ' ') continue;
                    var (text, since) = SplitSince(line[6..].Trim());
                    if (text.Length == 0) continue;
                    current.Add(new TaskItem { Text = text, Done = mark is 'x' or 'X', Since = since });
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

        return Rollover();
    }

    /// <summary>
    /// If the date moved on, archive today's list and carry unchecked tasks forward.
    /// Also sweeps any unchecked tasks left on past days. Returns true if anything moved.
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

        var carry = new List<TaskItem>();
        foreach (var day in _past.Keys.ToList())
        {
            var list = _past[day];
            foreach (var i in list.Where(i => !i.Done && !i.IsEmpty))
            {
                i.Since ??= day;
                carry.Add(i);
            }
            list.RemoveAll(i => !i.Done || i.IsEmpty);
            if (list.Count == 0) _past.Remove(day);
        }

        for (var k = 0; k < carry.Count; k++) TodayItems.Insert(k, carry[k]);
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

    const string SincePrefix = " <!-- since ";
    const string SinceSuffix = " -->";

    /// <summary>A task line's text and its "since" date, if it ends with one.</summary>
    static (string Text, DateOnly? Since) SplitSince(string text)
    {
        if (!text.EndsWith(SinceSuffix, StringComparison.Ordinal)) return (text, null);
        var at = text.LastIndexOf(SincePrefix.TrimStart(), StringComparison.Ordinal);
        if (at < 0) return (text, null);
        var date = text[(at + SincePrefix.Length - 1)..^SinceSuffix.Length].Trim();
        if (!DateOnly.TryParseExact(date, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var since))
            return (text, null);
        return (text[..at].TrimEnd(), since);
    }

    public bool ChangedOnDisk() =>
        File.Exists(FilePath) && File.GetLastWriteTimeUtc(FilePath) != _lastWriteUtc;

    public void Save()
    {
        if (ReadOnly) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        var sb = new StringBuilder();

        void WriteDay(DateOnly day, IEnumerable<TaskItem> items)
        {
            var real = items.Where(i => !i.IsEmpty).ToList();
            if (real.Count == 0) return;
            sb.Append("# ").Append(day.ToString(DateFormat, CultureInfo.InvariantCulture)).Append('\n');
            foreach (var i in real)
            {
                sb.Append(i.Done ? "- [x] " : "- [ ] ").Append(i.Text.Trim());
                if (i.Since is { } since) sb.Append(SincePrefix).Append(since.ToString(DateFormat, CultureInfo.InvariantCulture)).Append(SinceSuffix);
                sb.Append('\n');
            }
            sb.Append('\n');
        }

        WriteDay(Today, TodayItems);
        foreach (var day in _past.Keys.Reverse()) WriteDay(day, _past[day]);

        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmp, FilePath, overwrite: true);
        _lastWriteUtc = File.GetLastWriteTimeUtc(FilePath);
    }
}
