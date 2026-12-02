using SafeNet;
using System.Collections.Concurrent;
using System.Drawing;
using System.Net;
using System.Net.Http.Headers;

using var handler = new Fixture();
using var client = new HttpClient(handler);
var settings = new SafeNetSettings { Apps = [new AppRule("fixture.exe", "SafeNet test fixture")] };
var facts = new NetworkFacts(true, "adapter", "Ethernet", "192.168.9.1", "192.168.9.0/24", "02:aa:bb:cc:dd:01",
    true, false, false, [new NetworkResolver("192.168.9.1", "Ethernet", false)]);
int checks = 0;
async Task<DiagnosticsSnapshot> CheckNetwork(SafeNetSettings? cfg = null, bool deep = false, bool full = false, CancellationToken token = default)
    => await DiagnosticsProbe.CheckAsync(client, cfg ?? settings, deep, () => facts, token, full);

var first = await CheckNetwork();
Check(first.Services.Count == 6 && first.Routes.Count == 5 && first.Ipv6?.Observation is not null, "startup full fan-out");
Check(first.Protection.External.All(value => value.Country == "NL"), "priority GeoIP beats provider's embedded country");
Check(handler.Count("ipinfo.io") == 1 && handler.Count("ipapi.co") == 0, "country derived once per address from first source");
Check(first.DnsStatus.Contains("Возможна") && first.Protection.DnsLeak, "DNS heuristic is marked possible");
Check(first.Network.HasGlobalIpv6 == false && first.Ipv6?.Observation is not null, "observed IPv6 is not hidden by local heuristic");

handler.Clear();
var cheap = await CheckNetwork();
Check(handler.Requests.ToArray().Order().SequenceEqual(new[] { "api.ipify.org/", "www.cloudflare.com/cdn-cgi/trace" }), "steady route uses exactly two known cheap sources");
Check(cheap.Services.Count == 6 && cheap.Ipv6 == first.Ipv6, "cheap poll retains last full answers");
handler.Clear();
handler.Address = "203.0.113.12";
var changed = await CheckNetwork();
Check(handler.Count("api.ipify.org") == 2 && handler.Count("www.cloudflare.com") == 2 && handler.Count("checkip.amazonaws.com") == 1,
    "new exit forces full check");
Check(DiagnosticsProbe.UniqueAddressWithQuorum(changed.Protection.External, 2)?.ToString() == handler.Address, "replacement address verified across full check");
Check(handler.Count("ipinfo.io") == 1, "new address gets new country lookup");

handler.Clear();
DiagnosticsProbe.InvalidateCachedRoutes();
await CheckNetwork();
Check(handler.Count("checkip.amazonaws.com") == 1 && handler.Count("api.anthropic.com") == 1 && handler.Count("ipinfo.io") == 0,
    "network change resets route and full snapshots while exact-IP geography remains cached");
handler.Clear();
await CheckNetwork(full: true);
Check(handler.Count("checkip.amazonaws.com") == 1 && handler.Count("api.anthropic.com") == 1, "manual check forces full network read");
handler.Clear();
handler.CloudflareAddress = "198.51.100.7";
var split = await CheckNetwork(full: true);
Check(split.Report.HasDifferentRoutes && split.Protection.External.Any(value => value.Address.ToString() == "198.51.100.7" && value.Country == "DE"),
    "split addresses retain exact-IP geolocation");
Check(split.Protection.External.Where(value => value.Address.ToString() == handler.Address).All(value => value.Country == "NL"),
    "split country never copied to other address");

var onlyCloudflare = settings with { IpServices = ["Cloudflare"], MinimumAgreement = 1, CheckIpv6 = false, CheckRoutes = false };
handler.Clear();
var only = await CheckNetwork(onlyCloudflare);
Check(only.Protection.External.Count == 1 && handler.Requests.ToArray().SequenceEqual(new[] { "www.cloudflare.com/cdn-cgi/trace" }),
    "only enabled providers contacted and counted");
handler.Clear();
var deep = await CheckNetwork(onlyCloudflare, deep: true);
Check(deep.Services.Count == 6 && deep.Geo.Count == 4 && deep.Routes.Count == 5 && deep.Ipv6 is not null, "deep shows all sources with switches off");
Check(deep.Protection.External.Count == 1 && deep.Protection.Routes.Count == 0 && deep.Protection.Ipv6 is null,
    "disabled services don't count toward active protection");
handler.Clear();
var empty = await CheckNetwork(onlyCloudflare with { IpServices = [] }, full: true);
Check(empty.Protection.External.Count == 0 && handler.Requests.Count == 0, "empty selection cannot grant protection");

