using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace SafeNet;

internal sealed record ProtectionReading(
    bool Online, IReadOnlyList<IpObservation> External, IpObservation? Ipv6, bool DnsLeak, bool Trusted,
    IReadOnlyDictionary<string, IpObservation?> Routes);

internal sealed record DiagnosticsSnapshot(
    NetworkReport Report, ProtectionReading Protection, NetworkFacts Network,
    IReadOnlyDictionary<string, ProbeReading> Services, ProbeReading? Ipv6,
    IReadOnlyDictionary<string, ProbeReading> Routes, DateTimeOffset CheckedAt, string DnsStatus)
{
    internal IReadOnlyDictionary<string, ProbeReading> Geo { get; init; } = new Dictionary<string, ProbeReading>();
}

internal static class DiagnosticsProbe
{
    private const string CountryIs = "country.is";
    private const string Cloudflare = "Cloudflare";
    private static readonly string[] AddressHosts = ["api.ipify.org", "checkip.amazonaws.com", "ipv4.icanhazip.com", "v4.ident.me"];
    private static readonly string[] TraceHosts = ["api.anthropic.com", "claude.ai", "chatgpt.com", "api.openai.com", "www.perplexity.ai"];
    internal static IReadOnlyList<string> IpServiceNames { get; } = [CountryIs, Cloudflare, .. AddressHosts];
    private static readonly ConcurrentDictionary<string, DateTimeOffset> BackoffUntil = new();
    private static readonly Dictionary<string, ProbeReading> NoRoutes = new();
    private static RouteCache? cachedRoutes;
    private static long routeEpoch;

    private sealed record RouteCache(long Epoch, long CheckedAt, IReadOnlyDictionary<string, ProbeReading> Readings);

    internal static void InvalidateCachedRoutes()
    {
        Interlocked.Increment(ref routeEpoch);
        Volatile.Write(ref cachedRoutes, null);
    }

    internal static NetworkFacts ReadNetwork() => DiagnosticsNetwork.Read();

    internal static TrustedNetwork? CreateTrustedNetwork(string name, NetworkFacts facts) =>
        DiagnosticsNetwork.CreateTrustedNetwork(name, facts);

    internal static bool IsTrusted(NetworkFacts facts, IEnumerable<TrustedNetwork> trusted) =>
        DiagnosticsNetwork.IsTrusted(facts, trusted);

    internal static Task<DiagnosticsSnapshot> CheckAsync(HttpClient client, SafeNetSettings settings, bool deep, CancellationToken token) =>
        CheckAsync(client, settings, deep, () => DiagnosticsNetwork.Read(settings.TrustedNetworks), token);

    internal static async Task<DiagnosticsSnapshot> CheckAsync(HttpClient client, SafeNetSettings settings, bool deep,
        Func<NetworkFacts> readNetwork, CancellationToken token)
    {
        var enabled = settings.IpServices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var networkTask = Task.Run(readNetwork, token);
        var baseTask = CheckPrimaryAddressesAsync(client, deep || enabled.Contains(CountryIs), deep || enabled.Contains(Cloudflare), token);
        var checkRoutes = deep || (settings.CheckRoutes && settings.Apps.Any(rule => rule.Enabled));
        var routesTask = checkRoutes ? CheckRoutesAsync(client, deep, token)
            : Task.FromResult<IReadOnlyDictionary<string, ProbeReading>>(NoRoutes);
        var fullTask = deep ? CheckOtherAddressesAsync(client, AddressHosts, token) : null;
        var ipv6Task = CheckIpv6WhenNeededAsync(client, settings, deep, networkTask, token);

        var report = await baseTask.ConfigureAwait(false);
        var services = new Dictionary<string, ProbeReading>
        {
            [CountryIs] = report.CountryIs,
            [Cloudflare] = report.Cloudflare
        };
        IpObservation[] EnabledObservations() => Observations(services.Where(service => enabled.Contains(service.Key))
            .Select(service => service.Value));

        var primary = UniqueAddressWithQuorum(EnabledObservations(), settings.MinimumAgreement);
        if (fullTask is not null || primary is null)
        {
            var extra = await (fullTask ?? CheckOtherAddressesAsync(client, AddressHosts.Where(enabled.Contains).ToArray(), token))
                .ConfigureAwait(false);
            foreach (var (name, reading) in extra)
                services.Add(name, reading);
        }

        var external = EnabledObservations();
        var quorumAddress = UniqueAddressWithQuorum(external, settings.MinimumAgreement);
        var geoAddress = deep ? MajorityAddress(Observations(services.Values)) : quorumAddress;
        var geo = await ResolveGeographyAsync(client, geoAddress, external, deep, token).ConfigureAwait(false);
        string? verifiedCountry = geo.Values.FirstOrDefault(reading => reading.Observation?.Country is not null)?.Observation?.Country;

        // Only a majority for this exact address can share geolocation with its other votes.
        if (quorumAddress is not null && quorumAddress.Equals(geoAddress))
        {
            var localCountries = external.Where(reading => reading.Address.Equals(quorumAddress))
                .Select(reading => reading.Country).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            verifiedCountry ??= localCountries.Length == 1 ? localCountries[0] : null;
            external = external.Select(reading => reading.Address.Equals(quorumAddress)
                ? reading with { Country = verifiedCountry } : reading).ToArray();
        }

        var ipv6 = await ipv6Task.ConfigureAwait(false);
        var routes = await routesTask.ConfigureAwait(false);
        var facts = await networkTask.ConfigureAwait(false);
        var dnsStatus = DescribeDns(facts, settings.Dns, out var dnsLeak);
        var routeObservations = settings.CheckRoutes ? routes.ToDictionary(item => item.Key, item => item.Value.Observation)
            : new Dictionary<string, IpObservation?>();
        var ipv6Observation = ipv6?.Observation ?? external.FirstOrDefault(reading =>
            reading.Address.AddressFamily == AddressFamily.InterNetworkV6);
        var online = facts.Online || external.Length > 0;
        var protection = new ProtectionReading(online, external,
            settings.CheckIpv6 ? ipv6Observation : null, dnsLeak, IsTrusted(facts, settings.TrustedNetworks), routeObservations);
        token.ThrowIfCancellationRequested();
        return new DiagnosticsSnapshot(report, protection, facts, services, ipv6, routes, DateTimeOffset.Now, dnsStatus) { Geo = geo };
    }

