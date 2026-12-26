using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RaysLoader.Services;

/// <param name="TrustedPaths">The only paths on Codeberg that this asset may come from.</param>
internal sealed record GalleryDlAsset(string Name, long Size, Uri Url, IReadOnlyList<string> TrustedPaths);

internal sealed record GalleryDlRelease(ReleaseVersion Version, GalleryDlAsset Executable, GalleryDlAsset Checksums);

internal sealed record GalleryDlDownloadLimits
{
    /// <summary>For one small document, including its redirects.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Without any data while the executable downloads.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>For the executable, including every attempt.</summary>
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public int MaximumAttempts { get; init; } = 3;
    public TimeSpan RetryPause { get; init; } = TimeSpan.FromSeconds(2);
    public int MaximumRedirects { get; init; } = 3;
    public int MaximumMetadataLength { get; init; } = 1024 * 1024;
    public int MaximumChecksumsLength { get; init; } = 64 * 1024;

    /// <summary>Several times what a release takes.</summary>
    public long MaximumExecutableLength { get; init; } = 128 * 1024 * 1024;
}

/// <summary>
/// Reads the latest stable release of the official gallery-dl project. Everything that it answers
/// is untrusted: only the exact addresses of one release are ever asked, also after a redirect.
/// </summary>
internal sealed partial class GalleryDlReleaseSource
{
    private const string ExecutableName = "gallery-dl.exe";
    private const string ChecksumsName = "SHA256SUMS";
    private const string Host = "codeberg.org";
    private const string LatestPath = "/api/v1/repos/mikf/gallery-dl/releases/latest";
    private const string ReleasesPath = "/mikf/gallery-dl/releases";

    private readonly HttpClient _client;
    private readonly GalleryDlDownloadLimits _limits;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public GalleryDlReleaseSource() : this(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, new GalleryDlDownloadLimits(), Task.Delay) { }

    /// <param name="handler">It must not follow redirects itself.</param>
    internal GalleryDlReleaseSource(HttpMessageHandler handler, GalleryDlDownloadLimits limits, Func<TimeSpan, CancellationToken, Task> delay)
    {
        // Every request has its own limit.
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("RaysLoader");
        _limits = limits;
        _delay = delay;
    }

    /// <exception cref="GalleryDlException">It could not be read, or it is not exactly what a stable release looks like.</exception>
    public async Task<GalleryDlRelease> GetLatestAsync(CancellationToken cancellationToken)
    {
        var document = await ReadDocumentAsync(new Uri($"https://{Host}{LatestPath}"), [LatestPath], _limits.MaximumMetadataLength, cancellationToken).ConfigureAwait(false);
        ReleaseDocument? release;
        try
        {
            release = JsonSerializer.Deserialize<ReleaseDocument>(document);
        }
        catch (JsonException exception)
        {
            throw new GalleryDlException("Codeberg returned release information that could not be read.", exception);
        }

        if (release is not { Draft: false, Prerelease: false, Tag: { } tag, Assets: { } assets } ||
            !ReleaseVersion.TryParseTag(tag, out var version) || tag != $"v{version}" ||
            release.Page != $"https://{Host}{ReleasesPath}/tag/{tag}")
        {
            throw new GalleryDlException("The latest gallery-dl release is not a stable release of the official project.");
        }

        return new GalleryDlRelease(
            version,
            FindAsset(assets, tag, ExecutableName, _limits.MaximumExecutableLength),
            FindAsset(assets, tag, ChecksumsName, _limits.MaximumChecksumsLength));
    }

