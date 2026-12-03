using System;
using System.Globalization;
using System.Windows.Data;

namespace TrayTodo;

/// <summary>A waiting repeating task's next day: "tomorrow", or the weekday ("Fri"). Always within a week.</summary>
public sealed class NextDayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Repeat repeat ? Label(repeat, DateOnly.FromDateTime(DateTime.Now)) : "";

    public static string Label(Repeat repeat, DateOnly today) =>
        repeat.Next(today) is not { } next ? ""
        : next == today ? "today"
        : next == today.AddDays(1) ? "tomorrow"
        : next.ToString("ddd", CultureInfo.CurrentCulture);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