    private static IpObservation[] Observations(IEnumerable<ProbeReading> values) =>
        values.Select(reading => reading.Observation).OfType<IpObservation>().ToArray();

    internal static IPAddress? UniqueAddressWithQuorum(IEnumerable<IpObservation> readings, int minimumAgreement)
    {
        var confirmed = readings.GroupBy(reading => reading.Address)
            .Where(group => group.Count() >= Math.Max(1, minimumAgreement)).Take(2).ToArray();
        return confirmed.Length == 1 ? confirmed[0].Key : null;
    }

    private static IPAddress? MajorityAddress(IEnumerable<IpObservation> readings)
    {
        var groups = readings.GroupBy(reading => reading.Address)
            .Select(group => (Address: group.Key, Count: group.Count()))
            .OrderByDescending(group => group.Count).Take(2).ToArray();
        return groups.Length > 0 && (groups.Length == 1 || groups[0].Count > groups[1].Count) ? groups[0].Address : null;
    }

    private static async Task<NetworkReport> CheckPrimaryAddressesAsync(HttpClient client, bool countryIs, bool cloudflare,
        CancellationToken token)
    {
        if (countryIs && cloudflare)
            return await NetworkProbe.CheckAsync(client, token).ConfigureAwait(false);

        var disabled = new ProbeReading(null, "Выключен в настройках");
        var first = countryIs ? await ReadAsync(client, new Uri("https://api.country.is/"),
            body => ParseJsonAddress(body, "country", null), backOff: true, token).ConfigureAwait(false) : disabled;
        var second = cloudflare ? await ReadAsync(client, new Uri("https://www.cloudflare.com/cdn-cgi/trace"),
            ParseTrace, backOff: true, token).ConfigureAwait(false) : disabled;
        return new NetworkReport(first, second);
    }

    private static Task<IReadOnlyDictionary<string, ProbeReading>> CheckOtherAddressesAsync(HttpClient client,
        IReadOnlyList<string> hosts, CancellationToken token) =>
        ReadManyAsync(hosts, host => ReadAsync(client, new Uri($"https://{host}/"),
            body => ParseTextAddress(body, AddressFamily.InterNetwork), backOff: true, token));

    private static async Task<IReadOnlyDictionary<string, ProbeReading>> CheckRoutesAsync(HttpClient client, bool deep, CancellationToken token)
    {
        var epoch = Interlocked.Read(ref routeEpoch);
        var cached = Volatile.Read(ref cachedRoutes);
        if (!deep && cached?.Epoch == epoch && Stopwatch.GetElapsedTime(cached.CheckedAt) < TimeSpan.FromSeconds(15))
            return cached.Readings;

        var readings = await ReadManyAsync(TraceHosts, host => ReadAsync(client, new Uri($"https://{host}/cdn-cgi/trace"),
            ParseTrace, backOff: true, token)).ConfigureAwait(false);
        if (Interlocked.Read(ref routeEpoch) == epoch && !token.IsCancellationRequested)
            Volatile.Write(ref cachedRoutes, new RouteCache(epoch, Stopwatch.GetTimestamp(), readings));
        return readings;
    }

