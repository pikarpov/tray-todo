using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace TrayTodo;

/// <summary>
/// Follows Windows: light/dark from "Choose your Windows mode" (the setting the taskbar and tray
/// flyouts use) and the user's accent color. Applied by swapping the app's brush resources, which
/// the XAML references via DynamicResource.
/// </summary>
static class Theme
{
    const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const string AccentKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent";
    const string DwmKey = @"Software\Microsoft\Windows\DWM";

    // Colors as 0xRRGGBB, modeled on Windows 11 flyout surfaces.
    static readonly Dictionary<string, uint> Dark = new()
    {
        ["Bg"] = 0x202020, ["RowHover"] = 0x2D2D2D, ["Pressed"] = 0x383838, ["Divider"] = 0x2E2E2E,
        ["Fg"] = 0xF3F3F3, ["FgMuted"] = 0x9E9E9E, ["FgDone"] = 0x7A7A7A, ["Outline"] = 0x8A8A8A,
        ["Thumb"] = 0x4A4A4A, ["TipBg"] = 0x2B2B2B, ["TipBorder"] = 0x3A3A3A, ["Frame"] = 0x3A3A3A,
        ["MenuHover"] = 0x3A3A3A, ["MenuHoverFg"] = 0xF3F3F3, ["ButtonHover"] = 0x2D2D2D, ["ButtonHoverFg"] = 0xF3F3F3,
        ["ButtonBg"] = 0x2D2D2D,
    };

    static readonly Dictionary<string, uint> Light = new()
    {
        ["Bg"] = 0xF9F9F9, ["RowHover"] = 0xEDEDED, ["Pressed"] = 0xE3E3E3, ["Divider"] = 0xE5E5E5,
        ["Fg"] = 0x1B1B1B, ["FgMuted"] = 0x606060, ["FgDone"] = 0x9A9A9A, ["Outline"] = 0x858585,
        ["Thumb"] = 0xC2C2C2, ["TipBg"] = 0xF9F9F9, ["TipBorder"] = 0xD5D5D5, ["Frame"] = 0xD5D5D5,
        ["MenuHover"] = 0xEAEAEA, ["MenuHoverFg"] = 0x1B1B1B, ["ButtonHover"] = 0xEDEDED, ["ButtonHoverFg"] = 0x1B1B1B,
        ["ButtonBg"] = 0xFDFDFD,
    };

    /// <summary>The system colors a high-contrast theme defines, 0xRRGGBB.</summary>
    public readonly record struct Contrast(uint Window, uint WindowText, uint Highlight, uint HighlightText, uint GrayText);

    /// <summary>A Windows high-contrast theme's colors (COLOR_WINDOW, COLOR_WINDOWTEXT, ...).</summary>
    static Contrast SystemContrast() => new(
        Native.SysColor(5), Native.SysColor(8), Native.SysColor(13), Native.SysColor(14), Native.SysColor(17));

    /// <summary>
    /// High contrast: only the theme's own colors, the way Windows apps use them: text on the
    /// window color, hovered and selected things in the highlight colors, borders in the text color.
    /// </summary>
    static Dictionary<string, uint> ContrastPalette(Contrast c) => new()
    {
        ["Bg"] = c.Window, ["RowHover"] = c.Window, ["Pressed"] = c.Highlight, ["Divider"] = c.WindowText,
        ["Fg"] = c.WindowText, ["FgMuted"] = c.WindowText, ["FgDone"] = c.GrayText, ["Outline"] = c.WindowText,
        ["Thumb"] = c.WindowText, ["TipBg"] = c.Window, ["TipBorder"] = c.WindowText, ["Frame"] = c.WindowText,
        ["MenuHover"] = c.Highlight, ["MenuHoverFg"] = c.HighlightText, ["ButtonHover"] = c.Highlight, ["ButtonHoverFg"] = c.HighlightText,
        ["Accent"] = c.Highlight, ["OnAccent"] = c.HighlightText, ["ButtonBg"] = c.Window,
    };

    /// <summary>The window background is light (light mode, or a light high-contrast theme).</summary>
    public static bool IsLight { get; private set; }

    public static bool IsHighContrast { get; private set; }

