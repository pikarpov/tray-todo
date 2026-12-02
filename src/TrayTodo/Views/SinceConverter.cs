using System;
using System.Globalization;
using System.Windows.Data;

namespace TrayTodo;

/// <summary>
/// A carried-over task's <see cref="TaskItem.Since"/> as a short label: "since yesterday", "since Mon"
/// within a week, "since Nov 28" before that. With the parameter "long", the full date for its tooltip.
/// </summary>
public sealed class SinceConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateOnly since) return "";
        if (parameter as string == "long") return "On your list since " + since.ToString("dddd, MMMM d", CultureInfo.CurrentCulture);
        return Label(since, DateOnly.FromDateTime(DateTime.Now));
    }

    public static string Label(DateOnly since, DateOnly today)
    {
        var days = today.DayNumber - since.DayNumber;
        if (days <= 0) return "";
        if (days == 1) return "since yesterday";
        return "since " + since.ToString(days < 7 ? "ddd" : "MMM d", CultureInfo.CurrentCulture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
