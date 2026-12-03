using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SafeNet;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = NetworkProbe.CreateClient();
    private readonly IpRefresh refresh = new();
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer settle = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool canClose;
    private Display display = new();

    internal MainWindow(SettingsStore store)
    {
        this.store = store;
        journal = new JournalStore(store.DirectoryPath);
        settings = store.Load();
        if (!store.IsIsolated)
            settings = settings with { StartWithWindows = WindowsAutostart.IsEnabled };
        if (store.LoadError is { } error)
            display = display with { ConfigIssue = error };
        InitializeComponent();
        DataContext = display;
        InitializeProtection();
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
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                ResetCloseConfirmation();
        };
        PanelTabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, PanelTabs))
            {
                ResetCloseConfirmation();
                WindowMotion.FadeTabContent(PanelTabs);
            }
        };
    }

    internal void Open(bool checkTab = false)
    {
        if (checkTab)
            CheckTab.IsSelected = true;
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

        var glass = WindowsTheme.TryEnableCaptionBackdrop(handle, settings);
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

    private async void DeepCheck(object sender, RoutedEventArgs e) => await RefreshIpAsync(announce: true, deep: true);

    private void NetworkChanged(object? sender, EventArgs e) => _ = Dispatcher.InvokeAsync(QueueNetworkChange);

    private void QueueNetworkChange()
    {
        if (!ShouldPoll)
            return;

        refresh.Cancel();
        settle.Stop();
        DiagnosticsProbe.InvalidateCachedRoutes();
        protection.NetworkChanging();
        var message = "Сеть изменилась. Проверяем IP…";
        UpdateDisplay(display with
        {
            Report = null, Confirmed = null, Network = null, HasPublicIpv6 = false,
            NetworkStatus = "—", DnsStatus = "—", Ipv6Status = "—", RouteStatus = "—",
            CheckGroups = [],
            Status = message, Checking = true, Notice = ""
        });
        NetworksPanel.SetNetwork(null, message);
        settle.Start();
        ShowProtection();
    }

    private Task RefreshIpAsync(bool announce = false, bool deep = false)
    {
        if (!ShouldPoll || refresh.IsRunning)
            return Task.CompletedTask;

        var status = display.Checking ? display.Status : "Проверяем IP…";
        var snapshot = settings;
        UpdateDisplay(display with { Status = status, Checking = true, Notice = "" }, announce ? status : null);
        return refresh.RunAsync(token => RunDiagnosticsAsync(snapshot, deep, announce, token),
            result => PublishDiagnostics(result, snapshot, announce, deep));
    }

    private async Task<DiagnosticsSnapshot> RunDiagnosticsAsync(SafeNetSettings snapshot, bool deep, bool forceFull,
        CancellationToken token)
    {
        // Test settings are always isolated from the user's default protection configuration.
        if (store.IsIsolated && (Environment.GetEnvironmentVariable("SAFENET_FAKE_IP") is not null
                || Environment.GetEnvironmentVariable("SAFENET_FAKE_OFFLINE") == "1"))
        {
            bool offline = Environment.GetEnvironmentVariable("SAFENET_FAKE_OFFLINE") == "1";
            string[] parts = (Environment.GetEnvironmentVariable("SAFENET_FAKE_IP") ?? "").Split(',', 2);
            IpObservation? item = !offline && IPAddress.TryParse(parts[0], out var address)
                ? new IpObservation(address, parts.Length > 1 ? parts[1].ToUpperInvariant() : null) : null;
            var fake = new ProbeReading(item, item is null ? "Нет сети" : null);
            var report = new NetworkReport(fake, fake);
            var network = DiagnosticsProbe.ReadNetwork();
            var reading = new ProtectionReading(!offline,
                item is null ? [] : Enumerable.Repeat(item, snapshot.MinimumAgreement).ToArray(), null, false, false,
                new Dictionary<string, IpObservation?>());
            return new DiagnosticsSnapshot(report, reading, network,
                new Dictionary<string, ProbeReading> { ["Тестовый ответ"] = fake }, null,
                new Dictionary<string, ProbeReading>(), DateTimeOffset.Now, "Тестовый режим");
        }
        return await DiagnosticsProbe.CheckAsync(Http, snapshot, deep, token, forceFull: forceFull);
    }

    private void PublishDiagnostics(DiagnosticsSnapshot result, SafeNetSettings snapshot, bool announce, bool deep)
    {
        protection.UpdateNetwork(result.Protection);
        var address = DiagnosticsProbe.UniqueAddressWithQuorum(result.Protection.External, snapshot.MinimumAgreement);
        var confirmed = result.Protection.External.FirstOrDefault(answer => answer.Address.Equals(address));
        var message = !result.Protection.Online ? "Нет подключения к сети"
            : confirmed is not null ? "Внешний IP подтверждён"
            : result.Report.HasDifferentRoutes ? "Сервисы видят разные IP. Подробности во вкладке «Проверка»."
            : result.Protection.External.Count > 0 ? "Не хватает совпадающих ответов для подтверждения IP"
            : "Сервисы не вернули IP. Проверка повторится автоматически.";
        var update = display with
        {
            Report = result.Report, Confirmed = confirmed, CheckedAt = TimeZoneInfo.ConvertTime(result.CheckedAt, Timezone).ToString("HH:mm:ss"),
            Status = message, Checking = false, Notice = "",
            Network = result.Network,
            HasPublicIpv6 = result.Ipv6?.Observation is not null || result.Protection.Ipv6 is not null,
            NetworkStatus = NetworkDescription(result.Network),
            DnsStatus = result.DnsStatus,
            Ipv6Status = result.Ipv6 is { } ipv6 ? ProviderText(ipv6) : "—",
            RouteStatus = result.Routes.Count == 0 ? "—" : $"{result.Routes.Count(row => row.Value.Observation is not null)} из {result.Routes.Count} ответили",
            CheckGroups = deep || display.CheckGroups.Count == 0
                ? FormatDiagnostics(result, confirmed, message, snapshot.Dns) : display.CheckGroups
        };
        UpdateDisplay(update, announce ? message : null);
        var trusted = DiagnosticsProbe.CreateTrustedNetwork("Текущая сеть", result.Network);
        NetworksPanel.SetNetwork(trusted, update.NetworkStatus);
        ShowProtection();
    }

    private static string NetworkDescription(NetworkFacts network)
    {
        string? adapter = network.AdapterName;
        string? gateway = network.Gateway;
        if (!network.Online)
            return "Нет подключения";
        string transport = network.HasTunnel ? "Туннель обнаружен" : "Обычное подключение";
        return string.Join(" · ", new[] { adapter, gateway, transport, network.HasProxy ? "Системный прокси" : null }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static IReadOnlyList<DiagnosticGroup> FormatDiagnostics(DiagnosticsSnapshot result,
        IpObservation? confirmed, string message, DnsMode dnsMode)
    {
        static DiagnosticRow Read(string label, ProbeReading reading) =>
            new(label, ProviderText(reading), reading.Observation is not null);

        var addresses = result.Services.Select(row => Read(row.Key, row.Value)).ToList();
        string conclusion = confirmed is null ? message : $"{confirmed.Address} · {message}";
        addresses.Add(new DiagnosticRow("Итог", conclusion, confirmed is not null));
        var groups = new List<DiagnosticGroup> { new("Внешний IP · каждый сервис отдельно", addresses) };
        if (result.Geo.Count > 0)
            groups.Add(new DiagnosticGroup("Страна адреса · базы по порядку",
                result.Geo.Select(row => Read(row.Key, row.Value)).ToArray()));
        if (result.Ipv6 is { } ipv6)
            groups.Add(new DiagnosticGroup("IPv6", [Read("Публичный адрес", ipv6)]));

        bool dnsChecked = dnsMode != DnsMode.Off && result.Network.HasTunnel && result.Network.DnsServers.Count > 0;
        var dns = new List<DiagnosticRow> { new("DNS", result.DnsStatus, dnsChecked && !result.Protection.DnsLeak) };
        dns.AddRange(result.Network.DnsServers.Select(server =>
            new DiagnosticRow(server.AdapterName, server.Address + (server.IsTunnel ? " · туннель" : ""), true)));
        groups.Add(new DiagnosticGroup("DNS", dns));
        if (result.Routes.Count > 0)
            groups.Add(new DiagnosticGroup("Маршруты до ИИ-сервисов",
                result.Routes.Select(row => Read(row.Key, row.Value)).ToArray()));
        return groups;
    }

    private static string ProviderText(ProbeReading? reading)
    {
        if (reading?.Observation is not { } info)
            return reading?.Error ?? "—";
        return CountryName(info.Country) is { } name ? $"{info.Address} · {name}" : info.Address.ToString();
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
        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        double workHeight = screen.WorkingArea.Height / VisualTreeHelper.GetDpi(this).DpiScaleY;
        Height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, workHeight));
        ApplyCaptionMaterial();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is >= Key.D1 and <= Key.D7)
        {
            PanelTabs.SelectedIndex = e.Key - Key.D1;
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!canClose)
        {
            e.Cancel = true;
            Hide();
            if (!ShouldPoll)
                StopChecking();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        NetworkChange.NetworkAddressChanged -= NetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        StopChecking();
        protectionClock.Stop();
        ResetCloseConfirmation();
        configDelay.Stop();
        configWatcher?.Dispose();
        StopUpdates();
        protection.Dispose();
        base.OnClosed(e);
    }

    private void StopChecking()
    {
        poll.Stop();
        settle.Stop();
        refresh.Cancel();
    }

    private static string? CountryName(string? code)
    {
        if (code is null)
            return null;
        return CountryNames.Name(code) is { } name ? $"{name} · {code}" : code;
    }

    private void UpdateDisplay(Display next, string? announcement = null)
    {
        display = next;
        DataContext = next;
        if (announcement is null || !IsVisible || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;

        var liveRegion = ReferenceEquals(PanelTabs.SelectedItem, CheckTab) ? CheckNotice : OverviewNotice;
        AutomationProperties.SetName(liveRegion, announcement);
        UIElementAutomationPeer.CreatePeerForElement(liveRegion)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed record DiagnosticRow(string Label, string Value, bool IsSuccess);
    private sealed record DiagnosticGroup(string Title, IReadOnlyList<DiagnosticRow> Rows);

    private sealed record Display
    {
        public NetworkReport? Report { get; init; }
        public IpObservation? Confirmed { get; init; }
        public string CheckedAt { get; init; } = "—";
        public string Status { get; init; } = "Ещё не запускалась";
        public bool Checking { get; init; }
        public string Notice { get; init; } = "";
        public string ConfigIssue { get; init; } = "";
        public string GuardStatus { get; init; } = "Нет защищаемых приложений";
        public string GuardDetail { get; init; } = "";
        public string FreezeCountdown { get; init; } = "";
        public bool HasCountdown => FreezeCountdown.Length > 0;
        public string StatusBrush { get; init; } = "SecondaryText";
        public bool Paused { get; init; }
        public bool HasFrozen { get; init; }
        public bool CanCloseFrozen { get; init; }
        public bool CanPause { get; init; }
        public bool NeedsAllowSetup { get; init; }
        public bool CanAllowCurrentCountry { get; init; }
        public string AllowedSummary { get; init; } = "";
        public string OverviewPauseLabel { get; init; } = "Пауза";
        public string PauseLabel => Paused ? "Возобновить" : "Пауза";
        public NetworkFacts? Network { get; init; }
        public bool HasPublicIpv6 { get; init; }
        public string NetworkStatus { get; init; } = "—";
        public string DnsStatus { get; init; } = "—";
        public string Ipv6Status { get; init; } = "—";
        public string RouteStatus { get; init; } = "—";
        public IReadOnlyList<DiagnosticGroup> CheckGroups { get; init; } = [];
        public string? Ip => Confirmed?.Address.ToString();
        public bool HasAddress => Ip is not null;
        public bool CanCheck => !Checking;
        public string Address => Ip ?? (Checking ? "Проверяем IP…" : Report?.HasDifferentRoutes == true ? "Разные IP" : "IP недоступен");
        public string Country => CountryName(Confirmed?.Country) ?? (HasAddress ? "Страна не определена" : "Страна —");
        public string NetworkFacts => string.Join(" · ", new[]
        {
            Country,
            Network?.HasTunnel == true ? "Туннель" : null,
            HasPublicIpv6 ? "IPv6" : null
        }.Where(part => part is not null));
    }
}
