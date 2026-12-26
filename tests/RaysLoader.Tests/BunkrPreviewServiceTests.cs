using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.Tests;

/// <summary>Everything is answered by a handler in memory. Nothing here opens a connection.</summary>
public sealed class BunkrPreviewServiceTests
{
    private readonly FakeSite _site = new();

    [Fact]
    public async Task ASafePreviewIsLoadedOnceAndThenKept()
    {
        using var service = Create();
        _site.Respond = _ => Image(Png(200, 368));

        var image = await service.LoadAsync(Item(1), CancellationToken.None);
        var again = await service.LoadAsync(Item(1), CancellationToken.None);

        Assert.Equal(Png(200, 368), image);
        Assert.Same(image, again);
        Assert.Same(image, service.FindLoaded(BunkrFixtures.Uuid(1)));
        Assert.Equal(new[] { Link(1) }, _site.Requests);
    }

    public static TheoryData<string> UnsafeLinks => new()
    {
        $"http://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}:8443/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://name:secret@{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}.example.test/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://sub.{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://media.example.test/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://127.0.0.1/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png?token=fake",
        // The preview of another file.
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(2)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/thumbs/{BunkrFixtures.Uuid(1)}/other.png",
        // The right file on the right host, but not its preview.
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.mp4",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png.mp4",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/{BunkrFixtures.Uuid(1)}.mp4",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/notthumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/../{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.html",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png/",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.jpg",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.mp4.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/other-{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/more/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/thumbs/{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/fake/thumbs/{BunkrFixtures.Uuid(1)}.png",
        // A server may decode these into another path or query.
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.mp4%3F.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/..%2F{BunkrFixtures.Uuid(1)}.png",
        $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.mp4;.png",
    };

    /// <summary>Listings and video pages use the first form, and an image page was seen with the second. The third is assumed for a JPEG.</summary>
    [Theory]
    [InlineData("{0}.png")]
    [InlineData("{0}.png.png")]
    [InlineData("{0}.jpg.png")]
    public async Task EveryKnownFormOfAPreviewIsRequested(string name)
    {
        using var service = Create();
        _site.Respond = _ => Image(Png(10, 10));
        var link = new Uri($"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{string.Format(name, BunkrFixtures.Uuid(1))}");

        Assert.NotNull(await service.LoadAsync(Item(1) with { Thumbnail = link }, CancellationToken.None));

        Assert.Equal(new[] { link }, _site.Requests);
    }

    [Theory]
    [MemberData(nameof(UnsafeLinks))]
    public async Task AnUnexpectedLinkIsNeverRequested(string link)
    {
        using var service = Create();

        Assert.Null(await service.LoadAsync(Item(1) with { Thumbnail = new Uri(link) }, CancellationToken.None));

        Assert.Empty(_site.Requests);
    }

    [Theory]
    [MemberData(nameof(UnsafeLinks))]
    public async Task ARedirectHasToPassTheSameCheck(string target)
    {
        using var service = Create();
        _site.Respond = _ => Redirect(target);

        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None));

        Assert.Single(_site.Requests);
    }

    [Fact]
    public async Task ASafeRedirectIsFollowedButNotForever()
    {
        using var service = Create();
        _site.Respond = request => request.RequestUri == Link(1) ? Redirect($"/{BunkrFixtures.Uuid(901)}/thumbs/{BunkrFixtures.Uuid(1)}.png") : Image(Png(10, 10));
        Assert.NotNull(await service.LoadAsync(Item(1), CancellationToken.None));
        Assert.Equal(2, _site.Requests.Count);

        _site.Requests.Clear();
        _site.Respond = request => Redirect(request.RequestUri!.AbsoluteUri);
        Assert.Null(await service.LoadAsync(Item(2), CancellationToken.None));
        Assert.Equal(3, _site.Requests.Count);
    }

