using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeNet;

internal enum TimeoutAction { Close, KeepFrozen, Resume }
internal enum DnsMode { Off, Warn, Block }
internal enum UpdateMode { Off, Notify, Auto }

internal sealed record AppRule(string Path, string Name, bool Enabled = true, string? Allowed = null, int? GraceSeconds = null);
internal sealed record TrustedNetwork(string Name, string AdapterId, string Gateway, string Subnet, string GatewayMac);

internal sealed record SafeNetSettings
{
    public List<AppRule> Apps { get; init; } = [];
    public string Allowed { get; init; } = "";
    public List<TrustedNetwork> TrustedNetworks { get; init; } = [];
    public int GraceSeconds { get; init; } = 20;
    public int CloseTimeoutSeconds { get; init; } = 5;
    public TimeoutAction OnTimeout { get; init; } = TimeoutAction.Close;
    public bool BlockWhenOffline { get; init; } = true;
    public bool CheckIpv6 { get; init; } = true;
    public DnsMode Dns { get; init; } = DnsMode.Warn;
    public bool CheckRoutes { get; init; } = true;
    public List<string> IpServices { get; init; } = [.. DiagnosticsProbe.IpServiceNames];
    public int MinimumAgreement { get; init; } = 2;
    public int CheckIntervalSeconds { get; init; } = 5;
    public int PauseMinutes { get; init; } = 15;
    public string Theme { get; init; } = "system";
    public string Accent { get; init; } = "blue";
    public string Density { get; init; } = "comfortable";
    public string TrayDisplay { get; init; } = "ip";
    public string FontStyle { get; init; } = "system";
    public string Timezone { get; init; } = "system";
    public bool StartWithWindows { get; init; }
    public UpdateMode Updates { get; init; } = UpdateMode.Notify;
}

internal sealed class SettingsStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal string DirectoryPath { get; } = CommandPipe.DefaultDirectory;

    internal bool IsIsolated => Environment.GetEnvironmentVariable("SAFENET_CONFIG_DIR") is { Length: > 0 };
    internal string FilePath => Path.Combine(DirectoryPath, "config.json");
    internal string? LoadError { get; private set; }

    private string BackupPath => Path.Combine(DirectoryPath, "config.last-good.json");

    internal SafeNetSettings Load()
    {
        LoadError = null;
        if (!File.Exists(FilePath) && !File.Exists(BackupPath))
            return new SafeNetSettings();

        var current = Read(FilePath, out var failure);
        if (current is not null)
        {
            RememberGood(current);
            return current;
        }

        var previous = Read(BackupPath, out _);
        LoadError = failure + (previous is null ? " Правила не загружены."
            : " SafeNet использует последнюю исправную копию. Исправьте config.json, чтобы снова сохранять настройки.");
        return previous ?? new SafeNetSettings();
    }

    internal static bool Equivalent(SafeNetSettings first, SafeNetSettings second) =>
        JsonSerializer.Serialize(first, Json) == JsonSerializer.Serialize(second, Json);

    internal string? Save(SafeNetSettings settings)
    {
        if (Validate(settings) is { } error)
            return error;
        if (LoadError is not null)
            return LoadError;
        if (File.Exists(FilePath) && Read(FilePath, out _) is null)
            return "config.json изменён и содержит ошибку. Исправьте файл, чтобы снова сохранять настройки.";

        try
        {
            Write(FilePath, settings);
            RememberGood(settings);
            return null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return "Не удалось сохранить настройки. Проверьте доступ к папке SafeNet.";
        }
    }

    private static SafeNetSettings? Read(string path, out string? failure)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<SafeNetSettings>(File.ReadAllText(path), Json);
            failure = settings is null ? "Файл настроек пуст." : Validate(settings);
            return failure is null ? settings : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            failure = "Не удалось прочитать config.json. Проверьте доступ и формат файла.";
            return null;
        }
    }

    private void RememberGood(SafeNetSettings settings)
    {
        try
        {
            if (Read(BackupPath, out _) is { } previous && Equivalent(previous, settings))
                return;
            Write(BackupPath, settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Write(string path, SafeNetSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, settings, Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? Validate(SafeNetSettings settings)
    {
        if (settings.Allowed is null || !AllowRules.IsValid(settings.Allowed))
            return "Укажите корректные IP-адреса, подсети или двухбуквенные коды стран.";
        if (settings.Apps is null || settings.Apps.Any(rule =>
                rule is null || string.IsNullOrWhiteSpace(rule.Name) || string.IsNullOrWhiteSpace(rule.Path)
                || !Path.IsPathFullyQualified(rule.Path) || !rule.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || (rule.Allowed is not null && !AllowRules.IsValid(rule.Allowed))
                || rule.GraceSeconds is < 0 or > 86400))
            return "Проверьте пути к EXE и правила приложений.";
        try
        {
            if (settings.Apps.Select(rule => Path.GetFullPath(rule.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != settings.Apps.Count)
                return "Один EXE указан несколько раз.";
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "Проверьте полные пути к EXE.";
        }
        if (settings.TrustedNetworks is null || settings.TrustedNetworks.Any(network =>
                network is null || string.IsNullOrWhiteSpace(network.Name) || string.IsNullOrWhiteSpace(network.AdapterId)
                || string.IsNullOrWhiteSpace(network.Gateway) || string.IsNullOrWhiteSpace(network.Subnet)
                || string.IsNullOrWhiteSpace(network.GatewayMac)))
            return "Проверьте параметры доверенных сетей.";
        if (settings.GraceSeconds is < 0 or > 86400 || settings.CloseTimeoutSeconds is < 0 or > 60
            || settings.CheckIntervalSeconds is < 3 or > 300 || settings.PauseMinutes is < 1 or > 1440
            || settings.MinimumAgreement is < 1 or > 6)
            return "Длительность или число ответов вне допустимого диапазона.";
        if (settings.IpServices is null || settings.IpServices.Count < settings.MinimumAgreement
            || settings.IpServices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.IpServices.Count
            || settings.IpServices.Any(service => !DiagnosticsProbe.IpServiceNames.Contains(service, StringComparer.OrdinalIgnoreCase)))
            return "Включите не меньше разных IP-сервисов, чем требуется совпадающих ответов.";
        if (settings.Theme is not ("system" or "light" or "dark") || settings.Density is not ("compact" or "comfortable")
            || settings.TrayDisplay is not ("ip" or "country" or "icon") || settings.FontStyle is not ("system" or "mono")
            || string.IsNullOrWhiteSpace(settings.Accent) || string.IsNullOrWhiteSpace(settings.Timezone))
            return "Проверьте параметры оформления.";
        if (settings.Timezone != "system" && !TimeZoneInfo.TryFindSystemTimeZoneById(settings.Timezone, out _))
            return "Часовой пояс не найден.";
        return null;
    }
}