    private static async Task<ProbeReading?> CheckIpv6WhenNeededAsync(HttpClient client, SafeNetSettings settings, bool deep,
        Task<NetworkFacts> networkTask, CancellationToken token)
    {
        if (!deep && (!settings.CheckIpv6 || !(await networkTask.ConfigureAwait(false)).HasGlobalIpv6))
            return null;

        return await ReadAsync(client, new Uri("https://v6.ident.me/json"),
            body => ParseJsonAddress(body, "cc", AddressFamily.InterNetworkV6), backOff: true, token).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyDictionary<string, ProbeReading>> ResolveGeographyAsync(HttpClient client, IPAddress? address,
        IReadOnlyList<IpObservation> external, bool deep, CancellationToken token)
    {
        var result = new Dictionary<string, ProbeReading>();
        if (address is null)
            return result;
        if (!deep && external.Any(reading => reading.Address.Equals(address) && reading.Country is not null))
            return result;

        var ip = Uri.EscapeDataString(address.ToString());
        if (!deep)
        {
            result["api.country.is"] = await ReadCountryAsync(client, $"https://api.country.is/{ip}",
                address, "country", token).ConfigureAwait(false);
            return result;
        }

        var sources = new (string Host, string Url, string Field)[]
        {
            ("ipinfo.io", $"https://ipinfo.io/{ip}/json", "country"),
            ("ipapi.co", $"https://ipapi.co/{ip}/json/", "country_code"),
            ("api.country.is", $"https://api.country.is/{ip}", "country"),
            ("ifconfig.co", $"https://ifconfig.co/json?ip={ip}", "country_iso")
        };
        var values = await Task.WhenAll(sources.Select(source => ReadCountryAsync(client, source.Url, address, source.Field, token)))
            .ConfigureAwait(false);
        for (var index = 0; index < sources.Length; index++)
            result[sources[index].Host] = values[index];
        return result;
    }

    private static Task<ProbeReading> ReadCountryAsync(HttpClient client, string url, IPAddress address, string field,
        CancellationToken token) =>
        ReadAsync(client, new Uri(url), body =>
        {
            var answer = ParseJsonAddress(body, field, address.AddressFamily);
            if (!answer.Address.Equals(address) || answer.Country is null)
                throw new FormatException();
            return answer;
        }, backOff: true, token);

    private static async Task<IReadOnlyDictionary<string, ProbeReading>> ReadManyAsync(
        IReadOnlyList<string> hosts, Func<string, Task<ProbeReading>> read)
    {
        var results = await Task.WhenAll(hosts.Select(read)).ConfigureAwait(false);
        return hosts.Zip(results).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    private static async Task<ProbeReading> ReadAsync(HttpClient client, Uri uri, Func<string, IpObservation> parse,
        bool backOff, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (backOff && BackoffUntil.TryGetValue(uri.Host, out var until) && until > DateTimeOffset.UtcNow)
            return new ProbeReading(null, "Сервис временно ограничил запросы");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (backOff && response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var now = DateTimeOffset.UtcNow;
                var sent = response.Headers.RetryAfter;
                var delay = sent?.Delta ?? (sent?.Date is { } retry ? retry - now : TimeSpan.FromMinutes(1));
                BackoffUntil[uri.Host] = now.AddSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600));
                return new ProbeReading(null, "Сервис временно ограничил запросы");
            }

            response.EnsureSuccessStatusCode();
            return new ProbeReading(parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new ProbeReading(null, "Истекло время ожидания");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return new ProbeReading(null, "Сервис недоступен");
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            return new ProbeReading(null, "Некорректный ответ");
        }
    }

    internal static IpObservation ParseTrace(string body)
    {
        string? ip = null;
        string? country = null;
        foreach (var line in body.Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator < 0)
                continue;

            switch (line[..separator].Trim())
            {
                case "ip": ip ??= line[(separator + 1)..].Trim(); break;
                case "loc": country ??= line[(separator + 1)..].Trim(); break;
            }
        }

        return ParseAddress(ip, country, null);
    }

    private static IpObservation ParseTextAddress(string body, AddressFamily requiredFamily) =>
        ParseAddress(body.Trim(), null, requiredFamily);

    private static IpObservation ParseJsonAddress(string body, string countryField, AddressFamily? family)
    {
        using var data = JsonDocument.Parse(body);
        if (data.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException();

        string? Value(string key) => data.RootElement.TryGetProperty(key, out var y) && y.ValueKind == JsonValueKind.String
            ? y.GetString() : null;
        return ParseAddress(Value("ip"), Value(countryField), family);
    }

    private static IpObservation ParseAddress(string? ip, string? country, AddressFamily? requiredFamily)
    {
        if (ip is null || ip.Contains('%') || !IPAddress.TryParse(ip, out var address)
            || (requiredFamily is { } family && family != address.AddressFamily)
            || (address.AddressFamily == AddressFamily.InterNetwork && ip != address.ToString()))
        {
            throw new FormatException();
        }

        var code = country is { Length: 2 } && country.All(char.IsAsciiLetter) ? country.ToUpperInvariant() : null;
        return new IpObservation(address, code);
    }

    private static string DescribeDns(NetworkFacts facts, DnsMode mode, out bool leak)
    {
        leak = false;
        if (mode == DnsMode.Off)
            return "Проверка DNS выключена";
        if (!facts.HasTunnel)
            return "Туннель не обнаружен. Утечку DNS оценить нельзя.";
        if (facts.DnsServers.Count == 0)
        {
            leak = mode == DnsMode.Block;
            return "Нет данных о DNS-серверах";
        }

        leak = DiagnosticsNetwork.DetectDnsLeak(facts);
        return leak ? "Возможна утечка DNS через обычный сетевой адаптер" : "В конфигурации DNS утечка не обнаружена";
    }
}