var onlyCountry = onlyCloudflare with { IpServices = ["country.is"] };
handler.Clear();
handler.CountryStatus = HttpStatusCode.TooManyRequests;
await CheckNetwork(onlyCountry, full: true);
await CheckNetwork(onlyCountry);
Check(handler.Count("api.country.is") == 1, "429 is backed off");
handler.Clear();
var manual = await CheckNetwork(onlyCountry, deep: true);
Check(handler.Count("api.country.is") >= 1 && manual.Services["country.is"].Observation is null, "deep check observes rate-limited provider without using stale data");
handler.Clear();
handler.CountryStatus = HttpStatusCode.ServiceUnavailable;
await CheckNetwork(onlyCountry, full: true);
await CheckNetwork(onlyCountry);
Check(handler.Count("api.country.is") == 1, "5xx is backed off");
handler.Clear();
handler.CountryStatus = HttpStatusCode.Forbidden;
await CheckNetwork(onlyCountry, full: true);
await CheckNetwork(onlyCountry);
Check(handler.Count("api.country.is") == 2, "non-rate-limit HTTP status can be retried");
handler.Clear();
handler.CountryStatus = HttpStatusCode.OK;
await CheckNetwork(onlyCountry, full: true);
Check(handler.Count("api.country.is") == 1, "manual retry resets provider backoff");

Check(DiagnosticsProbe.UniqueAddressWithQuorum([new(IPAddress.Parse("192.0.2.1"), "NL"),
    new(IPAddress.Parse("2001:db8::1"), "DE")], 1)?.ToString() == "192.0.2.1", "IPv4 takes quorum precedence when present");
using var cancel = new CancellationTokenSource();
cancel.Cancel();
try
{
    await CheckNetwork(token: cancel.Token);
    throw new InvalidOperationException("The diagnostics check ignored cancellation.");
}
catch (OperationCanceledException) { checks++; }
var mainWork = new Rectangle(0, 0, 1920, 1040);
var sideWork = new Rectangle(-1920, -40, 1920, 1040);
var menu = new Size(326, 395);
Check(TrayPlacement.Place(mainWork, new Point(1900, 1060), menu, 8) == new Point(1586, 637),
    "menu opens above the bottom tray and stays inside the right edge");
Check(TrayPlacement.Place(mainWork, new Point(80, 5), menu, 8) == new Point(8, 13),
    "menu opens below a top taskbar and stays inside the left edge");
Check(TrayPlacement.Place(sideWork, new Point(-1870, 545), menu, 8) == new Point(-1912, 142),
    "menu uses negative coordinates for the selected monitor");
Console.WriteLine($"{checks} diagnostics and tray placement assertions passed.");

void Check(bool valid, string subject)
{
    if (!valid)
        throw new InvalidOperationException(subject);
    checks++;
}

sealed class Fixture : HttpMessageHandler
{
    public ConcurrentQueue<string> Requests { get; } = new();
    public string Address { get; set; } = "203.0.113.11";
    public string? CloudflareAddress { get; set; }
    public HttpStatusCode CountryStatus { get; set; } = HttpStatusCode.OK;
    public void Clear() => Requests.Clear();
    public int Count(string host) => Requests.Count(request => request.StartsWith(host + "/", StringComparison.Ordinal));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var u = request.RequestUri!;
        Requests.Enqueue(u.Host + u.AbsolutePath);
        var ip = u.Host == "www.cloudflare.com" && CloudflareAddress is not null ? CloudflareAddress : Address;
        var geoIp = u.AbsolutePath.Contains("198.51.100.7") ? "198.51.100.7" : Address;
        var country = geoIp == Address ? "NL" : "DE";
        var body = u.Host switch
        {
            "api.country.is" => $"{{\"ip\":\"{ip}\",\"country\":\"US\"}}",
            "v6.ident.me" => """{"ip":"2001:db8::9","cc":"NL"}""",
            "ipinfo.io" => $"{{\"ip\":\"{geoIp}\",\"country\":\"{country}\"}}",
            "ipapi.co" => $"{{\"ip\":\"{geoIp}\",\"country_code\":\"{country}\"}}",
            "ifconfig.co" => $"{{\"ip\":\"{geoIp}\",\"country_iso\":\"{country}\"}}",
            "www.cloudflare.com" or "api.anthropic.com" or "claude.ai" or "chatgpt.com" or "api.openai.com" or "www.perplexity.ai"
                => $"ip={ip}\nloc=US\n",
            "api.ipify.org" or "checkip.amazonaws.com" or "ipv4.icanhazip.com" or "v4.ident.me" => ip,
            _ => throw new InvalidOperationException("Unexpected host " + u.Host)
        };
        var response = new HttpResponseMessage(u.Host == "api.country.is" ? CountryStatus : HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        };
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
        return Task.FromResult(response);
    }
}
