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
    private TrayPopup? quickMenu;
    private Mutex? instance;
    private bool ownsInstance;
    private readonly CancellationTokenSource stopping = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (ProtectionProcesses.TryRunWatchdog(e.Args) || WindowsUpdates.TryRunInstaller(e.Args)
            || WindowsUpdates.IsInstallInProgress(e.Args))
        {
            Shutdown();
            return;
        }
        var store = new SettingsStore();
        string pipe = CommandPipe.NameFor(store.DirectoryPath);
        instance = new Mutex(initiallyOwned: true, @"Local\" + pipe, out ownsInstance);
        if (!ownsInstance)
        {
            if (e.Args is not ["--background"])
                await CommandPipe.SendAsync(pipe, ["panel"]);
            Shutdown();
            return;
        }

        panel = new MainWindow(store);
        MainWindow = panel;
        SystemEvents.UserPreferenceChanged += RefreshTheme;
        using var stream = typeof(App).Assembly.GetManifestResourceStream("SafeNet.Assets.SafeNet.ico")!;
        trayIcon = new Icon(stream, 32, 32);
        trayMenu = new Forms.ContextMenuStrip();
        var status = trayMenu.Items.Add(panel.TraySummary);
        status.Enabled = false;
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("Открыть панель", null, (_, _) => panel.Open());
        trayMenu.Items.Add("Проверка", null, (_, _) => panel.Open(checkTab: true));
        var pause = trayMenu.Items.Add("Пауза", null, (_, _) => panel.ToggleProtectionPause());
        trayMenu.Items.Add("Пауза до перезапуска", null, (_, _) => panel.PauseProtection(null));
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("Выйти из SafeNet", null, (_, _) => Quit());
        trayMenu.Opening += (_, _) =>
        {
            status.Text = panel.TraySummary;
            pause.Text = panel.IsPaused ? "Возобновить" : "Пауза";
        };
        tray = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "SafeNet",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                OpenQuickMenu(toggle: true);
        };
        panel.TrayStatusChanged += text =>
        {
            string label = text.Length <= 63 ? text : text[..62] + "…";
            if (tray.Text != label)
                tray.Text = label;
        };
        if (!store.IsIsolated)
        {
            panel.Alert += (title, detail) =>
            {
                tray.BalloonTipTitle = title;
                tray.BalloonTipText = detail;
                tray.ShowBalloonTip(3000);
            };
        }

        panel.Start(background: e.Args is ["--background"]);
        _ = CommandPipe.ListenAsync(pipe, args => Dispatcher.InvokeAsync(() => panel.RunCommand(args)).Task, stopping.Token);
        WindowsUpdates.SignalReady(e.Args);
    }

    internal void OpenQuickMenu(bool toggle = false)
    {
        if (panel is null)
            return;

        quickMenu ??= new TrayPopup(panel);
        if (toggle && quickMenu.IsVisible)
            quickMenu.Hide();
        else
            quickMenu.OpenAtCursor();
    }

    internal void Quit()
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
        stopping.Cancel();
        stopping.Dispose();
        SystemEvents.UserPreferenceChanged -= RefreshTheme;
        tray?.Dispose();
        trayMenu?.Dispose();
        trayIcon?.Dispose();
        if (ownsInstance)
            instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }

    private void RefreshTheme(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() => panel?.ApplyPreferences());
    }
}
