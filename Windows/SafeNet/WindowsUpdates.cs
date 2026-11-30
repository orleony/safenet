using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeNet;

internal sealed record WindowsRelease(string Version, Uri Url, string Sha256, long Size)
{
    internal byte[] Manifest { get; init; } = [];
    internal string Signature { get; init; } = "";
}

internal static partial class WindowsUpdates
{
    private const long MaxArchiveBytes = 128 * 1024 * 1024;
    private const int MaxManifestBytes = 32 * 1024;
    private const int MaxSignatureBytes = 1024;
    private const string ManifestFile = "update.json";
    private const string SignatureFile = ManifestFile + ".sig";
    private const string ArchiveFile = "SafeNet.zip";
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly Assembly CurrentAssembly = typeof(WindowsUpdates).Assembly;
    private static readonly Version CurrentVersion = CurrentAssembly.GetName().Version ?? new Version(0, 0, 0);

    internal static bool IsConfigured => ReadConfiguration() is not null;

    internal static async Task<WindowsRelease?> CheckAsync(CancellationToken token)
    {
        if (ReadConfiguration() is not { } config)
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var signatureUri = new UriBuilder(config.Feed) { Path = config.Feed.AbsolutePath + ".sig" }.Uri;
        var manifest = DownloadSmallAsync(config.Feed, MaxManifestBytes, timeout.Token);
        var signature = DownloadSmallAsync(signatureUri, MaxSignatureBytes, timeout.Token);
        await Task.WhenAll(manifest, signature).ConfigureAwait(false);
        var release = VerifyManifest(await manifest.ConfigureAwait(false), Encoding.ASCII.GetString(await signature.ConfigureAwait(false)), config.Key);
        return ParseVersion(release.Version) > CurrentVersion ? release : null;
    }

    internal static async Task<string> StageAsync(WindowsRelease release, CancellationToken token)
    {
        var config = ReadConfiguration() ?? throw new InvalidOperationException("Источник обновлений Windows не настроен.");
        // Never trust fields assembled by a caller; reparse the bytes covered by the signature.
        var verified = VerifyManifest(release.Manifest, release.Signature, config.Key);
        if (ParseVersion(verified.Version) <= CurrentVersion)
            throw new InvalidDataException("Обновление должно быть новее установленной версии.");

        var root = StageRoot();
        EnsureNoLinks(root);
        Directory.CreateDirectory(root);
        var stage = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var response = await OpenResponseAsync(verified.Url, timeout.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (var archive = new FileStream(Path.Combine(stage, ArchiveFile), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await CopyBoundedAsync(body, archive, verified.Size, timeout.Token).ConfigureAwait(false);
                if (archive.Length != verified.Size)
                    throw new InvalidDataException("Размер архива обновления не совпал с манифестом.");
                await archive.FlushAsync(timeout.Token).ConfigureAwait(false);
            }

            await using (var archive = File.OpenRead(Path.Combine(stage, ArchiveFile)))
                VerifyArchiveHash(archive, verified);

            await File.WriteAllBytesAsync(Path.Combine(stage, ManifestFile), release.Manifest, timeout.Token).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stage, SignatureFile), release.Signature, Encoding.ASCII, timeout.Token)
                .ConfigureAwait(false);
            return stage;
        }
        catch
        {
            DeleteStageFiles(stage);
            throw;
        }
    }

    internal static WindowsRelease VerifyManifest(byte[] manifest, string signature, string key)
    {
        if (manifest.Length is 0 or > MaxManifestBytes || signature.Length is 0 or > MaxSignatureBytes)
            throw new InvalidDataException("Некорректный манифест обновления.");
        using var verifier = ImportKey(key);
        var signed = Convert.FromBase64String(signature.Trim());
        if (!verifier.VerifyData(manifest, signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("Подпись манифеста обновления неверна.");

        var payload = JsonSerializer.Deserialize<Manifest>(manifest);
        if (payload?.Version is not { } version || ReadHttpsUri(payload.Url) is not { } url
            || payload.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)
            || payload.Size is <= 0 or > MaxArchiveBytes)
        {
            throw new InvalidDataException("Некорректное содержание манифеста обновления.");
        }

        _ = ParseVersion(version);
        return new WindowsRelease(version, url, hash, payload.Size) { Manifest = manifest, Signature = signature };
    }

    private sealed record Manifest(
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("sha256")] string? Sha256,
        [property: JsonPropertyName("size")] long Size);

    private static (Uri Feed, string Key)? ReadConfiguration()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SAFENET_CONFIG_DIR")))
            return null;

        var metadata = CurrentAssembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        var feed = ReadHttpsUri(metadata.FirstOrDefault(item => item.Key == "SafeNetWindowsUpdateFeed")?.Value);
        var key = metadata.FirstOrDefault(item => item.Key == "SafeNetWindowsUpdateKey")?.Value;
        if (feed is null || string.IsNullOrWhiteSpace(key))
            return null;

        try
        {
            using var verifier = ImportKey(key);
            return (feed, key);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static ECDsa ImportKey(string key)
    {
        var der = Convert.FromBase64String(key);
        var verifier = ECDsa.Create();
        try
        {
            verifier.ImportSubjectPublicKeyInfo(der, out int read);
            if (read != der.Length || verifier.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                throw new CryptographicException("Для обновлений требуется открытый ключ P-256.");
            return verifier;
        }
        catch
        {
            verifier.Dispose();
            throw;
        }
    }

    private static Uri? ReadHttpsUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    private static Version ParseVersion(string value)
    {
        if (Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision < 0
            && value == version.ToString(3))
        {
            return new Version(version.Major, version.Minor, version.Build, 0);
        }

        throw new InvalidDataException("Версия обновления должна иметь вид x.y.z.");
    }

    private static async Task<byte[]> DownloadSmallAsync(Uri url, int maxBytes, CancellationToken token)
    {
        using var response = await OpenResponseAsync(url, token).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var result = new MemoryStream();
        await CopyBoundedAsync(body, result, maxBytes, token).ConfigureAwait(false);
        return result.ToArray();
    }

    private static async Task<HttpResponseMessage> OpenResponseAsync(Uri url, CancellationToken token)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return response;

            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                    or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                {
                    response.EnsureSuccessStatusCode();
                }

                var location = response.Headers.Location;
                if (location is null || ReadHttpsUri(new Uri(url, location).AbsoluteUri) is not { } next)
                    throw new InvalidDataException("Сервер перенаправил загрузку обновления вне HTTPS.");
                url = next;
            }
        }

        throw new InvalidDataException("Слишком много перенаправлений загрузки обновления.");
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, long maxBytes, CancellationToken token)
    {
        byte[] buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            int count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0)
                return;
            total += count;
            if (total > maxBytes)
                throw new InvalidDataException("Данные обновления превышают разрешённый размер.");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
    }

    internal static void VerifyArchiveHash(Stream archive, WindowsRelease release)
    {
        if (archive.Length != release.Size
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(archive), Convert.FromHexString(release.Sha256)))
        {
            throw new InvalidDataException("Архив обновления не соответствует хешу и размеру в подписанном манифесте.");
        }
        archive.Position = 0;
    }
}
