using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace SafeNet;

public partial class TrayPopup : Window
{
    private const uint MoveOnly = 0x0001 | 0x0004 | 0x0010;
    private readonly MainWindow panel;
    private ContextMenu? pauseMenu;

    internal TrayPopup(MainWindow panel)
    {
        this.panel = panel;
        InitializeComponent();
        SetBinding(DataContextProperty, new Binding(nameof(DataContext)) { Source = panel });
        SetBinding(FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = panel });
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                panel.ResetCloseConfirmation();
            panel.SetQuickMenuVisible(IsVisible);
        };
    }

    internal void OpenAtCursor()
    {
        if (IsVisible)
        {
            Activate();
            return;
        }

        var cursor = Forms.Cursor.Position;
        var area = Forms.Screen.FromPoint(cursor).WorkingArea;
        Opacity = 0;
        Show();
        var handle = new WindowInteropHelper(this).Handle;
        // First move the HWND to the chosen display, so WPF can lay out for its DPI.
        _ = SetWindowPos(handle, 0, area.Left + area.Width / 2, area.Top + area.Height / 2, 0, 0, MoveOnly);
        var dpi = VisualTreeHelper.GetDpi(this);
        MaxHeight = Math.Max(150, area.Height / dpi.DpiScaleY - 16);
        UpdateLayout();

        if (GetWindowRect(handle, out var rect))
        {
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            int gap = Math.Max(6, (int)Math.Round(8 * dpi.DpiScaleY));
            var position = TrayPlacement.Place(area, cursor, new System.Drawing.Size(width, height), gap);
            _ = SetWindowPos(handle, 0, position.X, position.Y, 0, 0, MoveOnly);
        }

        Opacity = 1;
        WindowMotion.FadeIn(this, 0.72);
        Activate();
        OpenButton.Focus();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible && !IsActive && pauseMenu?.IsOpen != true)
                Hide();
        });
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void OpenPanel(object sender, RoutedEventArgs e)
    {
        Hide();
        panel.Open();
    }

    private void PauseOrResume(object sender, RoutedEventArgs e)
    {
        if (panel.IsPaused)
        {
            panel.ResumeProtection();
            return;
        }

        pauseMenu = new ContextMenu { PlacementTarget = PauseButton };
        pauseMenu.SetResourceReference(StyleProperty, "SafeNetPopupMenu");
        AddChoice($"{panel.DefaultPauseMinutes} мин (по умолчанию)", TimeSpan.FromMinutes(panel.DefaultPauseMinutes));
        AddChoice("5 мин", TimeSpan.FromMinutes(5));
        AddChoice("15 мин", TimeSpan.FromMinutes(15));
        AddChoice("1 час", TimeSpan.FromHours(1));
        AddChoice("До перезапуска", null);
        pauseMenu.IsOpen = true;
    }

    private void AddChoice(string label, TimeSpan? pause)
    {
        var item = new MenuItem { Header = label };
        item.SetResourceReference(StyleProperty, "SafeNetPopupMenuItem");
        item.Click += (_, _) => panel.PauseProtection(pause);
        pauseMenu!.Items.Add(item);
    }

    private void AllowAddress(object sender, RoutedEventArgs e) => panel.AllowCurrentAddress();
    private void AllowCountry(object sender, RoutedEventArgs e) => panel.AllowCurrentCountry();
    private void Extend(object sender, RoutedEventArgs e) => panel.ExtendCurrentFreeze();
    private void CloseFrozen(object sender, RoutedEventArgs e) => panel.ConfirmCloseFrozen((Button)sender);
    private void Quit(object sender, RoutedEventArgs e) => ((App)Application.Current).Quit();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out NativeRect rect);
}
