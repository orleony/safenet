using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace SafeNet;

internal static class WindowMotion
{
    internal static void FadeIn(UIElement element, double initialOpacity)
    {
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
            return;

        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
        {
            From = initialOpacity,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    internal static void FadeTabContent(TabControl tabs)
    {
        if (tabs.IsLoaded && tabs.Template?.FindName("PART_SelectedContentHost", tabs) is ContentPresenter content)
            FadeIn(content, 0.78);
    }
}
