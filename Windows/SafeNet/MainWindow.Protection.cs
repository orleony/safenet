using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SafeNet;

public partial class MainWindow
{
    private readonly SettingsStore store;
    private readonly JournalStore journal;
    private readonly ProtectionEngine protection = new();
    private readonly DispatcherTimer protectionClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer configDelay = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer closeConfirmation = new() { Interval = TimeSpan.FromSeconds(4) };
    private FileSystemWatcher? configWatcher;
    private SafeNetSettings settings;
    private bool sleeping;
    private bool started;
    private bool quickMenuVisible;
    private Button? pendingCloseButton;

    internal event Action<string>? TrayStatusChanged;
    internal event Action<string, string>? Alert;

    private bool HasRules => settings.Apps.Any(rule => rule.Enabled);
    private bool ShouldPoll => started && !canClose && !sleeping && (IsVisible || HasRules || quickMenuVisible);

    private ProtectionTabs[] Sections => [AppsPanel, AllowedPanel, NetworksPanel, JournalPanel, SettingsPanel];

    private void InitializeProtection()
    {
        foreach (var section in Sections)
        {
            section.SetSettings(settings);
            section.SaveSettings += SaveSettings;
        }
        JournalPanel.SetJournal(DisplayJournal());
        JournalPanel.ClearJournalRequested += ClearJournal;
        InitializeUpdates();

        protection.Activity += RecordEvent;
        protection.ApplySettings(settings);
        closeConfirmation.Tick += (_, _) => ResetCloseConfirmation();
        protectionClock.Tick += (_, _) =>
        {
            bool wasPaused = protection.IsPaused;
            protection.Tick();
            if (wasPaused && !protection.IsPaused)
                QueueNetworkChange();
            ShowProtection();
            TryAutoInstall();
        };
        SystemEvents.PowerModeChanged += PowerChanged;
        ApplyPreferences();
        StartConfigWatch();
        ShowProtection();
    }

    internal void Start(bool background)
    {
        started = true;
        if (!background)
            Open();
        protectionClock.Start();
        StartUpdates();
        if (ShouldPoll)
        {
            poll.Start();
            _ = RefreshIpAsync();
        }
    }

    internal void SetQuickMenuVisible(bool visible)
    {
        quickMenuVisible = visible;
        if (ShouldPoll)
        {
            poll.Start();
            if (visible)
                _ = RefreshIpAsync();
        }
        else
            StopChecking();
    }

    internal void ApplyPreferences()
    {
        WindowsTheme.Apply(Application.Current.Resources, settings);
        FontFamily = new FontFamily(settings.FontStyle == "mono" ? "Consolas" : "Segoe UI Variable Text, Segoe UI");
        FontSize = settings.Density == "compact" ? 13 : 14;
        poll.Interval = TimeSpan.FromSeconds(HasRules ? settings.CheckIntervalSeconds : 15);
        ApplyCaptionMaterial();
    }

    private string? SaveSettings(SafeNetSettings desired)
    {
        if (SettingsStore.Validate(desired) is { } error)
            return error;
        bool changedAutostart = !store.IsIsolated && desired.StartWithWindows != settings.StartWithWindows;
        if (changedAutostart && WindowsAutostart.Set(desired.StartWithWindows) is { } autostartError)
            return autostartError;
        if (store.Save(desired) is { } saveError)
        {
            if (changedAutostart)
                _ = WindowsAutostart.Set(settings.StartWithWindows);
            return saveError;
        }

        ApplySettings(desired);
        return null;
    }

