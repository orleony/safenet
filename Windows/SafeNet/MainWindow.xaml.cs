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
using System.Windows.Interop;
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
        UpdateDisplay(display with { Report = null, Confirmed = null, Status = message, Checking = true, Notice = "" });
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
        return refresh.RunAsync(token => RunDiagnosticsAsync(snapshot, deep, token),
            result => PublishDiagnostics(result, snapshot, announce, deep));
    }

    private async Task<DiagnosticsSnapshot> RunDiagnosticsAsync(SafeNetSettings snapshot, bool deep, CancellationToken token)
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
        return await DiagnosticsProbe.CheckAsync(Http, snapshot, deep, token);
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
            NetworkStatus = NetworkDescription(result.Network),
            DnsStatus = result.DnsStatus,
            Ipv6Status = result.Ipv6 is { } ipv6 ? ProviderText(ipv6) : "—",
            RouteStatus = result.Routes.Count == 0 ? "—" : $"{result.Routes.Count(row => row.Value.Observation is not null)} из {result.Routes.Count} ответили",
            CheckRows = deep || display.CheckRows.Count == 0 ? FormatDiagnostics(result) : display.CheckRows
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

    private static IReadOnlyList<DiagnosticRow> FormatDiagnostics(DiagnosticsSnapshot result)
    {
        var rows = result.Services.Select(row => new DiagnosticRow(row.Key, ProviderText(row.Value))).ToList();
        rows.AddRange(result.Geo.Select(row => new DiagnosticRow($"Страна · {row.Key}", ProviderText(row.Value))));
        if (result.Ipv6 is { } ipv6)
            rows.Add(new DiagnosticRow("IPv6", ProviderText(ipv6)));
        rows.Add(new DiagnosticRow("DNS", result.DnsStatus));
        rows.AddRange(result.Network.DnsServers.Select(server =>
            new DiagnosticRow(server.AdapterName, server.Address + (server.IsTunnel ? " · туннель" : ""))));
        rows.AddRange(result.Routes.Select(row => new DiagnosticRow(row.Key, ProviderText(row.Value))));
        return rows;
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
        ApplyCaptionMaterial();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!canClose)
        {
            e.Cancel = true;
            Hide();
            if (!HasRules)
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

        var liveRegion = ReferenceEquals(PanelTabs.SelectedItem, CheckTab) ? CheckNotice : OverviewNotice;
        AutomationProperties.SetName(liveRegion, announcement);
        UIElementAutomationPeer.CreatePeerForElement(liveRegion)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed record DiagnosticRow(string Label, string Value);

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
        public string StatusBrush { get; init; } = "SecondaryText";
        public bool Paused { get; init; }
        public bool HasFrozen { get; init; }
        public string PauseLabel => Paused ? "Возобновить" : "Пауза";
        public string NetworkStatus { get; init; } = "—";
        public string DnsStatus { get; init; } = "—";
        public string Ipv6Status { get; init; } = "—";
        public string RouteStatus { get; init; } = "—";
        public IReadOnlyList<DiagnosticRow> CheckRows { get; init; } = [];
        public string? Ip => Confirmed?.Address.ToString();
        public bool HasAddress => Ip is not null;
        public bool CanCheck => !Checking;
        public string Address => Ip ?? (Checking ? "Проверяем IP…" : Report?.HasDifferentRoutes == true ? "Разные IP" : "IP недоступен");
        public string Country => CountryName(Confirmed?.Country) ?? (HasAddress ? "Страна не определена" : "Страна —");
    }
}
