using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace SafeNet;

internal static class WindowsTheme
{
    internal static void Apply(ResourceDictionary resources)
    {
        var dark = ThemeSetting("AppsUseLightTheme") is 0;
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
        Set("CaptionTint", "#D8F0F0F5", "#D3181818", SystemColors.WindowColor);
        Set("CaptionClose", "#A4262C", "#B83138", SystemColors.HighlightColor);
        Set("CaptionCloseText", "#FFFFFF", "#FFFFFF", SystemColors.HighlightTextColor);

        var header = ((SolidColorBrush)resources["Header"]).Color;
        var top = highContrast ? header : (Color)ColorConverter.ConvertFromString(dark ? "#25262B" : "#F8F9FC");
        var caption = new LinearGradientBrush(top, header, 90);
        caption.Freeze();
        resources["CaptionSolid"] = caption;

        var halo = new RadialGradientBrush(
            highContrast ? Colors.Transparent : Color.FromArgb(dark ? (byte)38 : (byte)20, 76, 154, 255),
            Colors.Transparent);
        halo.Freeze();
        resources["StatusHalo"] = halo;
    }

    internal static bool TryEnableCaptionBackdrop(nint handle)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return false;

        const int useImmersiveDarkMode = 20;
        const int systemBackdropType = 38;
        const int noBackdrop = 1;
        const int desktopAcrylic = 3;
        bool useGlass = !SystemParameters.HighContrast && ThemeSetting("EnableTransparency") is not 0;
        int dark = ThemeSetting("AppsUseLightTheme") is 0 ? 1 : 0;
        int backdrop = useGlass ? desktopAcrylic : noBackdrop;
        _ = DwmSetWindowAttribute(handle, useImmersiveDarkMode, ref dark, sizeof(int));
        return DwmSetWindowAttribute(handle, systemBackdropType, ref backdrop, sizeof(int)) >= 0 && useGlass;
    }

    private static object? ThemeSetting(string name) =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, 1);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
