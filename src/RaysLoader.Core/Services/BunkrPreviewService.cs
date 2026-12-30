using System.Net;
using System.Text.RegularExpressions;
using RaysLoader.Models;

namespace RaysLoader.Services;

public interface IBunkrPreviewService
{
    /// <summary>
    /// Loads the small preview that the listing names for a file. Returns null when there is none
    /// that is safe to show. Only cancellation throws. It never requests the file itself.
    /// </summary>
    Task<byte[]?> LoadAsync(BunkrMediaItem item, CancellationToken cancellationToken);

    /// <summary>A preview that is still in memory. Requests nothing.</summary>
    byte[]? FindLoaded(Guid uuid);
}

internal sealed record BunkrPreviewLimits
{
    /// <summary>For one preview. Those seen so far take about a tenth of a megabyte.</summary>
    public int MaximumBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>In pixels. Decoding takes memory for every one of them, however small the file is.</summary>
    public int MaximumSide { get; init; } = 2048;

    public int MaximumAtOnce { get; init; } = 4;
    public int MaximumRedirects { get; init; } = 2;
    public long MaximumKeptBytes { get; init; } = 24 * 1024 * 1024;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// Loads previews for one open dialog and forgets them when it closes. The link comes from the
/// site, so it is only used when it points to the one known preview host and has the form of a
/// preview of the file. Another proxy in the settings gets a new connection and an empty memory.
/// </summary>
public sealed partial class BunkrPreviewService : IBunkrPreviewService, IDisposable
{
    // The host of every preview in the listings that were checked. It serves previews, not originals.
    internal const string PreviewHost = "static.scdn.st";

    private readonly BunkrPreviewLimits _limits;
    private readonly Func<string?> _readProxy;
    private readonly Func<string?, HttpMessageHandler?> _createHandler;
    private readonly SemaphoreSlim _turns;
    private readonly CancellationTokenSource _lifetime = new();

    // Guards the connection and the previews that were kept from it, which are in order of their last use.
    private readonly object _sync = new();
    private Connection? _connection;
    private readonly LinkedList<(Guid Uuid, byte[] Image)> _kept = [];
    private long _keptBytes;

    public BunkrPreviewService(ISettingsService settingsService)
        // The same proxy as for the listing, or the site would see this computer after all.
        : this(new BunkrPreviewLimits(), () => YtDlpArgumentBuilder.EffectiveProxy(settingsService.Current, request: null), CreateHandler) { }

    internal BunkrPreviewService(BunkrPreviewLimits limits, Func<string?> readProxy, Func<string?, HttpMessageHandler?> createHandler)
    {
        _limits = limits;
        _turns = new SemaphoreSlim(limits.MaximumAtOnce);
        _readProxy = readProxy;
        _createHandler = createHandler;
    }

    public byte[]? FindLoaded(Guid uuid)
    {
        // Forgets what came through another proxy.
        UseConnection();
        lock (_sync)
        {
            for (var node = _kept.First; node is not null; node = node.Next)
            {
                if (node.Value.Uuid != uuid) continue;
                _kept.Remove(node);
                _kept.AddFirst(node);
                return node.Value.Image;
            }
        }

        return null;
    }

