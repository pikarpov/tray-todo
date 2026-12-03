using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TrayTodo;

/// <summary>
/// When a task comes back: on some days of the week, optionally until a last day (included).
/// <see cref="Days"/> is a bit mask, bit n set for <see cref="DayOfWeek"/> n (Sunday = bit 0).
/// Saved in tasks.md as "repeat mon,wed,fri until 2026-12-20" ("repeat daily" for every day).
/// </summary>
public readonly record struct Repeat(int Days, DateOnly? Until = null)
{
    public const int EveryDay = 0b111_1111;
    public const int Weekdays = 0b011_1110;
    public const int Weekend = 0b100_0001;

    public static int Bit(DayOfWeek day) => 1 << (int)day;

    public bool On(DayOfWeek day) => (Days & Bit(day)) != 0;

    /// <summary>Due on <paramref name="day"/>: one of its weekdays, and not past the last day.</summary>
    public bool DueOn(DateOnly day) => On(day.DayOfWeek) && !EndedBy(day);

    /// <summary>Past its last day on <paramref name="day"/> (or no days left to repeat on).</summary>
    public bool EndedBy(DateOnly day) => Days == 0 || day > Until;

    /// <summary>The first day from <paramref name="from"/> on (included) that it is due, if any.</summary>
    public DateOnly? Next(DateOnly from)
    {
        for (var d = from; d <= from.AddDays(6); d = d.AddDays(1))
            if (DueOn(d)) return d;
        return null;
    }

    /// <summary>The week's days in the order the user's calendar shows them (Monday first in most of Europe).</summary>
    public static IEnumerable<DayOfWeek> Week(CultureInfo culture)
    {
        var first = (int)culture.DateTimeFormat.FirstDayOfWeek;
        return Enumerable.Range(0, 7).Select(k => (DayOfWeek)((first + k) % 7));
    }

    /// <summary>"Every day", "Weekdays", "Weekends" or "Mon, Wed, Fri", then " until Sat, Dec 20".</summary>
    public string Describe(CultureInfo culture)
    {
        var f = culture.DateTimeFormat;
        var mask = Days;
        var days = mask switch
        {
            EveryDay => "Every day",
            Weekdays => "Weekdays",
            Weekend => "Weekends",
            _ => string.Join(", ", Week(culture).Where(d => (mask & Bit(d)) != 0).Select(d => f.GetAbbreviatedDayName(d))),
        };
        return Until is { } until ? $"{days} until {until.ToString("ddd, MMM d", culture)}" : days;
    }

    /// <summary>As a sentence: "Repeats every day", "Repeats on weekdays until Sat, Dec 20", "Repeats on Mon, Wed".</summary>
    public string Sentence(CultureInfo culture)
    {
        var d = Describe(culture);
        if (Days is EveryDay or Weekdays or Weekend) d = char.ToLowerInvariant(d[0]) + d[1..];
        return (Days == EveryDay ? "Repeats " : "Repeats on ") + d;
    }

    static readonly string[] Codes = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };

    /// <summary>The text of its tasks.md comment, e.g. "repeat mon,wed until 2026-12-20".</summary>
    public string Format()
    {
        var mask = Days;
        var days = mask == EveryDay ? "daily"
            : string.Join(",", Enumerable.Range(0, 7).Where(k => (mask & (1 << k)) != 0).Select(k => Codes[k]));
        return Until is { } until ? $"repeat {days} until {until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : $"repeat {days}";
    }

    /// <summary>Reads <see cref="Format"/>'s text back; null if it isn't one.</summary>
    public static Repeat? Parse(string s)
    {
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (2 or 4) || parts[0] != "repeat") return null;

        var days = 0;
        if (parts[1] == "daily") days = EveryDay;
        else
            foreach (var code in parts[1].Split(','))
            {
                var k = Array.IndexOf(Codes, code.ToLowerInvariant());
                if (k < 0) return null;
                days |= 1 << k;
            }

        DateOnly? until = null;
        if (parts.Length == 4)
        {
            if (parts[2] != "until" || !DateOnly.TryParseExact(parts[3], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var u)) return null;
            until = u;
        }
        return new Repeat(days, until);
    }
}
