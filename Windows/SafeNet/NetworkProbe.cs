using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeNet;

internal static class NetworkProbe
{
    internal static async Task<(IPAddress Address, string? Country)> CheckAsync(
        HttpClient http, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync("https://api.country.is/", cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var result = await JsonSerializer.DeserializeAsync<ProviderResponse>(body, cancellationToken: cancellationToken);

        if (result?.Ip is not string ip || ip.Contains('%') || !IPAddress.TryParse(ip, out var address)
            || (address.AddressFamily == AddressFamily.InterNetwork && ip != address.ToString()))
        {
            throw new FormatException("IP lookup returned an invalid address.");
        }

        var country = result.Country is { Length: 2 } code && code.All(char.IsAsciiLetter)
            ? code.ToUpperInvariant()
            : null;
        return (address, country);
    }

    private sealed record ProviderResponse(
        [property: JsonPropertyName("ip")] string? Ip,
        [property: JsonPropertyName("country")] string? Country);
}
