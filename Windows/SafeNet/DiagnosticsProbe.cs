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
    private const string Ipify = "api.ipify.org";
    private static readonly string[] AddressHosts = [Ipify, "checkip.amazonaws.com", "ipv4.icanhazip.com", "v4.ident.me"];
    private static readonly string[] TraceHosts = ["api.anthropic.com", "claude.ai", "chatgpt.com", "api.openai.com", "www.perplexity.ai"];
    private static readonly string[] CheapServices = [Cloudflare, Ipify];
    internal static IReadOnlyList<string> IpServiceNames { get; } = [CountryIs, Cloudflare, .. AddressHosts];

    private static readonly object CacheLock = new();
    private static readonly Dictionary<(ProbeKind Kind, string Host), Backoff> Backoffs = new();
    private static readonly Dictionary<IPAddress, CountryEntry> Countries = new();
    private static readonly IReadOnlyDictionary<string, ProbeReading> NoReadings = new Dictionary<string, ProbeReading>();
    private static readonly ProbeReading Disabled = new(null, "Выключен в настройках");
    private static RouteCache? cachedRoutes;
    private static AddressCache? cachedAddresses;
    private static long networkEpoch;

    private enum ProbeKind { Address, Geo, Route }
    private sealed record Backoff(DateTimeOffset Until, TimeSpan Delay);
    private sealed record CountryEntry(IpObservation Observation, DateTimeOffset CheckedAt);
    private sealed record RouteCache(HttpClient Client, long Epoch, long CheckedAt, IReadOnlyDictionary<string, ProbeReading> Readings);
    private sealed record AddressCache(HttpClient Client, long Epoch, long CheckedAt, HashSet<string> Services,
        int MinimumAgreement, bool CheckIpv6, AddressReadings Readings);
    private sealed record AddressReadings(IReadOnlyDictionary<string, ProbeReading> Services, ProbeReading? Ipv6,
        IpObservation[] External, IReadOnlyDictionary<string, ProbeReading> Geo);

    internal static void InvalidateCachedRoutes()
    {
        lock (CacheLock)
        {
            networkEpoch++;
            cachedRoutes = null;
            cachedAddresses = null;
            Backoffs.Clear();
        }
    }

    internal static NetworkFacts ReadNetwork() => DiagnosticsNetwork.Read();

    internal static TrustedNetwork? CreateTrustedNetwork(string name, NetworkFacts facts) =>
        DiagnosticsNetwork.CreateTrustedNetwork(name, facts);

    internal static bool IsTrusted(NetworkFacts facts, IEnumerable<TrustedNetwork> trusted) =>
        DiagnosticsNetwork.IsTrusted(facts, trusted);

    internal static Task<DiagnosticsSnapshot> CheckAsync(HttpClient client, SafeNetSettings settings, bool deep,
        CancellationToken token, bool forceFull = false) =>
        CheckAsync(client, settings, deep, () => DiagnosticsNetwork.Read(settings.TrustedNetworks), token, forceFull);

    internal static async Task<DiagnosticsSnapshot> CheckAsync(HttpClient client, SafeNetSettings settings, bool deep,
        Func<NetworkFacts> readNetwork, CancellationToken token, bool forceFull = false)
    {
        if (forceFull && !deep)
            InvalidateCachedRoutes();

        var networkTask = Task.Run(readNetwork, token);
        var addressesTask = CheckAddressesAsync(client, settings, deep, forceFull, token);
        var checkRoutes = deep || (settings.CheckRoutes && settings.Apps.Any(rule => rule.Enabled));
        var routesTask = checkRoutes ? CheckRoutesAsync(client, deep, token) : Task.FromResult(NoReadings);
        await Task.WhenAll(networkTask, addressesTask, routesTask).ConfigureAwait(false);

        var facts = await networkTask.ConfigureAwait(false);
        var addresses = await addressesTask.ConfigureAwait(false);
        var routes = await routesTask.ConfigureAwait(false);
        var dnsStatus = DescribeDns(facts, settings.Dns, out var dnsLeak);
        var routeObservations = settings.CheckRoutes ? routes.ToDictionary(item => item.Key, item => item.Value.Observation)
            : new Dictionary<string, IpObservation?>();
        var ipv6Observation = addresses.Ipv6?.Observation ?? addresses.External.FirstOrDefault(answer =>
            answer.Address.AddressFamily == AddressFamily.InterNetworkV6);
        var online = facts.Online || addresses.External.Length > 0;
        var protection = new ProtectionReading(online, addresses.External, settings.CheckIpv6 ? ipv6Observation : null,
            dnsLeak, IsTrusted(facts, settings.TrustedNetworks), routeObservations);
        var report = new NetworkReport(addresses.Services.GetValueOrDefault(CountryIs, Disabled),
            addresses.Services.GetValueOrDefault(Cloudflare, Disabled));
        token.ThrowIfCancellationRequested();
        return new DiagnosticsSnapshot(report, protection, facts, addresses.Services, addresses.Ipv6, routes,
            DateTimeOffset.Now, dnsStatus) { Geo = addresses.Geo };
    }

    private static async Task<AddressReadings> CheckAddressesAsync(HttpClient client, SafeNetSettings settings, bool deep,
        bool forceFull, CancellationToken token)
    {
        var enabled = settings.IpServices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cheap = CheapServices.Where(enabled.Contains).ToArray();
        long epoch;
        AddressCache? cached;
        lock (CacheLock)
        {
            epoch = networkEpoch;
            cached = cachedAddresses;
        }

        if (!deep && !forceFull && cheap.Length > 0 && cached is not null && cached.Client == client
            && cached.Epoch == epoch && cached.CheckIpv6 == settings.CheckIpv6
            && cached.MinimumAgreement == settings.MinimumAgreement && cached.Services.SetEquals(enabled)
            && Stopwatch.GetElapsedTime(cached.CheckedAt) < TimeSpan.FromMinutes(10)
            && UniqueAddressWithQuorum(cached.Readings.External, settings.MinimumAgreement) is { } known)
        {
            var current = await CheckServicesAsync(client, cheap, bypassBackoff: false, token).ConfigureAwait(false);
            if (CheapConfirms(Observations(current.Values), known, cached.Readings.External, cached.Readings.Ipv6?.Observation,
                settings.MinimumAgreement, cheap.Length))
            {
                return cached.Readings;
            }
        }

        var names = IpServiceNames.Where(name => deep || enabled.Contains(name)).ToArray();
        var addressesTask = CheckServicesAsync(client, names, bypassBackoff: deep, token);
        var ipv6Task = deep || settings.CheckIpv6
            ? ReadIpv6Async(client, bypassBackoff: deep, token) : Task.FromResult<ProbeReading?>(null);
        await Task.WhenAll(addressesTask, ipv6Task).ConfigureAwait(false);
        var raw = await addressesTask.ConfigureAwait(false);
        var external = Observations(raw.Where(service => enabled.Contains(service.Key)).Select(service => service.Value));
        var geoAddress = deep ? MajorityIpv4(Observations(raw.Values)) : null;
        var geo = geoAddress is null ? NoReadings : await LookupAllCountriesAsync(client, geoAddress, token).ConfigureAwait(false);
        var countries = await ResolveCountriesAsync(client, external, token).ConfigureAwait(false);
        external = external.Select(answer => answer.Address.AddressFamily == AddressFamily.InterNetwork
            ? answer with { Country = countries[answer.Address] } : answer).ToArray();

        var ipv6 = await ipv6Task.ConfigureAwait(false);
        var readings = new AddressReadings(raw, ipv6, external, geo);
        lock (CacheLock)
        {
            // The manual diagnostic does not seed the next automatic guard check: it bypasses rate limits.
            if (!deep && networkEpoch == epoch && !token.IsCancellationRequested)
                cachedAddresses = new AddressCache(client, epoch, Stopwatch.GetTimestamp(), enabled,
                    settings.MinimumAgreement, settings.CheckIpv6, readings);
        }
        return readings;
    }

    private static IpObservation[] Observations(IEnumerable<ProbeReading> values) =>
        values.Select(reading => reading.Observation).OfType<IpObservation>().ToArray();

    internal static IPAddress? UniqueAddressWithQuorum(IEnumerable<IpObservation> readings, int minimumAgreement)
    {
        var observations = readings.ToArray();
        var ipv4 = observations.Where(answer => answer.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        var confirmed = (ipv4.Length > 0 ? ipv4 : observations).GroupBy(reading => reading.Address)
            .Where(group => group.Count() >= Math.Max(1, minimumAgreement)).Take(2).ToArray();
        return confirmed.Length == 1 ? confirmed[0].Key : null;
    }

    private static bool CheapConfirms(IReadOnlyList<IpObservation> cheap, IPAddress known,
        IReadOnlyList<IpObservation> full, IpObservation? dedicatedIpv6, int minimumAgreement, int cheapCount)
    {
        if (cheap.Count < Math.Min(Math.Max(1, minimumAgreement), cheapCount)
            || !cheap.Any(answer => answer.Address.Equals(known)))
            return false;

        var knownIpv6 = full.Append(dedicatedIpv6).OfType<IpObservation>()
            .Select(answer => answer.Address).Where(address => address.AddressFamily == AddressFamily.InterNetworkV6).ToHashSet();
        return cheap.All(answer => answer.Address.Equals(known) || knownIpv6.Contains(answer.Address));
    }

    private static IPAddress? MajorityIpv4(IEnumerable<IpObservation> readings)
    {
        var groups = readings.Where(reading => reading.Address.AddressFamily == AddressFamily.InterNetwork)
            .GroupBy(reading => reading.Address).Select(group => (Address: group.Key, Count: group.Count()))
            .OrderByDescending(group => group.Count).Take(2).ToArray();
        return groups.Length > 0 && (groups.Length == 1 || groups[0].Count > groups[1].Count) ? groups[0].Address : null;
    }

    private static Task<IReadOnlyDictionary<string, ProbeReading>> CheckServicesAsync(HttpClient client,
        IReadOnlyList<string> names, bool bypassBackoff, CancellationToken token) =>
        ReadManyAsync(names, name => name switch
        {
            CountryIs => ReadAsync(client, new Uri("https://api.country.is/"), body => ParseJsonAddress(body, "country", null),
                ProbeKind.Address, bypassBackoff, token),
            Cloudflare => ReadAsync(client, new Uri("https://www.cloudflare.com/cdn-cgi/trace"), ParseTrace,
                ProbeKind.Address, bypassBackoff, token),
            _ => ReadAsync(client, new Uri($"https://{name}/"), body => ParseAddress(body.Trim(), null, AddressFamily.InterNetwork),
                ProbeKind.Address, bypassBackoff, token)
        });

    private static async Task<IReadOnlyDictionary<string, ProbeReading>> CheckRoutesAsync(HttpClient client, bool deep, CancellationToken token)
    {
        long epoch;
        lock (CacheLock)
        {
            epoch = networkEpoch;
            var cached = cachedRoutes;
            if (!deep && cached?.Client == client && cached.Epoch == epoch && Stopwatch.GetElapsedTime(cached.CheckedAt) < TimeSpan.FromSeconds(15))
                return cached.Readings;
        }

        var readings = await ReadManyAsync(TraceHosts, host => ReadAsync(client, new Uri($"https://{host}/cdn-cgi/trace"),
            ParseTrace, ProbeKind.Route, bypassBackoff: deep, token)).ConfigureAwait(false);
        lock (CacheLock)
        {
            if (!deep && networkEpoch == epoch && !token.IsCancellationRequested)
                cachedRoutes = new RouteCache(client, epoch, Stopwatch.GetTimestamp(), readings);
        }
        return readings;
    }

    private static async Task<ProbeReading?> ReadIpv6Async(HttpClient client, bool bypassBackoff, CancellationToken token) =>
        await ReadAsync(client, new Uri("https://v6.ident.me/json"), body => ParseJsonAddress(body, "cc", AddressFamily.InterNetworkV6),
            ProbeKind.Address, bypassBackoff, token).ConfigureAwait(false);

    private static async Task<IReadOnlyDictionary<IPAddress, string?>> ResolveCountriesAsync(HttpClient client,
        IReadOnlyList<IpObservation> external, CancellationToken token)
    {
        var addresses = external.Select(answer => answer.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork).Distinct().ToArray();
        var readings = await Task.WhenAll(addresses.Select(address => ReadCountryAsync(client, address, token))).ConfigureAwait(false);
        return addresses.Zip(readings).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    private static async Task<string?> ReadCountryAsync(HttpClient client, IPAddress address, CancellationToken token)
    {
        if (CachedCountry(address) is { } existing)
            return existing.Country;

        foreach (var source in GeoSources(address))
        {
            var reading = await ReadGeoAsync(client, source, address, token).ConfigureAwait(false);
            if (reading.Observation is { Country: { } country } observation)
            {
                RememberCountry(observation, token);
                return country;
            }
        }

        return null;
    }

    private static async Task<IReadOnlyDictionary<string, ProbeReading>> LookupAllCountriesAsync(HttpClient client, IPAddress address,
        CancellationToken token)
    {
        var sources = GeoSources(address);
        var values = await Task.WhenAll(sources.Select(source => ReadGeoAsync(client, source, address, token))).ConfigureAwait(false);
        if (CachedCountry(address) is null && values.FirstOrDefault(reading => reading.Observation?.Country is not null)?.Observation is { } first)
            RememberCountry(first, token);
        return sources.Zip(values).ToDictionary(pair => pair.First.Host, pair => pair.Second);
    }

    private static IpObservation? CachedCountry(IPAddress address)
    {
        lock (CacheLock)
        {
            return Countries.TryGetValue(address, out var value) && DateTimeOffset.UtcNow - value.CheckedAt < TimeSpan.FromHours(24)
                ? value.Observation : null;
        }
    }

    private static void RememberCountry(IpObservation value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (CacheLock)
        {
            Countries[value.Address] = new CountryEntry(value, DateTimeOffset.UtcNow);
            if (Countries.Count > 64)
                Countries.Remove(Countries.MinBy(entry => entry.Value.CheckedAt).Key);
        }
    }

    private sealed record GeoSource(string Host, string Url, string Field);

    private static GeoSource[] GeoSources(IPAddress address)
    {
        var ip = Uri.EscapeDataString(address.ToString());
        return
        [
            new("ipinfo.io", $"https://ipinfo.io/{ip}/json", "country"),
            new("ipapi.co", $"https://ipapi.co/{ip}/json/", "country_code"),
            new("api.country.is", $"https://api.country.is/{ip}", "country"),
            new("ifconfig.co", $"https://ifconfig.co/json?ip={ip}", "country_iso")
        ];
    }

    private static Task<ProbeReading> ReadGeoAsync(HttpClient client, GeoSource source, IPAddress address, CancellationToken token) =>
        ReadAsync(client, new Uri(source.Url), body =>
        {
            var answer = ParseJsonAddress(body, source.Field, address.AddressFamily);
            if (!answer.Address.Equals(address) || answer.Country is null)
                throw new FormatException();
            return answer;
        }, ProbeKind.Geo, bypassBackoff: false, token);

    private static async Task<IReadOnlyDictionary<string, ProbeReading>> ReadManyAsync(
        IReadOnlyList<string> hosts, Func<string, Task<ProbeReading>> read)
    {
        var results = await Task.WhenAll(hosts.Select(read)).ConfigureAwait(false);
        return hosts.Zip(results).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    private static async Task<ProbeReading> ReadAsync(HttpClient client, Uri uri, Func<string, IpObservation> parse,
        ProbeKind kind, bool bypassBackoff, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var service = (kind, uri.Host);
        long epoch;
        lock (CacheLock)
        {
            epoch = networkEpoch;
            if (!bypassBackoff && Backoffs.TryGetValue(service, out var state) && state.Until > DateTimeOffset.UtcNow)
                return new ProbeReading(null, "Пауза после ограничения запросов сервиса");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.UserAgent.ParseAdd("SafeNet");
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode is >= 500 and <= 599)
            {
                if (!bypassBackoff)
                    SetBackoff(service, epoch, response.Headers.RetryAfter);
                return new ProbeReading(null, response.StatusCode == HttpStatusCode.TooManyRequests
                    ? "Слишком много запросов" : $"Ошибка сервиса HTTP {(int)response.StatusCode}");
            }

            response.EnsureSuccessStatusCode();
            var value = parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            lock (CacheLock)
            {
                if (!bypassBackoff && epoch == networkEpoch)
                    Backoffs.Remove(service);
            }
            return new ProbeReading(value);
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

    private static void SetBackoff((ProbeKind Kind, string Host) service, long epoch, RetryConditionHeaderValue? header)
    {
        lock (CacheLock)
        {
            if (epoch != networkEpoch)
                return;
            var now = DateTimeOffset.UtcNow;
            var requested = header?.Delta ?? (header?.Date is { } until ? until - now : (TimeSpan?)null);
            var defaultSeconds = service.Kind == ProbeKind.Geo ? 600 : 60;
            if (service.Kind != ProbeKind.Geo && Backoffs.TryGetValue(service, out var previous))
                defaultSeconds = (int)Math.Min(previous.Delay.TotalSeconds * 2, 3600);
            var delay = TimeSpan.FromSeconds(Math.Clamp(requested?.TotalSeconds ?? defaultSeconds, 1, 3600));
            Backoffs[service] = new Backoff(now + delay, delay);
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
        return leak ? "Возможна утечка DNS через обычный сетевой адаптер" : "По списку DNS-серверов признаков обхода туннеля нет";
    }
}
