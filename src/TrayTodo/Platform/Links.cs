using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TrayTodo;

/// <summary>Web links inside task text (Ctrl+click opens them).</summary>
static partial class Links
{
    [GeneratedRegex(@"\b(?:https?://|www\.)[^\s<>""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Candidates();

    /// <summary>The link covering character <paramref name="index"/> of <paramref name="text"/>, ready to open (http/https only); null if there is none.</summary>
    public static string? At(string text, int index)
    {
        if (index < 0 || index >= text.Length) return null;
        foreach (var (start, length) in Ranges(text))
            if (index >= start && index < start + length)
            {
                var link = text.Substring(start, length);
                return link.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + link : link;
            }
        return null;
    }

    /// <summary>Where the links are in <paramref name="text"/> (start, length).</summary>
    public static List<(int Start, int Length)> Ranges(string text)
    {
        var ranges = new List<(int, int)>();
        if (!MayContain(text)) return ranges;
        foreach (Match m in Candidates().Matches(text))
        {
            var link = TrimEnd(m.Value);
            if (link.EndsWith("://", StringComparison.Ordinal) || link.Equals("www.", StringComparison.OrdinalIgnoreCase)) continue;
            ranges.Add((m.Index, link.Length));
        }
        return ranges;
    }

    /// <summary>Cheap check before any regex work.</summary>
    public static bool MayContain(string text) =>
        text.Contains("://", StringComparison.Ordinal) || text.Contains("www.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Drops sentence punctuation after a link, and a closing bracket the link didn't open: "(see https://a.b/c)." → "https://a.b/c".</summary>
    static string TrimEnd(string link)
    {
        while (link.Length > 0)
        {
            var last = link[^1];
            if (".,;:!?'\"".IndexOf(last) >= 0) { link = link[..^1]; continue; }
            var open = last switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
            if (open != '\0' && Count(link, open) < Count(link, last)) { link = link[..^1]; continue; }
            break;
        }
        return link;
    }

    static int Count(string s, char c)
    {
        var n = 0;
        foreach (var ch in s) if (ch == c) n++;
        return n;
    }
}