    private void ApplySettings(SafeNetSettings desired)
    {
        bool needsNewNetwork = !settings.TrustedNetworks.SequenceEqual(desired.TrustedNetworks)
            || settings.CheckIpv6 != desired.CheckIpv6 || settings.Dns != desired.Dns
            || settings.CheckRoutes != desired.CheckRoutes || settings.MinimumAgreement != desired.MinimumAgreement
            || !settings.IpServices.SequenceEqual(desired.IpServices, StringComparer.OrdinalIgnoreCase)
            || HasRules != desired.Apps.Any(app => app.Enabled);
        settings = desired;
        foreach (var section in Sections)
            section.SetSettings(settings);
        if (needsNewNetwork)
        {
            refresh.Cancel();
            DiagnosticsProbe.InvalidateCachedRoutes();
            protection.NetworkChanging();
        }
        protection.ApplySettings(settings);
        ApplyPreferences();
        JournalPanel.SetJournal(DisplayJournal());
        ShowUpdateChannel();
        ShowProtection();
        if (ShouldPoll)
        {
            poll.Start();
            if (needsNewNetwork)
            {
                _ = RefreshIpAsync();
            }
        }
        else
        {
            poll.Stop();
            refresh.Cancel();
        }
    }

    private void StartConfigWatch()
    {
        try
        {
            Directory.CreateDirectory(store.DirectoryPath);
            if (!File.Exists(store.FilePath) && store.LoadError is null)
                _ = store.Save(settings);
            configWatcher = new FileSystemWatcher(store.DirectoryPath, Path.GetFileName(store.FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            configDelay.Tick += (_, _) =>
            {
                configDelay.Stop();
                var desired = store.Load() with { StartWithWindows = settings.StartWithWindows };
                if (store.LoadError is { } error)
                {
                    UpdateDisplay(display with { ConfigIssue = error }, error);
                    return;
                }
                if (!SettingsStore.Equivalent(settings, desired))
                {
                    ApplySettings(desired);
                    UpdateDisplay(display with { ConfigIssue = "", Notice = "Настройки перечитаны" });
                }
                else if (display.ConfigIssue.Length != 0)
                    UpdateDisplay(display with { ConfigIssue = "" });
            };
            configWatcher.Changed += ConfigChanged;
            configWatcher.Created += ConfigChanged;
            configWatcher.Deleted += ConfigChanged;
            configWatcher.Renamed += ConfigChanged;
            configWatcher.EnableRaisingEvents = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateDisplay(display with { Notice = "SafeNet не может отслеживать файл настроек." });
        }
    }

    private void ConfigChanged(object sender, FileSystemEventArgs e)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (canClose)
                return;
            configDelay.Stop();
            configDelay.Start();
        });
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (canClose)
                return;
            if (e.Mode == PowerModes.Suspend)
            {
                sleeping = true;
                refresh.Cancel();
                settle.Stop();
                protection.NetworkChanging();
            }
            else if (e.Mode == PowerModes.Resume)
            {
                sleeping = false;
                QueueNetworkChange();
            }
        });
    }

    private void RecordEvent(ProtectionEvent entry)
    {
        journal.Append(new ProtectionJournalRow(entry.Time, entry.Kind, entry.App, entry.Detail));
        JournalPanel.SetJournal(DisplayJournal());
        if (entry.Kind is "frozen" or "closed" or "leak")
            Alert?.Invoke(string.IsNullOrEmpty(entry.App) ? "SafeNet" : entry.App, entry.Detail);
    }

    private IEnumerable<ProtectionJournalRow> DisplayJournal() => journal.Rows.Select(entry =>
        entry with { Timestamp = TimeZoneInfo.ConvertTime(entry.Timestamp, Timezone) });

    private TimeZoneInfo Timezone => settings.Timezone != "system"
        && TimeZoneInfo.TryFindSystemTimeZoneById(settings.Timezone, out var zone) ? zone : TimeZoneInfo.Local;

    private string? ClearJournal()
    {
        var error = journal.Clear();
        JournalPanel.SetJournal(DisplayJournal());
        return error;
    }

    private void ShowProtection()
    {
        var states = protection.Statuses;
        var frozen = states.Where(status => status.Phase is ProtectionPhase.Frozen or ProtectionPhase.FreezeFailed).ToArray();
        var first = frozen.OrderBy(status => status.Deadline ?? DateTimeOffset.MaxValue).FirstOrDefault();
        var failed = states.Any(status => status.Phase == ProtectionPhase.FreezeFailed);
        var closing = states.Any(status => status.Phase == ProtectionPhase.Closing);
        var closed = states.Any(status => status.Phase == ProtectionPhase.Closed);
        string title = protection.IsPaused ? "Защита на паузе"
            : failed ? "Не удалось заморозить приложение"
            : first is not null ? "Приложения заморожены"
            : closing ? "Закрываем приложения"
            : closed ? "Приложения закрыты"
            : !HasRules ? "Нет защищаемых приложений"
            : "Защита включена";

        string detail = first?.Detail ?? "";
        string countdown = "";
        if (first?.Deadline is { } deadline)
        {
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;
            countdown = $"{Math.Floor(remaining.TotalMinutes):00}:{remaining.Seconds:00}";
        }
        if (protection.IsPaused)
            detail = protection.PausedUntil is { } until
                ? $"До {TimeZoneInfo.ConvertTime(until, Timezone):HH:mm:ss}" : "До перезапуска SafeNet";

        bool needsAllowSetup = settings.Apps.Any(rule => rule.Enabled && !AllowRules.HasRules(rule.Allowed ?? settings.Allowed));
        bool needsSharedRules = !AllowRules.HasRules(settings.Allowed)
            && settings.Apps.Any(rule => rule.Enabled && rule.Allowed is null);
        bool canCloseFrozen = protection.CanCloseNow;
        if (!canCloseFrozen)
            ResetCloseConfirmation();
        var next = display with
        {
            GuardStatus = title,
            GuardDetail = detail,
            FreezeCountdown = countdown,
            Paused = protection.IsPaused,
            HasFrozen = first is not null,
            CanCloseFrozen = canCloseFrozen,
            CanPause = HasRules || protection.IsPaused,
            NeedsAllowSetup = needsAllowSetup,
            CanAllowCurrentCountry = needsSharedRules && display.Confirmed?.Country is { Length: 2 },
            AllowedSummary = AllowedSummary(),
            OverviewPauseLabel = protection.IsPaused ? "Возобновить" : $"Пауза · {settings.PauseMinutes} мин",
            StatusBrush = failed || closed ? "Danger"
                : first is not null || closing || protection.IsPaused ? "Pending" : HasRules ? "Active" : "SecondaryText"
        };
        if (next != display)
            UpdateDisplay(next);
        AppsPanel.SetAppStates(states.ToDictionary(status => status.Path, status => status.Detail, StringComparer.OrdinalIgnoreCase));

        string? fact = settings.TrayDisplay switch
        {
            "ip" => display.Ip,
            "country" => display.Confirmed?.Country,
            _ => null
        };
        TrayStatusChanged?.Invoke(fact is null ? $"SafeNet · {title}" : $"SafeNet · {fact}");
    }

    internal string TraySummary => display.GuardStatus + (display.Ip is { } ip ? $" · {ip}" : "");
    internal bool IsPaused => protection.IsPaused;
    internal int DefaultPauseMinutes => settings.PauseMinutes;

    private string AllowedSummary()
    {
        var entries = settings.Allowed.Split([' ', '\r', '\n', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
        var summary = entries.Length == 0 ? "Разрешено · общий список пуст"
            : "Разрешено · " + string.Join(", ", entries.Take(5)) + (entries.Length > 5 ? $" и ещё {entries.Length - 5}" : "");
        return settings.Apps.Any(rule => rule.Enabled && rule.Allowed is not null)
            ? summary + " · есть правила для отдельных приложений" : summary;
    }

    internal void ToggleProtectionPause()
    {
        if (protection.IsPaused)
            ResumeProtection();
        else
            PauseProtection(TimeSpan.FromMinutes(settings.PauseMinutes));
    }

    internal void PauseProtection(TimeSpan? duration)
    {
        protection.Pause(duration);
        ShowProtection();
    }

    internal void ResumeProtection()
    {
        protection.Resume();
        ShowProtection();
        QueueNetworkChange();
    }

    private void TogglePause(object sender, RoutedEventArgs e) => ToggleProtectionPause();

    internal void ExtendCurrentFreeze()
    {
        protection.Extend(TimeSpan.FromMinutes(1));
        ShowProtection();
    }

    internal void ConfirmCloseFrozen(Button button)
    {
        if (!protection.CanCloseNow)
            return;

        bool confirmed = ReferenceEquals(pendingCloseButton, button);
        ResetCloseConfirmation();
        if (confirmed)
        {
            protection.CloseNow();
            ShowProtection();
            return;
        }

        pendingCloseButton = button;
        button.Content = "Точно закрыть?";
        closeConfirmation.Start();
    }

    internal void ResetCloseConfirmation()
    {
        closeConfirmation.Stop();
        if (pendingCloseButton is { } button)
        {
            button.Content = "Закрыть сейчас";
            pendingCloseButton = null;
        }
    }

    internal void AllowCurrentAddress() => _ = Allow(display.Ip);

    private void ExtendFreeze(object sender, RoutedEventArgs e) => ExtendCurrentFreeze();
    private void CloseFrozen(object sender, RoutedEventArgs e) => ConfirmCloseFrozen((Button)sender);
    private void AllowCurrent(object sender, RoutedEventArgs e) => AllowCurrentAddress();
    private void OpenAllowed(object sender, RoutedEventArgs e) => AllowedTabItem.IsSelected = true;

    private void AllowCurrentCountry(object sender, RoutedEventArgs e) => AllowCurrentCountry();

    internal void AllowCurrentCountry()
    {
        if (display.CanAllowCurrentCountry)
            _ = Allow(display.Confirmed?.Country);
    }

    private CommandReply Allow(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry) || !AllowRules.IsValid(entry))
            return new CommandReply(2, "Укажите IP, подсеть или код страны после allow.");
        var desired = settings with { Allowed = string.Join(" ", new[] { settings.Allowed, entry }.Where(s => s.Length > 0)) };
        var error = SaveSettings(desired);
        var message = error ?? $"Разрешено {entry}";
        UpdateDisplay(display with { Notice = message }, message);
        return new CommandReply(error is null ? 0 : 2, message);
    }

    internal CommandReply RunCommand(string[] args)
    {
        string command = args[0].ToLowerInvariant();
        if (args.Length > (command is "pause" or "allow" ? 2 : 1))
            return new CommandReply(2, "Слишком много параметров.");

        switch (command)
        {
            case "status":
                string apps = string.Join(Environment.NewLine,
                    protection.Statuses.Select(item => $"  {item.Name} · {item.Detail}"));
                return new CommandReply(0, $"{display.GuardStatus}\nIP: {display.Ip ?? "—"}\n{apps}\nКонфиг: {store.FilePath}");
            case "allow":
                return Allow(args.Length == 2 ? args[1] : display.Ip);
            case "pause":
                if (args.Length == 1)
                    PauseProtection(TimeSpan.FromMinutes(settings.PauseMinutes));
                else if (args[1].Equals("restart", StringComparison.OrdinalIgnoreCase))
                    PauseProtection(null);
                else if (TryDuration(args[1], out var duration))
                    PauseProtection(duration);
                else
                    return new CommandReply(2, "Начало паузы: 90s, 15m, 2h или restart.");
                return new CommandReply(0, "Защита на паузе.");
            case "resume":
                ResumeProtection();
                return new CommandReply(0, "Защита возобновлена.");
            case "close":
                protection.CloseNow();
                ShowProtection();
                return new CommandReply(0, "Запрошено закрытие замороженных приложений.");
            case "panel":
                Open();
                return new CommandReply(0, "Панель SafeNet открыта.");
            case "menu":
                ((App)Application.Current).OpenQuickMenu();
                return new CommandReply(0, "Меню SafeNet открыто.");
            case "config":
                return new CommandReply(0, store.FilePath);
            case "version":
                return new CommandReply(0, $"SafeNet {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)}");
            default:
                return new CommandReply(2, "Неизвестная команда.");
        }
    }

    private static bool TryDuration(string value, out TimeSpan duration)
    {
        int unit = value.Length > 1 ? char.ToLowerInvariant(value[^1]) switch { 's' => 1, 'm' => 60, 'h' => 3600, _ => 0 } : 0;
        if (unit > 0 && int.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var number) && number > 0 && number <= 86400 / unit)
        {
            duration = TimeSpan.FromSeconds(number * unit);
            return true;
        }
        duration = TimeSpan.Zero;
        return false;
    }
}
