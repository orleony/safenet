using System.IO;
using System.Net;
using System.Net.Sockets;

namespace SafeNet;

internal static class AllowRules
{
    internal static bool HasRules(string text) => Parse(text).Any(rule => rule.IsValid);

    internal static bool IsValid(string text) => Parse(text).All(rule => rule.IsValid);

    internal static bool Matches(IpObservation answer, string text) => Parse(text).Any(rule => rule.Matches(answer));

    internal static bool HasCountry(string text) => Parse(text).Any(rule => rule.Country is not null);

    internal static bool MatchesCountry(string country, string text) => Parse(text).Any(rule =>
        string.Equals(rule.Country, country, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<Rule> Parse(string text)
    {
        var separators = new[] { ' ', '\r', '\n', '\t', ',', ';' };
        foreach (var value in text.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (value.Length == 2 && value.All(char.IsAsciiLetter))
            {
                yield return new Rule(null, 0, value);
                continue;
            }

            var parts = value.Split('/', 2);
            var ip = parts[0];
            if (ip.Contains('%') || ip.Contains('[') || ip.Contains(']') ||
                !IPAddress.TryParse(ip, out var address) ||
                (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != ip))
            {
                yield return default;
                continue;
            }

            var width = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            int prefix = width;
            if (parts.Length == 2 && (parts[1].Length is 0 or > 3 ||
                                      !parts[1].All(char.IsAsciiDigit) ||
                                      !int.TryParse(parts[1], out prefix) || prefix > width))
            {
                yield return default;
                continue;
            }

            yield return new Rule(address, prefix, null);
        }
    }

    private readonly record struct Rule(IPAddress? Network, int Prefix, string? Country)
    {
        internal bool IsValid => Network is not null || Country is not null;

        internal bool Matches(IpObservation answer)
        {
            if (Country is not null)
                return string.Equals(Country, answer.Country, StringComparison.OrdinalIgnoreCase);
            if (Network is null || Network.AddressFamily != answer.Address.AddressFamily)
                return false;

            var expected = Network.GetAddressBytes();
            var actual = answer.Address.GetAddressBytes();
            int whole = Prefix / 8;
            int remaining = Prefix % 8;
            return expected.AsSpan(0, whole).SequenceEqual(actual.AsSpan(0, whole)) &&
                   (remaining == 0 || ((expected[whole] ^ actual[whole]) >> (8 - remaining)) == 0);
        }
    }
}

internal enum ProtectionVerdict
{
    Allowed, Offline, NoAllowList, NetworkChanging, Unconfirmed, AddressDisallowed, Ipv6Disallowed,
    DnsDisallowed, RouteDisallowed, RouteUnconfirmed
}

internal static class ProtectionPolicy
{
    internal static ProtectionVerdict Evaluate(SafeNetSettings settings, AppRule app, ProtectionReading? network)
    {
        if (network?.Online == false)
            return settings.BlockWhenOffline ? ProtectionVerdict.Offline : ProtectionVerdict.Allowed;
        if (network?.Trusted == true)
            return ProtectionVerdict.Allowed;

        var allowed = app.Allowed ?? settings.Allowed;
        if (!AllowRules.HasRules(allowed))
            return ProtectionVerdict.NoAllowList;
        if (network is null)
            return ProtectionVerdict.NetworkChanging;
        if (settings.CheckIpv6 && network.External.Append(network.Ipv6).OfType<IpObservation>()
            .Any(answer => answer.Address.AddressFamily == AddressFamily.InterNetworkV6 && !AllowRules.Matches(answer, allowed)))
            return ProtectionVerdict.Ipv6Disallowed;
        if (settings.Dns == DnsMode.Block && network.DnsLeak)
            return ProtectionVerdict.DnsDisallowed;
        if (settings.CheckRoutes)
        {
            var hosts = RouteHosts(app.Path);
            var routes = network.Routes.Where(route => hosts is null || hosts.Contains(route.Key, StringComparer.OrdinalIgnoreCase))
                .Select(route => route.Value).OfType<IpObservation>().ToArray();
            if (routes.Any(route => !AllowRules.Matches(route, allowed)))
                return ProtectionVerdict.RouteDisallowed;
            if (network.Routes.Count > 0 && routes.Length == 0)
                return ProtectionVerdict.RouteUnconfirmed;
        }

        int minimum = Math.Max(1, settings.MinimumAgreement);
        var answers = network.External.Where(answer => answer.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (answers.Length == 0)
            answers = network.External.ToArray();

        var agreed = answers.GroupBy(answer => answer.Address).Where(group => group.Count() >= minimum).ToArray();
        if (agreed.Length == 1)
        {
            var countries = agreed[0].Select(answer => answer.Country).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var answer = new IpObservation(agreed[0].Key, countries.Length == 1 ? countries[0] : null);
            if (AllowRules.Matches(answer, allowed))
                return ProtectionVerdict.Allowed;
            return answer.Country is null && AllowRules.HasCountry(allowed)
                ? ProtectionVerdict.Unconfirmed : ProtectionVerdict.AddressDisallowed;
        }

        if (answers.Length >= Math.Max(2, minimum) &&
            answers.Select(answer => answer.Address).Distinct().Count() > 1 &&
            answers[0].Country is { } country &&
            answers.All(answer => string.Equals(answer.Country, country, StringComparison.OrdinalIgnoreCase)) &&
            AllowRules.MatchesCountry(country, allowed))
        {
            return ProtectionVerdict.Allowed;
        }

        return ProtectionVerdict.Unconfirmed;
    }

    private static string[]? RouteHosts(string path) => Path.GetFileNameWithoutExtension(path).ToLowerInvariant() switch
    {
        "claude" or "claude-code" => ["claude.ai", "api.anthropic.com"],
        "chatgpt" or "codex" => ["chatgpt.com", "api.openai.com"],
        "perplexity" => ["www.perplexity.ai"],
        _ => null
    };
}
