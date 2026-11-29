using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeNet;

internal sealed record IpObservation(IPAddress Address, string? Country);
internal sealed record ProbeReading(IpObservation? Observation, string? Error = null);

internal sealed record NetworkReport(ProbeReading CountryIs, ProbeReading Cloudflare)
{
    internal bool HasDifferentRoutes =>
        CountryIs.Observation is { } first && Cloudflare.Observation is { } second
        && first.Address.AddressFamily == second.Address.AddressFamily && !first.Address.Equals(second.Address);

    internal bool HasMixedAddressFamilies =>
        CountryIs.Observation is { } first && Cloudflare.Observation is { } second
        && first.Address.AddressFamily != second.Address.AddressFamily;

    internal IpObservation? Preferred
    {
        get
        {
            if (HasDifferentRoutes)
                return null;

            var first = CountryIs.Observation;
            var second = Cloudflare.Observation;
            if (first is null || second is null)
                return first ?? second;

            if (first.Address.Equals(second.Address))
                return first.Country is not null ? first : second;

            // Returning IPv4 and IPv6 is normal on a dual-stack connection.
            return first.Address.AddressFamily == AddressFamily.InterNetwork ? first : second;
        }
    }
}

internal static class NetworkProbe
{
    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // A fresh socket follows the current route, even when VPN changes go undetected by Windows.
        PooledConnectionLifetime = TimeSpan.Zero
    })
    {
        Timeout = TimeSpan.FromSeconds(7),
        MaxResponseContentBufferSize = 4096
    };

    internal static async Task<NetworkReport> CheckAsync(HttpClient http, CancellationToken cancellationToken)
    {
        var countryIs = ReadAsync(http, "https://api.country.is/", ParseCountryIs, cancellationToken);
        var cloudflare = ReadAsync(http, "https://www.cloudflare.com/cdn-cgi/trace", ParseTrace, cancellationToken);
        var readings = await Task.WhenAll(countryIs, cloudflare).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new NetworkReport(readings[0], readings[1]);
    }

    private static async Task<ProbeReading> ReadAsync(HttpClient http, string url,
        Func<string, IpObservation> parse, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new ProbeReading(parse(body));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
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

    private static IpObservation ParseCountryIs(string body)
    {
        var result = JsonSerializer.Deserialize<ProviderResponse>(body);
        return ParseAddress(result?.Ip, result?.Country);
    }

    private static IpObservation ParseTrace(string body)
    {
        string? ip = null;
        string? country = null;
        foreach (var line in body.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("ip=", StringComparison.Ordinal))
                ip ??= line[3..];
            else if (line.StartsWith("loc=", StringComparison.Ordinal))
                country ??= line[4..];
        }

        return ParseAddress(ip, country);
    }

    private static IpObservation ParseAddress(string? ip, string? country)
    {
        if (ip is null || ip.Contains('%') || !IPAddress.TryParse(ip, out var address)
            || (address.AddressFamily == AddressFamily.InterNetwork && ip != address.ToString()))
        {
            throw new FormatException("IP lookup returned an invalid address.");
        }

        var code = country is { Length: 2 } && country.All(char.IsAsciiLetter)
            ? country.ToUpperInvariant()
            : null;
        return new IpObservation(address, code);
    }

    private sealed record ProviderResponse(
        [property: JsonPropertyName("ip")] string? Ip,
        [property: JsonPropertyName("country")] string? Country);
}
