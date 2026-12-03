using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace TrayTodo;

/// <summary>
/// Follows Settings → Accessibility → Text size (100–225%), which Windows applies to its own
/// flyouts but WPF ignores. Text grows; icons keep their size; the popup grows by half as much
/// so longer text still fits. Applied by swapping the font-size and row-alignment resources that
/// the XAML references via DynamicResource (defaults in App.xaml are 100%).
/// </summary>
static class TextSize
{
    const string AccessibilityKey = @"Software\Microsoft\Accessibility";

    public static double Scale { get; private set; } = 1;

    /// <summary>How much the popup grows: half as much as the text.</summary>
    public static double PopupScale => 1 + (Scale - 1) / 2;

    static bool _applied;

    /// <summary>Reads the setting and updates the resources if it changed. Returns true when it changed.</summary>
    /// <param name="force">Override the setting, 1.0–2.25 (screenshots).</param>
    public static bool Apply(double? force = null)
    {
        var scale = Math.Clamp(force ?? Read(), 1, 2.25);
        if (_applied ? scale == Scale : scale == 1) return false;
        Scale = scale;
        _applied = true;

        var res = Application.Current.Resources;
        res["FontBody"] = 14 * scale;
        res["FontTitle"] = 20 * scale;
        res["FontSmall"] = 12 * scale;

        // The checkbox, handle, "+" and delete button sit level with a task's first line, which
        // moves down by half the line's growth.
        var family = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var shift = Math.Round(family.LineSpacing * 14 * (scale - 1) / 2);
        res["CheckMargin"] = new Thickness(0, 8 + shift, 0, 0);
        res["GlyphMargin"] = new Thickness(0, 11 + shift, 0, 0);
        res["DelMargin"] = new Thickness(0, 5 + shift, 0, 0);
        // The smaller "since" label, centred on the same line.
        res["SinceMargin"] = new Thickness(6, 8 + Math.Round(family.LineSpacing * (scale - 1)), 0, 0);
        res["ChipHeight"] = Math.Round(30 * scale);
        res["CalCell"] = Math.Round(26 * scale);
        return true;
    }

    static double Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AccessibilityKey);
            return key?.GetValue("TextScaleFactor") is int percent ? percent / 100.0 : 1;
        }
        catch { return 1; }
    }
}
