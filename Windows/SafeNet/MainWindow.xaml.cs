using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Interop;

namespace SafeNet;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 4096
    };

    private readonly CancellationTokenSource closing = new();
    private bool canClose;
    private Display display = new(null, null, "Ещё не запускалась", "—", true);

    public MainWindow()
    {
        InitializeComponent();
        DataContext = display;
    }

    internal void Open(bool checkTab = false)
    {
        if (checkTab)
            PanelTabs.SelectedIndex = 1;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    internal void AllowClose() => canClose = true;

    private async void CheckIp(object sender, RoutedEventArgs e)
    {
        if (!display.CanCheck)
            return;

        var token = closing.Token;
        UpdateDisplay(new(null, null, "Проверяем IP…", display.CheckedAt, false), "Проверяем IP…");
        try
        {
            var result = await NetworkProbe.CheckAsync(Http, token);
            token.ThrowIfCancellationRequested();
            UpdateDisplay(new(result.Address.ToString(), CountryName(result.Country), "Ответ получен", Timestamp(), true),
                          "Ответ получен");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // SafeNet is exiting.
        }
        catch (OperationCanceledException)
        {
            FailCheck("Сервис не ответил вовремя. Повтори проверку.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or FormatException)
        {
            if (!token.IsCancellationRequested)
                FailCheck("Не удалось получить IP. Проверь подключение и попробуй ещё раз.");
        }
    }

    private void CopyAddress(object sender, RoutedEventArgs e)
    {
        if (display.Ip is not string ip)
            return;

        try
        {
            Clipboard.SetText(ip);
            UpdateDisplay(display with { Notice = "IP скопирован" }, "IP скопирован");
        }
        catch (ExternalException)
        {
            UpdateDisplay(display with { Notice = "Буфер обмена занят. Попробуй ещё раз." },
                          "Буфер обмена занят. Попробуй ещё раз.");
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowsTheme.EnableSystemTitleBarTheme(new WindowInteropHelper(this).Handle);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!canClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        closing.Cancel();
        closing.Dispose();
        base.OnClosed(e);
    }

    private static string Timestamp() => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string? CountryName(string? code)
    {
        if (code is null)
            return null;

        try
        {
            var region = new RegionInfo(code);
            return $"{region.DisplayName} · {code}";
        }
        catch (ArgumentException)
        {
            return code;
        }
    }

    private void FailCheck(string message) =>
        UpdateDisplay(new(null, null, message, Timestamp(), true), message);

    private void UpdateDisplay(Display next, string announcement)
    {
        display = next;
        DataContext = next;
        if (!IsVisible || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;

        var liveRegion = PanelTabs.SelectedIndex == 0 ? OverviewNotice : CheckNotice;
        AutomationProperties.SetName(liveRegion, announcement);
        UIElementAutomationPeer.CreatePeerForElement(liveRegion)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed record Display(string? Ip, string? Location, string Status, string CheckedAt, bool CanCheck,
                                  string Notice = "")
    {
        public bool HasAddress => Ip is not null;
        public string Address => Ip ?? (CanCheck ? (CheckedAt == "—" ? "IP не проверен" : "IP недоступен") : "Проверка…");
        public string Result => Ip ?? "—";
        public string Country => Location ?? (HasAddress ? "Страна не определена" : "Страна —");
    }
}
