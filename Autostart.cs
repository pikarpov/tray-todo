using System;
using Microsoft.Win32;

namespace TrayTodo;

/// <summary>Per-user "start with Windows" via HKCU\...\Run (no admin needed).</summary>
static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "TrayTodo";

    static string Command => $"\"{Environment.ProcessPath}\" --background";

    static string? Current()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    public static bool IsEnabled => Current() != null;

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, Command);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>If enabled but pointing at an old exe location, re-point it here.</summary>
    public static void RefreshPath()
    {
        var current = Current();
        if (current != null && !string.Equals(current, Command, StringComparison.OrdinalIgnoreCase))
            Set(true);
    }
}
