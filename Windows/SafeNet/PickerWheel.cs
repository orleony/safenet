using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SafeNet;

public static class PickerWheel
{
    public static readonly DependencyProperty ScrollParentWhenClosedProperty = DependencyProperty.RegisterAttached(
        "ScrollParentWhenClosed", typeof(bool), typeof(PickerWheel),
        new PropertyMetadata(false, OnScrollParentWhenClosedChanged));

    public static bool GetScrollParentWhenClosed(DependencyObject target) =>
        (bool)target.GetValue(ScrollParentWhenClosedProperty);

    public static void SetScrollParentWhenClosed(DependencyObject target, bool value) =>
        target.SetValue(ScrollParentWhenClosedProperty, value);

    private static void OnScrollParentWhenClosedChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not ComboBox picker)
            return;

        if ((bool)e.NewValue)
            picker.PreviewMouseWheel += OnPreviewMouseWheel;
        else
            picker.PreviewMouseWheel -= OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var picker = (ComboBox)sender;
        if (picker.IsDropDownOpen)
            return;

        // The native wheel handler changes selection on a focused, closed picker.
        // Start a new bubbling event above the picker so the panel can scroll.
        e.Handled = true;
        if (VisualTreeHelper.GetParent(picker) is UIElement parent)
        {
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = Mouse.MouseWheelEvent
            });
        }
    }
}
