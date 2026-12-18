using Microsoft.Win32;
using System;
using System.IO;
using System.Security;

namespace grzyClothTool.Helpers;

public enum AppAppearance
{
    System,
    Light,
    Dark
}

public static class ThemePreferences
{
    // An unset newer preference keeps an existing explicit Dark setting. Otherwise follow Windows.
    public static AppAppearance Parse(string saved, bool legacyDark) => saved switch
    {
        nameof(AppAppearance.Light) => AppAppearance.Light,
        nameof(AppAppearance.Dark) => AppAppearance.Dark,
        nameof(AppAppearance.System) => AppAppearance.System,
        _ => legacyDark ? AppAppearance.Dark : AppAppearance.System
    };

    public static bool IsDark(AppAppearance mode, bool systemIsDark) =>
        mode == AppAppearance.Dark || (mode == AppAppearance.System && systemIsDark);

    public static bool WindowsUsesDarkApps()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is int value && value == 0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