    /// <summary>Accent fill for checked boxes (0xRRGGBB), already adjusted for light/dark.</summary>
    public static uint AccentFill => Get("Accent");

    static Dictionary<string, uint> _current = new(Dark) { ["Accent"] = 0x60CDFF, ["OnAccent"] = 0x000000 };

    public static uint Get(string name) => _current[name];

    static bool _applied;

    /// <summary>
    /// Reads the Windows mode, accent and contrast theme and swaps the app's brushes, but only if
    /// they changed: every brush swap makes WPF re-resolve DynamicResource references across the
    /// whole UI. Returns true when the colors changed.
    /// </summary>
    /// <param name="forceLight">Override the Windows mode (screenshots).</param>
    /// <param name="accent">Override the accent fill, 0xRRGGBB (screenshots).</param>
    /// <param name="contrast">Override with a high-contrast theme (screenshots).</param>
    public static bool Apply(bool? forceLight = null, uint? accent = null, Contrast? contrast = null)
    {
        Dictionary<string, uint> colors;
        bool light, hc = contrast != null || (forceLight == null && Native.HighContrastOn());
        if (hc)
        {
            var c = contrast ?? SystemContrast();
            colors = ContrastPalette(c);
            light = Luminance(c.Window) > 0.5;
        }
        else
        {
            light = forceLight ?? ReadDword(PersonalizeKey, "SystemUsesLightTheme") == 1;
            colors = new(light ? Light : Dark);
            var fill = accent ?? ReadAccent(light);
            colors["Accent"] = fill;
            colors["OnAccent"] = Luminance(fill) > 0.5 ? 0x000000u : 0xFFFFFFu;
        }
        if (_applied && light == IsLight && hc == IsHighContrast && Same(colors, _current)) return false;

        IsLight = light;
        IsHighContrast = hc;
        _current = colors;
        _applied = true;

        var res = Application.Current.Resources;
        foreach (var (name, rgb) in colors) res[name] = Brush(rgb);
        return true;
    }

    static bool Same(Dictionary<string, uint> a, Dictionary<string, uint> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (name, rgb) in a)
            if (!b.TryGetValue(name, out var other) || other != rgb) return false;
        return true;
    }

    /// <summary>
    /// Windows 11 checkboxes use a lighter accent shade in dark mode and a darker one in light mode.
    /// AccentPalette holds 8 RGBA entries: Light3, Light2, Light1, Accent, Dark1, Dark2, Dark3, (unused).
    /// </summary>
    static uint ReadAccent(bool light)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AccentKey);
            if (key?.GetValue("AccentPalette") is byte[] p && p.Length >= 32)
            {
                var i = (light ? 4 : 1) * 4; // Dark1 : Light2
                return (uint)(p[i] << 16 | p[i + 1] << 8 | p[i + 2]);
            }
        }
        catch { /* fall through */ }

        // Older builds: base accent only (DWORD 0xAABBGGRR); shade it ourselves.
        if (ReadDword(DwmKey, "AccentColor") is int abgr)
        {
            var rgb = (uint)((abgr & 0xFF) << 16 | (abgr >> 8 & 0xFF) << 8 | (abgr >> 16 & 0xFF));
            return light ? Mix(rgb, 0x000000, 0.2) : Mix(rgb, 0xFFFFFF, 0.45);
        }
        return light ? 0x005FB8u : 0x60CDFFu; // Windows default blue
    }

    static int? ReadDword(string path, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            return key?.GetValue(name) as int?;
        }
        catch { return null; }
    }

    static SolidColorBrush Brush(uint rgb)
    {
        var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        b.Freeze();
        return b;
    }

    static uint Mix(uint a, uint b, double t)
    {
        uint Ch(int shift) => (uint)Math.Round(((a >> shift) & 0xFF) * (1 - t) + ((b >> shift) & 0xFF) * t);
        return Ch(16) << 16 | Ch(8) << 8 | Ch(0);
    }

    static double Luminance(uint rgb)
    {
        static double Lin(uint c) { var s = c / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(rgb >> 16 & 0xFF) + 0.7152 * Lin(rgb >> 8 & 0xFF) + 0.0722 * Lin(rgb & 0xFF);
    }
}
