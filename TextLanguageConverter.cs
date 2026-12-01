using System;
using System.Globalization;
using System.Linq;
using System.Windows.Data;
using System.Windows.Markup;

namespace TrayTodo;

/// <summary>
/// Spell check runs in one language per text box, so each task picks its own from its text:
/// Cyrillic means Russian, anything else the Windows display language. Bound to the task text, so
/// it applies on load and updates as you type.
/// </summary>
public sealed class TextLanguageConverter : IValueConverter
{
    static readonly XmlLanguage Default = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag);
    static readonly XmlLanguage Russian = XmlLanguage.GetLanguage("ru-RU"); // full tag: the Windows speller wants it

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s && s.Any(c => c is >= '\u0400' and <= '\u04FF') ? Russian : Default;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