    [Fact]
    public async Task ItemsWithoutAPreviewOrIdentityRequestNothing()
    {
        using var service = Create();

        Assert.Null(await service.LoadAsync(Item(1) with { Thumbnail = null }, CancellationToken.None));
        Assert.Null(await service.LoadAsync(Item(1) with { Uuid = null }, CancellationToken.None));

        Assert.Empty(_site.Requests);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("web page")]
    [InlineData("video")]
    [InlineData("not an image")]
    [InlineData("empty")]
    [InlineData("cut header")]
    [InlineData("too wide")]
    [InlineData("too high")]
    [InlineData("no pixels")]
    [InlineData("wide jpeg")]
    [InlineData("announced as too large")]
    [InlineData("compressed")]
    public async Task AnythingButASmallImageIsRefused(string answer)
    {
        using var service = Create();
        _site.Respond = _ => answer switch
        {
            "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "web page" => Image("<html></html>"u8.ToArray(), "text/html"),
            "video" => Image(Png(10, 10), "video/mp4"),
            "not an image" => Image("<html></html>"u8.ToArray()),
            "empty" => Image([]),
            "cut header" => Image(Png(10, 10)[..20]),
            "too wide" => Image(Png(2049, 1)),
            "too high" => Image(Png(1, uint.MaxValue)),
            "no pixels" => Image(Png(0, 10)),
            "wide jpeg" => Image(Jpeg(5000, 10), "image/jpeg"),
            "announced as too large" => Image(Png(10, 10), length: (2 * 1024 * 1024) + 1),
            _ => Compressed(Image(Png(10, 10))),
        };

        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None));
        Assert.Null(service.FindLoaded(BunkrFixtures.Uuid(1)));
    }

    [Fact]
    public async Task ABodyThatNeverEndsStopsAtTheLimit()
    {
        using var service = Create();
        var endless = new EndlessStream(Png(10, 10));
        _site.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = Typed(new StreamContent(endless), "image/png") };

        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None));

        Assert.InRange(endless.BytesRead, 1, (2 * 1024 * 1024) + (32 * 1024));
    }

    [Fact]
    public async Task AJpegIsAccepted()
    {
        using var service = Create();
        _site.Respond = _ => Image(Jpeg(200, 100), "image/jpeg");

        Assert.NotNull(await service.LoadAsync(Item(1), CancellationToken.None));
        Assert.Equal((200L, 100L), PreviewImageHeader.ReadSize(Jpeg(200, 100)));
    }

    [Fact]
    public async Task OnlyAFewPreviewsLoadAtOnce()
    {
        using var service = Create(new BunkrPreviewLimits { MaximumAtOnce = 2 });
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _site.RespondAsync = (_, _) => answer.Task;
        var loads = Enumerable.Range(1, 5).Select(number => service.LoadAsync(Item(number), CancellationToken.None)).ToArray();

        Assert.Equal(2, _site.Requests.Count);

        _site.RespondAsync = (_, _) => Task.FromResult(Image(Png(10, 10)));
        answer.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await Task.WhenAll(loads);
        Assert.Equal(5, _site.Requests.Count);
    }

    [Fact]
    public async Task CancellingStopsTheRequestAndFreesTheTurn()
    {
        using var service = Create(new BunkrPreviewLimits { MaximumAtOnce = 1 });
        _site.RespondAsync = NeverAsync;
        using var recycled = new CancellationTokenSource();
        var load = service.LoadAsync(Item(1), recycled.Token);
        Assert.Single(_site.Requests);

        recycled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);

        _site.Respond = _ => Image(Png(10, 10));
        Assert.NotNull(await service.LoadAsync(Item(1), CancellationToken.None));
    }

    [Fact]
    public async Task ClosingEndsWhatIsLoadingAndForgetsTheRest()
    {
        var service = Create();
        _site.Respond = _ => Image(Png(10, 10));
        await service.LoadAsync(Item(1), CancellationToken.None);
        _site.RespondAsync = NeverAsync;
        var load = service.LoadAsync(Item(2), CancellationToken.None);

        service.Dispose();
        service.Dispose();

        Assert.Null(await load.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(service.FindLoaded(BunkrFixtures.Uuid(1)));
        Assert.Null(await service.LoadAsync(Item(3), CancellationToken.None));
        Assert.Equal(2, _site.Requests.Count);
    }

    [Fact]
    public async Task AServerThatDoesNotAnswerCountsAsNoPreview()
    {
        using var service = Create(new BunkrPreviewLimits { Timeout = TimeSpan.FromMilliseconds(20) });
        _site.RespondAsync = NeverAsync;

        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AFailedConnectionCountsAsNoPreview()
    {
        using var service = Create();
        _site.RespondAsync = (_, _) => throw new HttpRequestException("Synthetic failure");

        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None));
    }

    [Fact]
    public async Task ThePreviewsUsedLeastRecentlyAreForgottenFirst()
    {
        using var service = Create(new BunkrPreviewLimits { MaximumKeptBytes = Png(10, 10).Length * 2 });
        _site.Respond = _ => Image(Png(10, 10));

        await service.LoadAsync(Item(1), CancellationToken.None);
        await service.LoadAsync(Item(2), CancellationToken.None);
        Assert.NotNull(service.FindLoaded(BunkrFixtures.Uuid(1)));
        await service.LoadAsync(Item(3), CancellationToken.None);

        Assert.NotNull(service.FindLoaded(BunkrFixtures.Uuid(1)));
        Assert.Null(service.FindLoaded(BunkrFixtures.Uuid(2)));
        Assert.NotNull(service.FindLoaded(BunkrFixtures.Uuid(3)));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData("socks5h://user:p%40ss@127.0.0.1:9050", "socks5://127.0.0.1:9050/")]
    [InlineData("socks5://127.0.0.1", "socks5://127.0.0.1:1080/")]
    public void PreviewsUseTheProxyOfTheListing(string proxy, string expected)
    {
        using var handler = BunkrPreviewService.CreateHandler(proxy)!;

        Assert.True(handler.UseProxy);
        Assert.Equal(new Uri(expected), handler.Proxy!.GetProxy(Link(1)));
        if (proxy.Contains('@')) Assert.Equal("p@ss", handler.Proxy.Credentials!.GetCredential(Link(1), "Basic")!.Password);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public void AnEmptyProxyConnectsDirectlyAndNoneFollowsWindows()
    {
        using var direct = BunkrPreviewService.CreateHandler(string.Empty)!;
        using var system = BunkrPreviewService.CreateHandler(null)!;

        Assert.False(direct.UseProxy);
        Assert.True(system.UseProxy);
        Assert.Null(system.Proxy);
    }

    /// <summary>Loading them directly would show the site the address that the proxy hides.</summary>
    [Theory]
    [InlineData("ftp://127.0.0.1:21")]
    [InlineData("http://")]
    [InlineData("not a proxy")]
    public async Task AProxyThatCannotBeUsedMeansNoPreviews(string proxy)
    {
        Assert.Null(BunkrPreviewService.CreateHandler(proxy));

        using var service = new BunkrPreviewService(new BunkrPreviewLimits(), () => proxy, _ => null);
        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None));
    }

    // Another proxy

    [Fact]
    public async Task AnotherProxyGetsItsOwnConnectionAndForgetsTheOldPreviews()
    {
        var proxy = "http://127.0.0.1:1";
        var sites = new Dictionary<string, FakeSite>();
        using var service = new BunkrPreviewService(new BunkrPreviewLimits(), () => proxy, current => sites[current!] = new FakeSite { Respond = _ => Image(Png(10, 10)) });
        await service.LoadAsync(Item(1), CancellationToken.None);
        await service.LoadAsync(Item(2), CancellationToken.None);
        var old = sites[proxy];
        Assert.Equal(2, old.Requests.Count);

        proxy = "http://127.0.0.1:2";

        Assert.Null(service.FindLoaded(BunkrFixtures.Uuid(1)));
        Assert.NotNull(await service.LoadAsync(Item(1), CancellationToken.None));
        Assert.Equal(new[] { Link(1) }, sites[proxy].Requests);
        Assert.Equal(2, old.Requests.Count);
        Assert.True(old.IsDisposed);
        Assert.False(sites[proxy].IsDisposed);
    }

    [Fact]
    public async Task APreviewThatIsLoadingOrWaitingDoesNotContinueOverTheOldProxy()
    {
        var proxy = "http://127.0.0.1:1";
        var sites = new Dictionary<string, FakeSite>();
        using var service = new BunkrPreviewService(new BunkrPreviewLimits { MaximumAtOnce = 1 }, () => proxy, current => sites[current!] = new FakeSite { Respond = _ => Image(Png(10, 10)) });
        await service.LoadAsync(Item(1), CancellationToken.None);
        var old = sites[proxy];
        old.RespondAsync = NeverAsync;
        var loading = service.LoadAsync(Item(2), CancellationToken.None);
        var waiting = service.LoadAsync(Item(3), CancellationToken.None);

        proxy = "http://127.0.0.1:2";
        // Whatever uses the service next ends what the old connection was doing.
        Assert.Null(service.FindLoaded(BunkrFixtures.Uuid(2)));

        Assert.Null(await loading.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { Link(1), Link(2) }, old.Requests);
        Assert.Equal(new[] { Link(3) }, sites[proxy].Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAnswerOverTheOldProxyIsNeitherFollowedNorKept(bool redirects)
    {
        var proxy = "http://127.0.0.1:1";
        var sites = new Dictionary<string, FakeSite>();
        using var service = new BunkrPreviewService(new BunkrPreviewLimits(), () => proxy, current => sites[current!] = new FakeSite
        {
            Respond = _ =>
            {
                proxy = "http://127.0.0.1:2";
                return redirects ? Redirect($"/{BunkrFixtures.Uuid(901)}/thumbs/{BunkrFixtures.Uuid(1)}.png") : Image(Png(10, 10));
            },
        });

        Assert.Null(await service.LoadAsync(Item(1), CancellationToken.None));

        Assert.Single(sites["http://127.0.0.1:1"].Requests);
        Assert.Null(service.FindLoaded(BunkrFixtures.Uuid(1)));
    }

    private BunkrPreviewService Create(BunkrPreviewLimits? limits = null) => new(limits ?? new BunkrPreviewLimits(), () => null, _ => _site);

    private static Uri Link(int number) => new($"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(number)}.png");
    private static BunkrMediaItem Item(int number) => new() { Position = number, DisplayName = $"take-{number}.mp4", Uuid = BunkrFixtures.Uuid(number), Thumbnail = Link(number) };

    private static byte[] Png(uint width, uint height)
    {
        byte[] image = [0x89, .. "PNG"u8, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, .. new byte[17]];
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(20), height);
        return image;
    }

    /// <summary>Has a segment with data, padding, and a table whose marker is close to that of the frame header.</summary>
    private static byte[] Jpeg(ushort width, ushort height) =>
        [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 0xFF, 0xFF, 0xC4, 0, 3, 9, 0xFF, 0xC2, 0, 11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 1, 0x11, 0];

    private static async Task<HttpResponseMessage> NeverAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException();
    }

    private static HttpResponseMessage Image(byte[] image, string type = "image/png", long? length = null)
    {
        var content = Typed(new ByteArrayContent(image), type);
        if (length is not null) content.Headers.ContentLength = length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Compressed(HttpResponseMessage response)
    {
        response.Content.Headers.ContentEncoding.Add("gzip");
        return response;
    }

    private static HttpContent Typed(HttpContent content, string type)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return content;
    }

    private static HttpResponseMessage Redirect(string target)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(target, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed class FakeSite : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public bool IsDisposed { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { set => RespondAsync = (request, _) => Task.FromResult(value(request)); }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> RespondAsync { get; set; } = (_, _) => throw new InvalidOperationException("Nothing should be requested.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            return RespondAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class EndlessStream(byte[] start) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (BytesRead == 0) start.CopyTo(buffer, offset);
            BytesRead += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
