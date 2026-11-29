using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace SafeNet;

internal static class WindowsTheme
{
    internal static void Apply(ResourceDictionary resources)
    {
        var dark = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
        var highContrast = SystemParameters.HighContrast;

        void Set(string key, string light, string darkValue, Color systemColor)
        {
            var color = highContrast ? systemColor : (Color)ColorConverter.ConvertFromString(dark ? darkValue : light);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }

        Set("Canvas", "#FBFBFD", "#101010", SystemColors.WindowColor);
        Set("Header", "#F0F0F5", "#181818", SystemColors.WindowColor);
        Set("Surface", "#F0F0F5", "#1B1B1B", SystemColors.WindowColor);
        Set("PrimaryText", "#1D1D1F", "#F4F4F2", SystemColors.WindowTextColor);
        Set("SecondaryText", "#636366", "#AAA9A6", SystemColors.WindowTextColor);
        Set("Hairline", "#DCDCE4", "#343434", SystemColors.WindowTextColor);
        Set("Accent", "#0071E3", "#4C9AFF", SystemColors.HighlightColor);
        Set("AccentText", "#005DBB", "#8FBBFF", SystemColors.HighlightTextColor);
        Set("AccentFill", "#E3EEFF", "#22314A", SystemColors.HighlightColor);
        Set("AccentStroke", "#BECFEA", "#32466B", SystemColors.HighlightColor);
        Set("ButtonFill", "#ECECF1", "#262626", SystemColors.WindowColor);
        Set("Pending", "#8D5300", "#FFB454", SystemColors.WindowTextColor);

        var halo = new RadialGradientBrush(
            highContrast ? Colors.Transparent : Color.FromArgb(dark ? (byte)38 : (byte)20, 76, 154, 255),
            Colors.Transparent);
        halo.Freeze();
        resources["StatusHalo"] = halo;
    }

    internal static void EnableSystemTitleBarTheme(nint handle)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            const int useImmersiveDarkMode = 20;
            int enabled = 1;
            _ = DwmSetWindowAttribute(handle, useImmersiveDarkMode, ref enabled, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