    public async Task<byte[]?> LoadAsync(BunkrMediaItem item, CancellationToken cancellationToken)
    {
        if (item is not { Uuid: { } uuid, Thumbnail: { } link } || !IsAllowed(link, uuid) || _lifetime.IsCancellationRequested) return null;
        if (FindLoaded(uuid) is { } loaded) return loaded;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            await _turns.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                // Not before the turn, because the proxy can change while waiting for it.
                if (UseConnection() is not { } connection) return null;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, connection.Lifetime);
                // Counts from here, because waiting for a turn says nothing about the server.
                attempt.CancelAfter(_limits.Timeout);
                var image = await DownloadAsync(connection, link, uuid, attempt.Token).ConfigureAwait(false);
                return image is not null && Keep(connection, uuid, image) ? image : null;
            }
            finally
            {
                _turns.Release();
            }
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or NotSupportedException)
        {
            // Dropped, because its text can contain the link. The tile shows the file type instead.
            return null;
        }
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        // The semaphore and the token stay usable for requests that are still ending.
        _lifetime.Cancel();
        Connection? last;
        lock (_sync)
        {
            last = _connection;
            _connection = null;
            _kept.Clear();
            _keptBytes = 0;
        }

        last?.Close();
    }

    internal static bool IsAllowed(Uri link, Guid uuid) =>
        link is { IsAbsoluteUri: true, Scheme: "https", Host: PreviewHost, IsDefaultPort: true, UserInfo: "", Query: "", Fragment: "" } &&
        PreviewPathRegex().Match(link.AbsolutePath) is { Success: true } path &&
        path.Groups["file"].ValueSpan.Equals(uuid.ToString("D"), StringComparison.OrdinalIgnoreCase);

    // The form of every preview that was checked: a folder with a UUID of its own, then "thumbs", then the
    // UUID of the file. The page of an image puts another image extension before the last one. This is
    // known before the request, unlike the type in the answer.
    [GeneratedRegex(@"^/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}/thumbs/(?<file>[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})(?:\.(?:png|jpe?g))?\.png\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PreviewPathRegex();

    /// <summary>
    /// The connection for the proxy that the settings have now, or null once this is closed. When the
    /// proxy has changed, this ends every request over the old one and forgets its previews.
    /// </summary>
    private Connection? UseConnection()
    {
        Connection? old;
        Connection current;
        lock (_sync)
        {
            if (_lifetime.IsCancellationRequested) return null;
            var proxy = _readProxy();
            if (_connection is { } connection && connection.Proxy == proxy) return connection;
            old = _connection;
            _connection = current = new Connection(proxy, _createHandler);
            _kept.Clear();
            _keptBytes = 0;
        }

        // Outside the lock, because it can run other code at once.
        old?.Close();
        return current;
    }

    private async Task<byte[]?> DownloadAsync(Connection connection, Uri link, Guid uuid, CancellationToken cancellationToken)
    {
        if (connection.Client is not { } client) return null;
        for (var redirects = 0; ; redirects++)
        {
            // Also before following a redirect, which must not go over a proxy that was replaced.
            if (!ReferenceEquals(UseConnection(), connection)) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                // A redirect has to pass the same check as the link in the listing.
                if (redirects >= _limits.MaximumRedirects || response.Headers.Location is not { } location || !Uri.TryCreate(link, location, out var next) || !IsAllowed(next, uuid)) return null;
                link = next;
                continue;
            }

            var content = response.Content;
            if (response.StatusCode is not HttpStatusCode.OK || content.Headers.ContentEncoding.Count > 0 ||
                content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not ("image/png" or "image/jpeg") ||
                content.Headers.ContentLength > _limits.MaximumBytes)
            {
                return null;
            }

            var image = await ReadAsync(content, cancellationToken).ConfigureAwait(false);
            return image is not null && PreviewImageHeader.ReadSize(image) is var (width, height) &&
                width >= 1 && height >= 1 && width <= _limits.MaximumSide && height <= _limits.MaximumSide ? image : null;
        }
    }

    /// <summary>Stops at the limit, because the server decides how much it sends whatever it announced.</summary>
    private async Task<byte[]?> ReadAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var image = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (image.Length + count > _limits.MaximumBytes) return null;
            image.Write(buffer, 0, count);
        }

        return image.ToArray();
    }

    /// <summary>Returns false when the preview came over a connection that is no longer used.</summary>
    private bool Keep(Connection connection, Guid uuid, byte[] image)
    {
        if (!ReferenceEquals(UseConnection(), connection)) return false;
        lock (_sync)
        {
            if (!ReferenceEquals(_connection, connection)) return false;
            if (_kept.Any(kept => kept.Uuid == uuid)) return true;
            _kept.AddFirst((uuid, image));
            _keptBytes += image.Length;
            while (_keptBytes > _limits.MaximumKeptBytes && _kept.Last is { } oldest)
            {
                _keptBytes -= oldest.Value.Image.Length;
                _kept.RemoveLast();
            }

            return true;
        }
    }

    /// <summary>
    /// Returns null for a proxy that cannot be used here. Then there are no previews, rather than
    /// previews that go around the proxy.
    /// </summary>
    /// <param name="proxy">As <see cref="YtDlpArgumentBuilder.EffectiveProxy(Settings.AppSettings?, DownloadRequest?)"/> gives it.</param>
    internal static SocketsHttpHandler? CreateHandler(string? proxy)
    {
        IWebProxy? webProxy = null;
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            var text = proxy.Trim();
            if (!Uri.TryCreate(text.Contains("://") ? text : "http://" + text, UriKind.Absolute, out var uri)) return null;
            // Names are always resolved by the proxy here, which is what the "h" asks for.
            var scheme = uri.Scheme is "socks5h" ? "socks5" : uri.Scheme;
            if (scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5") || uri.Host.Length == 0) return null;
            var credentials = uri.UserInfo.Split(':', 2);
            webProxy = new WebProxy(new UriBuilder(scheme, uri.Host, uri.Port < 0 ? 1080 : uri.Port).Uri)
            {
                Credentials = uri.UserInfo.Length == 0
                    ? null
                    : new NetworkCredential(Uri.UnescapeDataString(credentials[0]), credentials.Length > 1 ? Uri.UnescapeDataString(credentials[1]) : string.Empty),
            };
        }

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            // An empty proxy asks for a direct connection. Without any, the one from Windows applies.
            UseProxy = proxy is null || webProxy is not null,
            Proxy = webProxy,
        };
    }

    /// <summary>What belongs to one proxy. Nothing is opened before the first request.</summary>
    private sealed class Connection(string? proxy, Func<string?, HttpMessageHandler?> createHandler)
    {
        private readonly Lazy<HttpClient?> _client = new(() => createHandler(proxy) is { } handler
            ? new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }
            : null);

        // Not disposed: it has no timer, and a late request may still link to it.
        private readonly CancellationTokenSource _lifetime = new();

        public string? Proxy => proxy;

        /// <summary>Null for a proxy that cannot be used.</summary>
        public HttpClient? Client => _client.Value;
        public CancellationToken Lifetime => _lifetime.Token;

        public void Close()
        {
            _lifetime.Cancel();
            if (_client.IsValueCreated) _client.Value?.Dispose();
        }
    }
}
