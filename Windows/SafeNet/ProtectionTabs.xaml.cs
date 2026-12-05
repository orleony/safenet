using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace SafeNet;

public enum ProtectionSection { Applications, Allowed, Networks, Journal, Settings }

internal sealed record ProtectionJournalRow(DateTimeOffset Timestamp, string Kind, string App, string Detail);

public partial class ProtectionTabs : UserControl, INotifyPropertyChanged
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly char[] RuleSeparators = [' ', '\r', '\n', '\t', ',', ';'];
    private static readonly Lazy<Choice[]> Countries = new(BuildCountryChoices);
    private static readonly Lazy<Choice[]> Timezones = new(() =>
        [new Choice("Системный", "system"), .. TimeZoneInfo.GetSystemTimeZones().Select(zone => new Choice(zone.DisplayName, zone.Id))]);

    private SafeNetSettings settings = new();
    private ProtectionSection section;
    private TrustedNetwork? currentNetwork;
    private TrustedNetwork? draftNetwork;
    private TrustedNetwork? editedNetwork;
    private string currentNetworkDescription = "";
    private ProtectionJournalRow[] journal = [];
    private string journalFilter = "all";
    private string notice = "";
    private bool choosingRunningApp;
    private bool scanningApplications;
    private string runningAppSearch = "";
    private string? runningAppFailure;
    private string? selectedRunningPath;
    private RunningApplication[] runningApplications = [];
    private ListCollectionView? runningAppResults;

    internal event Func<SafeNetSettings, string?>? SaveSettings;
    internal event Func<string?>? ClearJournalRequested;
    internal event Action? CheckForUpdates;
    internal event Action? InstallUpdate;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ProtectionTabs()
    {
        InitializeComponent();
        DataContext = this;
        Section = ProtectionSection.Applications;
        SectionHost.Content = this;
    }

    public ProtectionSection Section
    {
        get => section;
        set
        {
            section = value;
            SectionHost.ContentTemplate = (DataTemplate)Resources[value.ToString()];
            Notify();
        }
    }

    public string Notice
    {
        get => notice;
        private set
        {
            notice = value;
            Notify();
        }
    }

    public AppRow[] AppRows { get; private set; } = [];
    public AppEdit? AppDraft { get; private set; }
    public bool EditingApp => AppDraft is not null && !ChoosingRunningApp;
    public bool AppsEmpty => AppRows.Length == 0;
    public bool ChoosingRunningApp => choosingRunningApp;
    public bool ShowingSavedApps => !ChoosingRunningApp;
    public bool CanRefreshRunningApps => !scanningApplications;
    public bool CanAddRunningApp => !scanningApplications && SelectedRunningPath is not null;
    public ListCollectionView RunningAppResults => runningAppResults ??= CreateRunningAppView();
    public string RunningAppStatus
    {
        get
        {
            if (scanningApplications)
                return "Обновляем список…";
            if (runningAppFailure is { } failure)
                return failure;
            if (!RunningAppResults.IsEmpty)
                return "";
            return runningAppSearch.Trim().Length > 0
                ? "Ничего не найдено."
                : "Нет доступных запущенных программ. Можно выбрать EXE.";
        }
    }
    public string RunningAppSearch
    {
        get => runningAppSearch;
        set
        {
            if (value == runningAppSearch)
                return;
            string? previous = SelectedRunningPath;
            runningAppSearch = value;
            RunningAppResults.Refresh();
            RestoreRunningSelection(previous);
            Notify();
            Notify(nameof(RunningAppStatus));
        }
    }
    public string? SelectedRunningPath
    {
        get => selectedRunningPath;
        set
        {
            if (value == selectedRunningPath)
                return;
            selectedRunningPath = value;
            Notify();
            Notify(nameof(CanAddRunningApp));
        }
    }

    public Allowance[] AllowedCountries { get; private set; } = [];
    public Allowance[] AllowedAddresses { get; private set; } = [];
    public Choice[] CountryChoices => Countries.Value;
    public bool AllowListEmpty => AllowedCountries.Length == 0 && AllowedAddresses.Length == 0;
    public string? SelectedCountry { get; set; }
    public string CountryDraft { get; set; } = "";
    public string AddressDraft { get; set; } = "";

    public NetworkRow[] NetworkRows { get; private set; } = [];
    public bool NetworksEmpty => NetworkRows.Length == 0;
    public bool EditingNetwork => editedNetwork is not null;
    public string NetworkNameDraft { get; set; } = "";
    public string EditedNetworkName { get; set; } = "";
    public bool CanTrustNetwork => currentNetwork is not null && !IsTrusted(currentNetwork);
    public string CurrentNetworkSummary
    {
        get
        {
            var summary = currentNetworkDescription.Length > 0
                ? currentNetworkDescription
                : currentNetwork is { } network ? NetworkDescription(network) : "Данные о шлюзе пока недоступны.";
            return currentNetwork is not null && IsTrusted(currentNetwork) ? summary + " · Доверенная сеть" : summary;
        }
    }

    public int ResumedCount { get; private set; }
    public int FrozenCount { get; private set; }
    public int ClosedCount { get; private set; }
    public bool CanClearJournal => journal.Length > 0;
    public JournalLine[] JournalRows { get; private set; } = [];
    public bool JournalEmpty => JournalRows.Length == 0;
    public string JournalFilter
    {
        get => journalFilter;
        set
        {
            if (value is null || journalFilter == value)
                return;
            journalFilter = value;
            UpdateJournalRows();
        }
    }

    public PreferenceEdit Preferences { get; private set; } = PreferenceEdit.From(new SafeNetSettings());
    public ServiceChoice[] IpServiceOptions { get; private set; } = CreateServiceOptions(new SafeNetSettings().IpServices);
    public int IpServiceCount => IpServiceOptions.Count(service => service.Enabled);
    public bool CanCheckUpdate { get; private set; }
    public bool CanInstallUpdate { get; private set; }
    public string UpdateStatus { get; private set; } = "";
    public Choice[] TimezoneChoices => Timezones.Value;
    public string ConfigurationPath { get; } = new SettingsStore().FilePath;
    public string ProgramVersion { get; } =
        $"SafeNet, версия {typeof(ProtectionTabs).Assembly.GetName().Version?.ToString(3) ?? "—"}";
    public string DefaultRuleSummary
    {
        get
        {
            if (!AllowRules.HasRules(settings.Allowed))
                return "Заморозка   →   Без таймера закрытия";
            return settings.OnTimeout switch
            {
                TimeoutAction.KeepFrozen => "Заморозка   →   До успешной проверки",
                TimeoutAction.Resume => $"Заморозка   →   {settings.GraceSeconds} с   →   Разморозка приложений",
                _ => $"Заморозка   →   {settings.GraceSeconds} с   →   Закрытие приложений"
            };
        }
    }

    public Choice[] JournalChoices { get; } =
    [
        new("Все", "all"), new("Заморозки", "frozen"), new("Разморозки", "resumed"), new("Закрытия", "closed"),
        new("Сеть", "network"), new("Утечки", "leak"), new("Пауза", "paused")
    ];
    public Choice[] TimeoutChoices { get; } =
    [
        new("Закрыть приложения", nameof(TimeoutAction.Close)), new("Держать замороженными", nameof(TimeoutAction.KeepFrozen)),
        new("Разморозить", nameof(TimeoutAction.Resume))
    ];
    public Choice[] DnsChoices { get; } =
    [
        new("Предупреждать", nameof(DnsMode.Warn)), new("Замораживать", nameof(DnsMode.Block)), new("Выключена", nameof(DnsMode.Off))
    ];
    public Choice[] ThemeChoices { get; } = [new("Системная", "system"), new("Светлая", "light"), new("Тёмная", "dark")];
    public Choice[] AccentPresets { get; } =
    [
        new("Синий", "blue"), new("Фиолетовый", "violet"), new("Оранжевый", "orange"),
        new("Розовый", "pink"), new("Нейтральный", "neutral")
    ];
    public Choice[] DensityChoices { get; } = [new("Стандартный", "comfortable"), new("Компактный", "compact")];
    public Choice[] FontChoices { get; } = [new("Системный", "system"), new("Моноширинный", "mono")];
    public Choice[] TrayChoices { get; } = [new("Внешний IP", "ip"), new("Страна", "country"), new("Только значок", "icon")];
    public Choice[] UpdateChoices { get; } =
    [
        new("Уведомлять", nameof(UpdateMode.Notify)), new("Автоматически", nameof(UpdateMode.Auto)), new("Выключены", nameof(UpdateMode.Off))
    ];

    internal void SetSettings(SafeNetSettings value)
    {
        var previous = settings;
        settings = value;
        switch (Section)
        {
            case ProtectionSection.Applications when !previous.Apps.SequenceEqual(value.Apps):
                var existing = AppRows.ToDictionary(row => row.Path, StringComparer.OrdinalIgnoreCase);
                AppRows = [.. value.Apps.Select(rule =>
                    new AppRow(rule, rule.Enabled && existing.TryGetValue(rule.Path, out var row) ? row.State : ""))];
                Notify(nameof(AppRows));
                Notify(nameof(AppsEmpty));
                break;
            case ProtectionSection.Allowed when previous.Allowed != value.Allowed:
                var tokens = RuleTokens(value.Allowed);
                AllowedCountries = [.. tokens.Where(IsCountry).Select(code =>
                    new Allowance(code, CountryName(code.ToUpperInvariant()), "   " + code.ToUpperInvariant()))];
                AllowedAddresses = [.. tokens.Where(rule => !IsCountry(rule)).Select(rule =>
                    new Allowance(rule, rule, rule.Contains('/') ? "   подсеть" : "   адрес"))];
                Notify(nameof(AllowedCountries));
                Notify(nameof(AllowedAddresses));
                Notify(nameof(AllowListEmpty));
                break;
            case ProtectionSection.Networks when !previous.TrustedNetworks.SequenceEqual(value.TrustedNetworks):
                NetworkRows = [.. value.TrustedNetworks.Select(network => new NetworkRow(network))];
                Notify(nameof(NetworkRows));
                Notify(nameof(NetworksEmpty));
                Notify(nameof(CanTrustNetwork));
                Notify(nameof(CurrentNetworkSummary));
                break;
            case ProtectionSection.Settings when PreferenceEdit.From(previous) != PreferenceEdit.From(value)
                || !previous.IpServices.SequenceEqual(value.IpServices):
                ReloadPreferences();
                break;
        }
        if (Section == ProtectionSection.Settings)
            Notify(nameof(DefaultRuleSummary));
    }

    internal void SetAppStates(IReadOnlyDictionary<string, string> byExecutablePath)
    {
        foreach (var row in AppRows)
        {
            var state = row.Enabled ? byExecutablePath.GetValueOrDefault(row.Path, "") : "";
            row.SetState(state);
        }
    }

    internal void SetNetwork(TrustedNetwork? current, string? summary = null)
    {
        string description = summary ?? "";
        bool changed = currentNetwork is null ? current is not null : current is null || !SameNetwork(currentNetwork, current);
        if (!changed && currentNetworkDescription == description)
            return;
        currentNetwork = current;
        currentNetworkDescription = description;
        if (current is not null && (draftNetwork is null || !SameNetwork(draftNetwork, current)))
        {
            draftNetwork = current;
            NetworkNameDraft = current.Name;
            Notify(nameof(NetworkNameDraft));
        }
        Notify(nameof(CurrentNetworkSummary));
        Notify(nameof(CanTrustNetwork));
    }

    internal void SetJournal(IEnumerable<ProtectionJournalRow> rows)
    {
        var updated = rows.ToArray();
        if (journal.SequenceEqual(updated) &&
            journal.Select(row => row.Timestamp.Offset).SequenceEqual(updated.Select(row => row.Timestamp.Offset)))
            return;

        journal = updated;
        ResumedCount = journal.Count(row => KindGroup(row.Kind) == "resumed");
        FrozenCount = journal.Count(row => KindGroup(row.Kind) == "frozen");
        ClosedCount = journal.Count(row => KindGroup(row.Kind) == "closed");
        Notify(nameof(ResumedCount));
        Notify(nameof(FrozenCount));
        Notify(nameof(ClosedCount));
        Notify(nameof(CanClearJournal));
        UpdateJournalRows();
    }

    internal void SetUpdateStatus(string message, bool canCheck, bool canInstall)
    {
        UpdateStatus = message;
        CanCheckUpdate = canCheck;
        CanInstallUpdate = canInstall;
        Notify(nameof(UpdateStatus));
        Notify(nameof(CanCheckUpdate));
        Notify(nameof(CanInstallUpdate));
    }

    private async void OpenRunningAppPicker(object sender, RoutedEventArgs e)
    {
        Notice = "";
        SelectedRunningPath = null;
        RunningAppSearch = "";
        SetRunningAppPickerOpen(true);
        await LoadRunningApplications();
    }

    private void CancelRunningAppPicker(object sender, RoutedEventArgs e)
    {
        Notice = "";
        SetRunningAppPickerOpen(false);
    }

    private void SetRunningAppPickerOpen(bool open)
    {
        choosingRunningApp = open;
        Notify(nameof(ChoosingRunningApp));
        Notify(nameof(ShowingSavedApps));
        Notify(nameof(EditingApp));
    }

    private void FocusRunningAppSearch(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox search)
            search.Dispatcher.InvokeAsync(() =>
            {
                if (!search.IsVisible)
                    return;
                search.BringIntoView();
                search.Focus();
            });
    }

    private async void RefreshRunningApplications(object sender, RoutedEventArgs e) =>
        await LoadRunningApplications();

    private async Task LoadRunningApplications()
    {
        if (scanningApplications)
            return;

        scanningApplications = true;
        runningAppFailure = null;
        Notify(nameof(CanRefreshRunningApps));
        Notify(nameof(CanAddRunningApp));
        Notify(nameof(RunningAppStatus));
        try
        {
            runningApplications = await Task.Run(AppCatalog.Running);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            runningApplications = [];
            runningAppFailure = "Не удалось получить список. Можно выбрать EXE.";
        }
        finally
        {
            scanningApplications = false;
        }

        string? previous = SelectedRunningPath;
        runningAppResults = CreateRunningAppView();
        Notify(nameof(RunningAppResults));
        RestoreRunningSelection(previous);
        Notify(nameof(CanRefreshRunningApps));
        Notify(nameof(CanAddRunningApp));
        Notify(nameof(RunningAppStatus));
    }

    private ListCollectionView CreateRunningAppView()
    {
        var view = new ListCollectionView(runningApplications)
        {
            Filter = item => item is RunningApplication app && MatchesRunningApp(app)
        };
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RunningApplication.Group)));
        return view;
    }

    private bool MatchesRunningApp(RunningApplication app)
    {
        string query = runningAppSearch.Trim();
        return app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || app.Path.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RestoreRunningSelection(string? path)
    {
        SelectedRunningPath = path is not null && runningApplications.Any(app => SamePath(app.Path, path) && MatchesRunningApp(app))
            ? path
            : null;
    }

    private void AddRunningApplication(object sender, RoutedEventArgs e)
    {
        if (CanAddRunningApp && SelectedRunningPath is { } path)
            EnableApplication(path);
    }

    private void BrowseApplication(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбрать программу для защиты",
            Filter = "Исполняемые файлы Windows (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        bool? selected = Window.GetWindow(this) is { } parent ? dialog.ShowDialog(parent) : dialog.ShowDialog();
        if (selected != true)
            return;

        EnableApplication(dialog.FileName);
    }

    private void EnableApplication(string path)
    {
        if (AppCatalog.SelectablePath(path) is not { } fullPath)
        {
            Notice = "Выберите EXE пользовательской программы. Системные файлы и SafeNet добавить нельзя.";
            return;
        }

        var previous = settings.Apps.FirstOrDefault(rule => SamePath(Path.GetFullPath(rule.Path), fullPath));
        if (previous is { Enabled: true })
        {
            Notice = $"Защита для «{previous.Name}» уже включена.";
            SetRunningAppPickerOpen(false);
            return;
        }

        var rule = previous is null
            ? new AppRule(fullPath, AppCatalog.DisplayName(fullPath), Enabled: true)
            : previous with { Enabled = true };
        string message = previous is null ? $"«{rule.Name}» добавлено. Защита включена." : $"Защита для «{rule.Name}» включена.";
        if (Apply(settings with { Apps = ReplaceApp(rule) }, message))
            SetRunningAppPickerOpen(false);
    }

    private void ShowAppEditor(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is FrameworkElement editor)
            editor.Dispatcher.InvokeAsync(() => editor.BringIntoView());
    }

    private void EditApplication(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppRow row })
            SetAppDraft(AppEdit.From(row.Rule));
    }

    private void ToggleApplication(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { DataContext: AppRow row } button)
            return;

        var changed = row.Rule with { Enabled = button.IsChecked == true };
        if (!Apply(settings with { Apps = ReplaceApp(changed) }))
            button.SetCurrentValue(ToggleButton.IsCheckedProperty, row.Enabled);
    }

    private void SaveApplication(object sender, RoutedEventArgs e)
    {
        if (AppDraft is not { } draft)
            return;

        string name = draft.Name.Trim();
        string? allowed = draft.HasOwnRules ? draft.Allowed.Trim() : null;
        if (name.Length == 0 || (allowed is not null && !AllowRules.IsValid(allowed)))
        {
            Notice = "Укажите название и корректные IP-адреса, подсети или коды стран.";
            return;
        }

        int? graceSeconds = null;
        if (!string.IsNullOrWhiteSpace(draft.GraceSeconds))
        {
            if (!TryReadNumber(draft.GraceSeconds, 0, 86400, out var seconds))
            {
                Notice = "Введите срок заморозки от 0 до 86 400 секунд.";
                return;
            }
            graceSeconds = seconds;
        }

        var previous = settings.Apps.FirstOrDefault(rule => SamePath(rule.Path, draft.Path));
        if (previous is null)
        {
            Notice = "Приложение уже удалено из списка.";
            return;
        }
        var changed = previous with { Name = name, Allowed = allowed, GraceSeconds = graceSeconds };
        if (Apply(settings with { Apps = ReplaceApp(changed) }, "Правила сохранены."))
            SetAppDraft(null, clearNotice: false);
    }

    private void CancelApplication(object sender, RoutedEventArgs e) => SetAppDraft(null);

    private void RemoveApplication(object sender, RoutedEventArgs e)
    {
        if (AppDraft is not { } draft)
            return;
        if (Apply(settings with { Apps = [.. settings.Apps.Where(rule => !SamePath(rule.Path, draft.Path))] }))
            SetAppDraft(null);
    }

    private List<AppRule> ReplaceApp(AppRule changed)
    {
        var apps = settings.Apps.ToList();
        int index = apps.FindIndex(rule => SamePath(rule.Path, changed.Path));
        if (index < 0)
            apps.Add(changed);
        else
            apps[index] = changed;
        return apps;
    }

    private void SetAppDraft(AppEdit? value, bool clearNotice = true)
    {
        AppDraft = value;
        if (clearNotice)
            Notice = "";
        Notify(nameof(AppDraft));
        Notify(nameof(EditingApp));
    }

    private void AddCountry(object sender, RoutedEventArgs e)
    {
        if (AddAllowance(SelectedCountry ?? "", country: true))
        {
            SelectedCountry = null;
            Notify(nameof(SelectedCountry));
        }
    }

    private void AddCountryCode(object sender, RoutedEventArgs e)
    {
        if (AddAllowance(CountryDraft, country: true))
        {
            CountryDraft = "";
            Notify(nameof(CountryDraft));
        }
    }

    private void AddAddress(object sender, RoutedEventArgs e)
    {
        if (AddAllowance(AddressDraft, country: false))
        {
            AddressDraft = "";
            Notify(nameof(AddressDraft));
        }
    }

    private bool AddAllowance(string input, bool country)
    {
        string entry = input.Trim();
        if (country)
            entry = entry.ToUpperInvariant();

        if (entry.Length == 0 || RuleTokens(entry).Length != 1 || IsCountry(entry) != country || !AllowRules.IsValid(entry))
        {
            Notice = country ? "Введите двухбуквенный код страны, например NL." : "Введите один IP-адрес или одну подсеть.";
            return false;
        }
        if (country && !IsKnownCountry(entry))
        {
            Notice = $"Страна с кодом {entry} не найдена.";
            return false;
        }

        var rules = RuleTokens(settings.Allowed);
        if (rules.Contains(entry, StringComparer.OrdinalIgnoreCase))
        {
            Notice = "Это разрешение уже в списке.";
            return false;
        }
        return Apply(settings with { Allowed = string.Join(", ", rules.Append(entry)) });
    }

    private void RemoveAllowance(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Allowance row })
        {
            Apply(settings with
            {
                Allowed = string.Join(", ", RuleTokens(settings.Allowed)
                    .Where(rule => !string.Equals(rule, row.Rule, StringComparison.OrdinalIgnoreCase)))
            });
        }
    }

    private void TrustNetwork(object sender, RoutedEventArgs e)
    {
        if (currentNetwork is not { } current || !CanTrustNetwork)
            return;
        string name = NetworkNameDraft.Trim();
        if (name.Length == 0)
            name = current.Name;
        Apply(settings with { TrustedNetworks = [.. settings.TrustedNetworks, current with { Name = name }] });
    }

    private void EditNetwork(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NetworkRow row })
            return;
        editedNetwork = row.Network;
        EditedNetworkName = row.Name;
        Notice = "";
        Notify(nameof(EditedNetworkName));
        Notify(nameof(EditingNetwork));
    }

    private void CancelNetworkEdit(object sender, RoutedEventArgs e) => ResetNetworkEdit();

    private void SaveNetworkName(object sender, RoutedEventArgs e)
    {
        if (editedNetwork is not { } original)
            return;
        string name = EditedNetworkName.Trim();
        if (name.Length == 0)
        {
            Notice = "Введите название сети.";
            return;
        }

        if (Apply(settings with
            {
                TrustedNetworks = [.. settings.TrustedNetworks.Select(network =>
                    SameNetwork(network, original) ? network with { Name = name } : network)]
            }))
            ResetNetworkEdit();
    }

    private void RemoveNetwork(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NetworkRow row })
            return;
        if (Apply(settings with
            {
                TrustedNetworks = [.. settings.TrustedNetworks.Where(network => !SameNetwork(network, row.Network))]
            }) && editedNetwork is { } original && SameNetwork(row.Network, original))
            ResetNetworkEdit();
    }

    private void ResetNetworkEdit()
    {
        editedNetwork = null;
        EditedNetworkName = "";
        Notice = "";
        Notify(nameof(EditingNetwork));
        Notify(nameof(EditedNetworkName));
    }

    private void ClearJournal(object sender, RoutedEventArgs e)
    {
        if (ClearJournalRequested is not { } clear)
            return;
        const string message = "Удалить события и сбросить счётчики?";
        var response = Window.GetWindow(this) is { } parent
            ? MessageBox.Show(parent, message, "Очистить журнал", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel)
            : MessageBox.Show(message, "Очистить журнал", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (response == MessageBoxResult.OK)
            Notice = clear() ?? "Журнал очищен.";
    }

    private void UpdateJournalRows()
    {
        JournalRows = [.. journal
            .Where(row => JournalFilter == "all" || JournalFilter == KindGroup(row.Kind))
            .OrderByDescending(row => row.Timestamp).Take(300)
            .Select(row => new JournalLine(KindGroup(row.Kind), EventTitle(row), row.Detail,
                row.Timestamp.ToString("dd MMM yyyy, HH:mm:ss", Russian)))];
        Notify(nameof(JournalRows));
        Notify(nameof(JournalEmpty));
    }

    private void SavePreferences(object sender, RoutedEventArgs e)
    {
        var input = Preferences;
        if (!TryReadNumber(input.GraceSeconds, 0, 86400, out var grace)
            || !TryReadNumber(input.CloseTimeoutSeconds, 0, 60, out var closing)
            || !TryReadNumber(input.CheckIntervalSeconds, 3, 300, out var interval)
            || !TryReadNumber(input.MinimumAgreement, 1, DiagnosticsProbe.IpServiceNames.Count, out var agreement)
            || !TryReadNumber(input.PauseMinutes, 1, 1440, out var pause))
        {
            Notice = $"Проверьте числа. Интервал проверки — 3–300 с, совпадений — 1–{DiagnosticsProbe.IpServiceNames.Count}, пауза — 1–1440 мин, ожидание закрытия — 0–60 с, заморозка — 0–86 400 с.";
            return;
        }

        string accent = input.Accent.Trim();
        if (!AccentPresets.Any(choice => string.Equals(choice.Value, accent, StringComparison.OrdinalIgnoreCase))
            && (accent.Length != 7 || accent[0] != '#' || !accent[1..].All(Uri.IsHexDigit)))
        {
            Notice = "Выберите цвет из списка или введите его в формате #RRGGBB.";
            return;
        }

        if (!Enum.TryParse<TimeoutAction>(input.OnTimeout, out var timeout)
            || !Enum.TryParse<DnsMode>(input.Dns, out var dns)
            || !Enum.TryParse<UpdateMode>(input.Updates, out var updates))
        {
            Notice = "Проверьте параметры защиты и обновлений.";
            return;
        }

        Apply(settings with
        {
            GraceSeconds = grace, CloseTimeoutSeconds = closing, OnTimeout = timeout, BlockWhenOffline = input.BlockWhenOffline,
            CheckIpv6 = input.CheckIpv6, Dns = dns, CheckRoutes = input.CheckRoutes, MinimumAgreement = agreement,
            CheckIntervalSeconds = interval, PauseMinutes = pause, Theme = input.Theme, Accent = accent.ToLowerInvariant(),
            Density = input.Density, TrayDisplay = input.TrayDisplay, FontStyle = input.FontStyle, Timezone = input.Timezone,
            StartWithWindows = input.StartWithWindows, Updates = updates,
            IpServices = [.. IpServiceOptions.Where(service => service.Enabled).Select(service => service.Name)]
        }, "Настройки сохранены.");
    }

    private void ResetPreferences(object sender, RoutedEventArgs e)
    {
        Notice = "";
        ReloadPreferences();
    }

    private void SelectAccent(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedValue: string value })
            Preferences.Accent = value;
    }

    private void IpServiceChanged(object sender, DataTransferEventArgs e) => Notify(nameof(IpServiceCount));

    private void RevealConfiguration(object sender, RoutedEventArgs e)
    {
        var directory = Path.GetDirectoryName(ConfigurationPath);
        if (!File.Exists(ConfigurationPath) || directory is null)
        {
            Notice = "Файл настроек появится после первого сохранения.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Notice = "Не удалось открыть папку настроек в Проводнике.";
        }
    }

    private void SettingsSectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is TabControl tabs && tabs.IsLoaded && ReferenceEquals(e.Source, tabs))
        {
            SectionScroll.ScrollToTop();
            WindowMotion.FadeTabContent(tabs);
        }
    }

    private void FilterNumericTyping(object sender, TextCompositionEventArgs e) =>
        e.Handled = !e.Text.All(char.IsAsciiDigit);

    private void FilterNumericSpace(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
            e.Handled = true;
    }

    private void FilterNumericPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(e.FormatToApply) is not string text || !text.All(char.IsAsciiDigit))
            e.CancelCommand();
    }

    private void ArrangeProtectionSettings(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not Grid { Children.Count: 2 } grid)
            return;

        var first = (FrameworkElement)grid.Children[0];
        var second = (FrameworkElement)grid.Children[1];
        bool wide = e.NewSize.Width >= 690;
        Grid.SetColumnSpan(first, wide ? 1 : 2);
        Grid.SetColumnSpan(second, wide ? 1 : 2);
        Grid.SetColumn(second, wide ? 1 : 0);
        Grid.SetRow(second, wide ? 0 : 1);
        first.Margin = wide ? new Thickness(0, 0, 8, 0) : new Thickness(0, 0, 0, 12);
        second.Margin = wide ? new Thickness(8, 0, 0, 0) : default;
    }

    private void ReloadPreferences()
    {
        Preferences = PreferenceEdit.From(settings);
        IpServiceOptions = CreateServiceOptions(settings.IpServices);
        Notify(nameof(Preferences));
        Notify(nameof(IpServiceOptions));
        Notify(nameof(IpServiceCount));
    }

    private void CheckUpdate(object sender, RoutedEventArgs e) => CheckForUpdates?.Invoke();
    private void InstallAvailableUpdate(object sender, RoutedEventArgs e) => InstallUpdate?.Invoke();

    private bool Apply(SafeNetSettings value, string success = "")
    {
        if (SaveSettings is not { } save)
            return false;

        var error = save(value);
        Notice = error ?? success;
        return error is null;
    }

    private bool IsTrusted(TrustedNetwork current) => settings.TrustedNetworks.Any(network => SameNetwork(network, current));

    private static bool SameNetwork(TrustedNetwork left, TrustedNetwork right) =>
        string.Equals(left.AdapterId, right.AdapterId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Gateway, right.Gateway, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Subnet, right.Subnet, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.GatewayMac, right.GatewayMac, StringComparison.OrdinalIgnoreCase);

    private static string NetworkDescription(TrustedNetwork network) =>
        $"Шлюз {network.Gateway} · {network.GatewayMac} · {network.Subnet}";

    private static bool SamePath(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    private static string[] RuleTokens(string text) => text.Split(RuleSeparators, StringSplitOptions.RemoveEmptyEntries);
    private static bool IsCountry(string value) => value.Length == 2 && value.All(char.IsAsciiLetter);

    private static bool TryReadNumber(string text, int min, int max, out int result) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) && result >= min && result <= max;

    private static ServiceChoice[] CreateServiceOptions(IReadOnlyList<string> enabled) =>
        [.. DiagnosticsProbe.IpServiceNames.Select(name => new ServiceChoice(name, enabled.Contains(name, StringComparer.OrdinalIgnoreCase)))];

    private static Choice[] BuildCountryChoices()
    {
        var russian = StringComparer.Create(CultureInfo.GetCultureInfo("ru-RU"), ignoreCase: true);
        return [.. CountryNames.Codes
            .Select(code => (Code: code, Name: CountryNames.Name(code)!))
            .OrderBy(country => country.Name, russian)
            .Select(country => new Choice(country.Name + " · " + country.Code, country.Code))];
    }

    private static string CountryName(string code)
    {
        return CountryNames.Name(code) ?? "Страна";
    }

    private static bool IsKnownCountry(string code)
    {
        if (CountryNames.IsKnown(code))
            return true;
        try { return string.Equals(new RegionInfo(code).TwoLetterISORegionName, code, StringComparison.Ordinal); }
        catch (ArgumentException) { return false; }
    }

    private static string KindGroup(string? kind) => kind?.ToLowerInvariant() switch
    {
        "frozen" or "freeze" => "frozen",
        "resumed" or "resume" or "released" => "resumed",
        "closed" or "close" => "closed",
        "network" or "networkchanged" or "offline" => "network",
        "leak" or "error" or "freezefailed" or "closefailed" => "leak",
        "paused" or "pause" or "unpaused" => "paused",
        _ => kind?.ToLowerInvariant() ?? "event"
    };

    private static string EventTitle(ProtectionJournalRow row)
    {
        string title = KindGroup(row.Kind) switch
        {
            "frozen" => "Заморожено", "resumed" => "Возобновлено", "closed" => "Закрыто",
            "network" => "Сеть", "leak" => "Утечка или ошибка", "paused" => "Пауза",
            _ => string.IsNullOrEmpty(row.Kind) ? "Событие" : row.Kind
        };
        return string.IsNullOrEmpty(row.App) ? title : $"{row.App} · {title}";
    }

    private void Notify([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public sealed record Choice(string Label, string Value)
    {
        // Screen readers read list items through ToString(): the label, not the record dump.
        public override string ToString() => Label;
    }
    public sealed class ServiceChoice(string name, bool enabled)
    {
        public string Name { get; } = name;
        public bool Enabled { get; set; } = enabled;
    }
    public sealed record Allowance(string Rule, string Label, string Detail)
    {
        public string RemoveLabel => "Убрать " + Label;
    }

    public sealed record JournalLine(string Kind, string Title, string Detail, string When)
    {
        public string Summary => string.IsNullOrEmpty(Detail) ? Title : $"{Title} · {Detail}";
    }

    public sealed class NetworkRow
    {
        internal NetworkRow(TrustedNetwork network) => Network = network;
        internal TrustedNetwork Network { get; }
        public string Name => Network.Name;
        public string Description => NetworkDescription(Network);
        public string RemoveLabel => $"Убрать {Name}";
    }

    public sealed class AppRow : INotifyPropertyChanged
    {
        internal AppRow(AppRule rule, string state)
        {
            Rule = rule;
            State = state;
        }

        internal AppRule Rule { get; }
        public string Name => Rule.Name;
        public string Path => Rule.Path;
        public bool Enabled => Rule.Enabled;
        public string Description => Rule.Allowed is null && Rule.GraceSeconds is null ? Path
            : Path + " · " + (Rule.Allowed is not null ? "Свой список разрешений" : "Свой срок заморозки");
        public string EditLabel => $"Правила для {Name}";
        public string ToggleLabel => $"Защищать {Name}";
        public string State { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void SetState(string state)
        {
            if (State == state)
                return;
            State = state;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
        }
    }

    public sealed class AppEdit : INotifyPropertyChanged
    {
        private bool hasOwnRules;
        public string Path { get; init; } = "";
        public string Name { get; set; } = "";
        public string Allowed { get; set; } = "";
        public string GraceSeconds { get; set; } = "";
        public bool HasOwnRules
        {
            get => hasOwnRules;
            set
            {
                hasOwnRules = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasOwnRules)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal static AppEdit From(AppRule value) => new()
        {
            Path = value.Path, Name = value.Name, Allowed = value.Allowed ?? "", HasOwnRules = value.Allowed is not null,
            GraceSeconds = value.GraceSeconds?.ToString(CultureInfo.InvariantCulture) ?? ""
        };
    }

    public sealed record PreferenceEdit : INotifyPropertyChanged
    {
        private string accent = "";
        public event PropertyChangedEventHandler? PropertyChanged;
        public string GraceSeconds { get; set; } = "";
        public string CloseTimeoutSeconds { get; set; } = "";
        public string OnTimeout { get; set; } = "";
        public bool BlockWhenOffline { get; set; }
        public bool CheckIpv6 { get; set; }
        public string Dns { get; set; } = "";
        public bool CheckRoutes { get; set; }
        public string MinimumAgreement { get; set; } = "";
        public string CheckIntervalSeconds { get; set; } = "";
        public string PauseMinutes { get; set; } = "";
        public string Theme { get; set; } = "";
        public string Accent
        {
            get => accent;
            set
            {
                if (accent == value)
                    return;
                accent = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Accent)));
            }
        }
        public string Density { get; set; } = "";
        public string TrayDisplay { get; set; } = "";
        public string FontStyle { get; set; } = "";
        public string Timezone { get; set; } = "";
        public bool StartWithWindows { get; set; }
        public string Updates { get; set; } = "";

        internal static PreferenceEdit From(SafeNetSettings value) => new()
        {
            GraceSeconds = value.GraceSeconds.ToString(CultureInfo.InvariantCulture),
            CloseTimeoutSeconds = value.CloseTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            OnTimeout = value.OnTimeout.ToString(), BlockWhenOffline = value.BlockWhenOffline, CheckIpv6 = value.CheckIpv6,
            Dns = value.Dns.ToString(), CheckRoutes = value.CheckRoutes,
            MinimumAgreement = value.MinimumAgreement.ToString(CultureInfo.InvariantCulture),
            CheckIntervalSeconds = value.CheckIntervalSeconds.ToString(CultureInfo.InvariantCulture),
            PauseMinutes = value.PauseMinutes.ToString(CultureInfo.InvariantCulture), Theme = value.Theme, Accent = value.Accent,
            Density = value.Density, TrayDisplay = value.TrayDisplay, FontStyle = value.FontStyle, Timezone = value.Timezone,
            StartWithWindows = value.StartWithWindows, Updates = value.Updates.ToString()
        };
    }
}

public sealed class AccentPreviewConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string? hex = value switch
        {
            "blue" => "#4C9AFF",
            "violet" => "#8B7BFF",
            "orange" => "#FF8A4C",
            "pink" => "#FF5C9A",
            "neutral" => "#DEDEDB",
            string text when text.Length == 7 && text[0] == '#' && text[1..].All(Uri.IsHexDigit) => text,
            _ => null
        };
        if (hex is null)
            return Application.Current?.TryFindResource("Hairline") ?? Brushes.Transparent;

        var preview = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        preview.Freeze();
        return preview;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
