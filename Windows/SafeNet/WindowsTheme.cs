using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace SafeNet;

internal static class WindowsTheme
{
    internal static void Apply(ResourceDictionary resources, SafeNetSettings settings)
    {
        var dark = settings.Theme == "dark" || (settings.Theme == "system" && ThemeSetting("AppsUseLightTheme") is 0);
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
        Set("PopoverSurface", "#FCFBFBFD", "#FC1B1B1B", SystemColors.WindowColor);
        Set("PrimaryText", "#1D1D1F", "#F4F4F2", SystemColors.WindowTextColor);
        Set("PopupSelectionText", "#1D1D1F", "#F4F4F2", SystemColors.HighlightTextColor);
        Set("SecondaryText", "#636366", "#AAA9A6", SystemColors.WindowTextColor);
        Set("Hairline", "#DCDCE4", "#343434", SystemColors.WindowTextColor);
        var accent = SelectAccent(settings.Accent, dark);
        var canvas = ((SolidColorBrush)resources["Canvas"]).Color;
        var ink = ((SolidColorBrush)resources["PrimaryText"]).Color;
        Color accentText = Blend(accent, ink, dark ? 0.46 : 0.36);
        Set("Accent", accent.ToString(), accent.ToString(), SystemColors.HighlightColor);
        Set("AccentText", accentText.ToString(), accentText.ToString(), SystemColors.HighlightTextColor);
        Set("AccentFill", Blend(accent, canvas, 0.84).ToString(), Blend(accent, canvas, 0.84).ToString(), SystemColors.HighlightColor);
        Set("AccentStroke", Blend(accent, canvas, 0.62).ToString(), Blend(accent, canvas, 0.62).ToString(), SystemColors.HighlightColor);
        Set("ButtonFill", "#ECECF1", "#262626", SystemColors.WindowColor);
        Set("Pending", "#8D5300", "#FFB454", SystemColors.WindowTextColor);
        Set("Active", "#257648", "#54D6A1", SystemColors.WindowTextColor);
        Set("Danger", "#A9262D", "#FF7777", SystemColors.WindowTextColor);
        Set("FreezeSurface", "#FFF4E4", "#30271A", SystemColors.WindowColor);
        Set("FreezeStroke", "#E5BC87", "#624B2D", SystemColors.WindowTextColor);
        Set("DangerFill", "#FCEBED", "#392323", SystemColors.WindowColor);
        Set("DangerStroke", "#EDC2C5", "#654044", SystemColors.WindowTextColor);
        Set("CaptionTint", "#D8F0F0F5", "#D3181818", SystemColors.WindowColor);
        Set("CaptionClose", "#A4262C", "#B83138", SystemColors.HighlightColor);
        Set("CaptionCloseText", "#FFFFFF", "#FFFFFF", SystemColors.HighlightTextColor);

        var header = ((SolidColorBrush)resources["Header"]).Color;
        var top = highContrast ? header : (Color)ColorConverter.ConvertFromString(dark ? "#25262B" : "#F8F9FC");
        var caption = new LinearGradientBrush(top, header, 90);
        caption.Freeze();
        resources["CaptionSolid"] = caption;

        void SetHalo(string key, Color color, byte opacity)
        {
            var start = highContrast ? Colors.Transparent : Color.FromArgb(opacity, color.R, color.G, color.B);
            var end = Color.FromArgb(0, color.R, color.G, color.B);
            var halo = new RadialGradientBrush(start, end);
            halo.Freeze();
            resources[key] = halo;
        }

        SetHalo("StatusHalo", accent, dark ? (byte)30 : (byte)18);
        SetHalo("StatusHaloActive", ((SolidColorBrush)resources["Active"]).Color, dark ? (byte)45 : (byte)24);
        SetHalo("StatusHaloPending", ((SolidColorBrush)resources["Pending"]).Color, dark ? (byte)42 : (byte)22);
        SetHalo("StatusHaloDanger", ((SolidColorBrush)resources["Danger"]).Color, dark ? (byte)40 : (byte)21);
    }

    internal static bool TryEnableCaptionBackdrop(nint handle, SafeNetSettings settings)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return false;

        const int useImmersiveDarkMode = 20;
        const int systemBackdropType = 38;
        const int noBackdrop = 1;
        const int desktopAcrylic = 3;
        bool useGlass = !SystemParameters.HighContrast && ThemeSetting("EnableTransparency") is not 0;
        int dark = settings.Theme == "dark" || (settings.Theme == "system" && ThemeSetting("AppsUseLightTheme") is 0) ? 1 : 0;
        int backdrop = useGlass ? desktopAcrylic : noBackdrop;
        _ = DwmSetWindowAttribute(handle, useImmersiveDarkMode, ref dark, sizeof(int));
        return DwmSetWindowAttribute(handle, systemBackdropType, ref backdrop, sizeof(int)) >= 0 && useGlass;
    }

    private static object? ThemeSetting(string name) =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, 1);

    private static Color SelectAccent(string name, bool dark)
    {
        if (name.Length == 7 && name[0] == '#' && name.AsSpan(1).ToString().All(Uri.IsHexDigit))
            return (Color)ColorConverter.ConvertFromString(name);

        string hex = name switch
        {
            "violet" => dark ? "#8B7BFF" : "#6A55E0",
            "orange" => dark ? "#FF8A4C" : "#C4560F",
            "pink" => dark ? "#FF5C9A" : "#D6246E",
            "neutral" => dark ? "#DEDEDB" : "#3A3A3C",
            _ => dark ? "#4C9AFF" : "#0071E3"
        };
        return (Color)ColorConverter.ConvertFromString(hex);
    }

    private static Color Blend(Color first, Color second, double weight)
    {
        byte Mix(byte left, byte right) => (byte)Math.Round(left * (1 - weight) + right * weight);
        return Color.FromRgb(Mix(first.R, second.R), Mix(first.G, second.G), Mix(first.B, second.B));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