    /// <summary>Returns the SHA-256 hash that the release gives for its executable.</summary>
    public async Task<string> GetExecutableHashAsync(GalleryDlRelease release, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetString(
            await ReadDocumentAsync(release.Checksums.Url, release.Checksums.TrustedPaths, _limits.MaximumChecksumsLength, cancellationToken).ConfigureAwait(false));
        // Also counts lines in another form, because they could contradict the one that can be read.
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.EndsWith(" " + ExecutableName, StringComparison.OrdinalIgnoreCase) || line.EndsWith("*" + ExecutableName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return lines.Length == 1 && ChecksumRegex().Match(lines[0]) is { Success: true } match
            ? match.Groups["hash"].Value
            : throw new GalleryDlException($"The gallery-dl release does not have exactly one valid SHA-256 checksum for {ExecutableName}.");
    }

    /// <summary>Writes exactly as many bytes as the release announced. Whether they are the right ones is not checked here.</summary>
    /// <exception cref="IOException">The output could not be written.</exception>
    public async Task DownloadExecutableAsync(GalleryDlRelease release, Stream output, CancellationToken cancellationToken)
    {
        var asset = release.Executable;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_limits.DownloadTimeout);
        try
        {
            await RetryAsync(_limits.StallTimeout, async stall =>
            {
                // Nothing of an earlier attempt.
                output.SetLength(0);
                using var response = await SendAsync(asset.Url, asset.TrustedPaths, stall.Token).ConfigureAwait(false);
                if (response.Content.Headers.ContentLength is { } announced && announced != asset.Size) throw WrongSize();
                await CopyAsync(response, output, asset.Size, WrongSize, stall.Token, () => stall.CancelAfter(_limits.StallTimeout)).ConfigureAwait(false);
                return output.Length == asset.Size ? true : throw WrongSize();
            }, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GalleryDlException("Downloading gallery-dl took too long. Try again later.", exception);
        }

        static GalleryDlException WrongSize() => new("The downloaded gallery-dl does not have the size that the release gives.");
    }

    private static GalleryDlAsset FindAsset(IReadOnlyList<AssetDocument?> assets, string tag, string name, long maximumSize)
    {
        // Another spelling would be the same file on Windows, so it makes the release ambiguous.
        var matches = assets.Where(asset => name.Equals(asset?.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (assets.Contains(null) || matches.Length != 1 || matches[0] is not { } found || found.Name != name)
            throw new GalleryDlException($"The gallery-dl release does not have exactly one {name}.");
        if (found.Size <= 0 || found.Size > maximumSize) throw new GalleryDlException($"The size of {name} in the gallery-dl release is not plausible.");

        List<string> paths = [$"{ReleasesPath}/download/{tag}/{name}"];
        // Codeberg can also name an upload by its identity, or redirect to that.
        if (Guid.TryParseExact(found.Uuid, "D", out var uuid)) paths.Add($"/attachments/{uuid:D}");
        return Uri.TryCreate(found.Url, UriKind.Absolute, out var url) && IsTrusted(url, paths)
            ? new GalleryDlAsset(name, found.Size, url, paths)
            : throw new GalleryDlException($"The address of {name} in the gallery-dl release is not one of the official project.");
    }

    private static bool IsTrusted(Uri url, IReadOnlyList<string> paths) =>
        url.Scheme == Uri.UriSchemeHttps && url.Host == Host && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0 &&
        paths.Contains(url.AbsolutePath, StringComparer.Ordinal);

    private Task<byte[]> ReadDocumentAsync(Uri url, IReadOnlyList<string> trustedPaths, int maximumLength, CancellationToken cancellationToken) =>
        RetryAsync(_limits.RequestTimeout, async timeout =>
        {
            using var response = await SendAsync(url, trustedPaths, timeout.Token).ConfigureAwait(false);
            using var document = new MemoryStream();
            await CopyAsync(response, document, maximumLength, () => new GalleryDlException("Codeberg returned more data than expected."), timeout.Token).ConfigureAwait(false);
            return document.ToArray();
        }, cancellationToken);

    /// <param name="received">Called for every piece of data.</param>
    private static async Task CopyAsync(
        HttpResponseMessage response, Stream output, long maximumLength, Func<GalleryDlException> tooLong, CancellationToken cancellationToken, Action? received = null)
    {
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int read;
            try
            {
                read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException exception)
            {
                // Unlike a problem with the output, this one can be temporary.
                throw new HttpRequestException("The connection was closed.", exception);
            }

            if (read == 0) return;
            total += read;
            if (total > maximumLength) throw tooLong();
            received?.Invoke();
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Follows redirects itself, so that every address is checked before it is asked.</summary>
    /// <exception cref="HttpRequestException">It failed in a way that may be temporary.</exception>
    private async Task<HttpResponseMessage> SendAsync(Uri url, IReadOnlyList<string> trustedPaths, CancellationToken cancellationToken)
    {
        for (var redirects = 0; ; redirects++)
        {
            var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.OK) return response;

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects >= _limits.MaximumRedirects || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(url, location, out var next) || !IsTrusted(next, trustedPaths))
                    {
                        throw new GalleryDlException("Codeberg answered with a redirect that is not part of the official release.");
                    }

                    url = next;
                    continue;
                }

                if (status is 408 or >= 500) throw new HttpRequestException(null, null, response.StatusCode);
                throw new GalleryDlException(status == 429
                    ? "Codeberg is limiting requests. Try again later."
                    : $"Codeberg refused the request for gallery-dl (HTTP {status}). Try again later.");
            }
        }
    }

    /// <summary>Repeats what can be temporary: no connection, no answer in time, or a problem of the server.</summary>
    private async Task<T> RetryAsync<T>(TimeSpan timeout, Func<CancellationTokenSource, Task<T>> request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(timeout);
                try
                {
                    return await request(limit).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    if (attempt >= _limits.MaximumAttempts)
                        throw new GalleryDlException("Codeberg could not be reached. Check your internet connection and try again.", exception);
                }
            }

            await _delay(_limits.RetryPause * attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    // The form of sha256sum: a space or an asterisk before the name tells how it read the file.
    [GeneratedRegex(@"\A(?<hash>[0-9A-Fa-f]{64}) [ *]gallery-dl\.exe\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumRegex();

    private sealed record ReleaseDocument(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("html_url")] string? Page,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("prerelease")] bool? Prerelease,
        [property: JsonPropertyName("assets")] IReadOnlyList<AssetDocument?>? Assets);

    private sealed record AssetDocument(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("uuid")] string? Uuid,
        [property: JsonPropertyName("browser_download_url")] string? Url);
}
