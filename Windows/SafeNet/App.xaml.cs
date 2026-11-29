using System.Drawing;
using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace SafeNet;

public partial class App : Application
{
    private Forms.NotifyIcon? tray;
    private Forms.ContextMenuStrip? trayMenu;
    private Icon? trayIcon;
    private MainWindow? panel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        WindowsTheme.Apply(Resources);
        SystemEvents.UserPreferenceChanged += RefreshTheme;

        panel = new MainWindow();
        MainWindow = panel;
        using var stream = typeof(App).Assembly.GetManifestResourceStream("SafeNet.Assets.SafeNet.ico")!;
        trayIcon = new Icon(stream, 32, 32);
        trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("Открыть панель", null, (_, _) => panel.Open());
        trayMenu.Items.Add("Проверка", null, (_, _) => panel.Open(checkTab: true));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("Выйти из SafeNet", null, (_, _) => Quit());
        tray = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "SafeNet · защита в разработке",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                panel.Open();
        };
        panel.Open();
    }

    private void Quit()
    {
        panel?.AllowClose();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        panel?.AllowClose();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= RefreshTheme;
        tray?.Dispose();
        trayMenu?.Dispose();
        trayIcon?.Dispose();
        base.OnExit(e);
    }

    private void RefreshTheme(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            WindowsTheme.Apply(Resources);
            panel?.ApplyCaptionMaterial();
        });
    }
}
