using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;

namespace SafeNet;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = NetworkProbe.CreateClient();
    private readonly IpRefresh refresh = new();
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer settle = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool canClose;
    private Display display = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = display;
        poll.Tick += async (_, _) =>
        {
            if (!settle.IsEnabled)
                await RefreshIpAsync();
        };
        settle.Tick += async (_, _) =>
        {
            settle.Stop();
            await RefreshIpAsync();
        };
        NetworkChange.NetworkAddressChanged += NetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
    }

    internal void Open(bool checkTab = false)
    {
        if (checkTab)
            PanelTabs.SelectedIndex = 1;
        if (!IsVisible)
        {
            Show();
            poll.Start();
            _ = RefreshIpAsync();
        }
        if (WindowState == WindowState.Minimized)
            SystemCommands.RestoreWindow(this);
        Activate();
    }

    internal void AllowClose() => canClose = true;

    internal void ApplyCaptionMaterial()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == nint.Zero)
            return;

        var glass = WindowsTheme.TryEnableCaptionBackdrop(handle);
        WindowChrome.GetWindowChrome(this).GlassFrameThickness = glass ? new Thickness(0, 46, 0, 0) : new Thickness(0);
        CaptionBand.SetResourceReference(Border.BackgroundProperty, glass ? "CaptionTint" : "CaptionSolid");
    }

    private void Minimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeOrRestore(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void ClosePanel(object sender, RoutedEventArgs e) => Close();

    private async void CheckIp(object sender, RoutedEventArgs e) => await RefreshIpAsync(announce: true);

    private void NetworkChanged(object? sender, EventArgs e)
    {
        // Windows can emit several interface events while the VPN route is being installed.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!IsVisible || canClose)
                return;

            refresh.Cancel();
            settle.Stop();
            UpdateDisplay(display with { Report = null, Status = "Сеть изменилась. Проверяем IP…", Checking = true, Notice = "" });
            settle.Start();
        });
    }

    private Task RefreshIpAsync(bool announce = false)
    {
        if (!IsVisible || canClose || refresh.IsRunning)
            return Task.CompletedTask;

        var status = display.Checking ? display.Status : "Проверяем IP…";
        UpdateDisplay(display with { Status = status, Checking = true, Notice = "" }, announce ? status : null);
        return refresh.RunAsync(token => NetworkProbe.CheckAsync(Http, token),
            report =>
            {
                var message = report switch
                {
                    { HasDifferentRoutes: true } => "Сервисы видят разные IP. Подробности во вкладке «Проверка».",
                    { HasMixedAddressFamilies: true } => "Сервисы видят IPv4 и IPv6. Оба адреса показаны во вкладке «Проверка».",
                    { CountryIs.Observation: null, Cloudflare.Observation: null } =>
                        "Сервисы не вернули IP. Проверка повторится автоматически.",
                    { CountryIs.Observation: null } or { Cloudflare.Observation: null } => "IP получен от одного из двух сервисов",
                    _ => "Проверка завершена"
                };
                UpdateDisplay(new Display(report, Timestamp(), message), announce ? message : null);
            });
    }

    private void CopyAddress(object sender, RoutedEventArgs e)
    {
        if (display.Ip is not string ip)
            return;

        var message = "IP скопирован";
        try
        {
            Clipboard.SetText(ip);
        }
        catch (ExternalException)
        {
            message = "Буфер обмена занят. Попробуй ещё раз.";
        }
        UpdateDisplay(display with { Notice = message }, message);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyCaptionMaterial();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!canClose)
        {
            e.Cancel = true;
            StopChecking();
            UpdateDisplay(new Display());
            Hide();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        NetworkChange.NetworkAddressChanged -= NetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        StopChecking();
        base.OnClosed(e);
    }

    private void StopChecking()
    {
        poll.Stop();
        settle.Stop();
        refresh.Cancel();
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

    private void UpdateDisplay(Display next, string? announcement = null)
    {
        display = next;
        DataContext = next;
        if (announcement is null || !IsVisible || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;

        var liveRegion = PanelTabs.SelectedIndex == 0 ? OverviewNotice : CheckNotice;
        AutomationProperties.SetName(liveRegion, announcement);
        UIElementAutomationPeer.CreatePeerForElement(liveRegion)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed record Display(NetworkReport? Report = null, string CheckedAt = "—", string Status = "Ещё не запускалась",
                                  bool Checking = false, string Notice = "")
    {
        public string? Ip => Report?.Preferred?.Address.ToString();
        public bool HasAddress => Ip is not null;
        public bool CanCheck => !Checking;
        public string Address
        {
            get
            {
                if (Ip is { } ip)
                    return ip;
                if (Checking)
                    return "Проверяем IP…";
                return Report?.HasDifferentRoutes == true ? "Разные IP" : "IP недоступен";
            }
        }

        public string Country => CountryName(Report?.Preferred?.Country) ?? (HasAddress ? "Страна не определена" : "Страна —");
        public string CountryIs => ProviderText(Report?.CountryIs);
        public string Cloudflare => ProviderText(Report?.Cloudflare);
        public string SourceSummary => Report is null ? "—"
            : $"{(Report.CountryIs.Observation is null ? 0 : 1) + (Report.Cloudflare.Observation is null ? 0 : 1)} из 2 вернули IP";

        private static string ProviderText(ProbeReading? reading)
        {
            if (reading?.Observation is not { } observation)
                return reading?.Error ?? "—";
            var country = CountryName(observation.Country);
            return country is null ? observation.Address.ToString() : $"{observation.Address}  ·  {country}";
        }
    }
}
