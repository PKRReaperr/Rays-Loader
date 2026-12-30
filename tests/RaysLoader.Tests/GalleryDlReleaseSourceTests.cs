using System.Net;
using System.Text.Json.Nodes;
using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class GalleryDlReleaseSourceTests
{
    private readonly FakeCodeberg _codeberg = new();
    private readonly List<TimeSpan> _pauses = [];

    [Fact]
    public async Task ReadsTheLatestStableRelease()
    {
        var release = await Create().GetLatestAsync(CancellationToken.None);

        Assert.Equal(new ReleaseVersion(1, 32, 23), release.Version);
        Assert.Equal(_codeberg.ExeUrl, release.Executable.Url.AbsoluteUri);
        Assert.Equal(_codeberg.SumsUrl, release.Checksums.Url.AbsoluteUri);
        Assert.Equal(FakeCodeberg.Latest, Assert.Single(_codeberg.Requests));
    }

    private static readonly Dictionary<string, Action<FakeCodeberg>> Changes = new()
    {
        { "draft", codeberg => codeberg.Release["draft"] = true },
        { "no draft flag", codeberg => codeberg.Release.Remove("draft") },
        { "prerelease", codeberg => codeberg.Release["prerelease"] = true },
        { "no prerelease flag", codeberg => codeberg.Release.Remove("prerelease") },
        { "no tag", codeberg => codeberg.Release.Remove("tag_name") },
        { "tag without v", codeberg => codeberg.Release["tag_name"] = "1.32.23" },
        { "tag with a space", codeberg => codeberg.Release["tag_name"] = " v1.32.23" },
        { "unstable tag", codeberg => codeberg.Release["tag_name"] = "v1.32.23-rc1" },
        { "tag with a path", codeberg => codeberg.Release["tag_name"] = "v1.32.23/../v1.0.0" },
        { "page of another tag", codeberg => codeberg.Release["html_url"] = "https://codeberg.org/mikf/gallery-dl/releases/tag/v1.32.22" },
        { "page of another project", codeberg => codeberg.Release["html_url"] = "https://codeberg.org/other/gallery-dl/releases/tag/v1.32.23" },
        { "no page", codeberg => codeberg.Release.Remove("html_url") },
        { "no assets", codeberg => codeberg.Release.Remove("assets") },
        { "empty asset", codeberg => codeberg.Release["assets"]!.AsArray().Add(null) },
        { "missing executable", codeberg => codeberg.AssetOf("gallery-dl.exe")["name"] = "gallery-dl-x86.exe" },
        { "missing checksums", codeberg => codeberg.AssetOf("SHA256SUMS")["name"] = "SHA256SUMS.sig" },
        { "second executable", codeberg => codeberg.Release["assets"]!.AsArray().Add(FakeCodeberg.Asset("gallery-dl.exe", 5, codeberg.ExeUrl, FakeCodeberg.ExeUuid)) },
        { "executable in another case", codeberg => codeberg.Release["assets"]!.AsArray().Add(FakeCodeberg.Asset("Gallery-DL.exe", 5, codeberg.ExeUrl, FakeCodeberg.ExeUuid)) },
        { "second checksums", codeberg => codeberg.Release["assets"]!.AsArray().Add(FakeCodeberg.Asset("SHA256SUMS", 5, codeberg.SumsUrl, FakeCodeberg.SumsUuid)) },
        { "empty executable", codeberg => codeberg.AssetOf("gallery-dl.exe")["size"] = 0 },
        { "huge executable", codeberg => codeberg.AssetOf("gallery-dl.exe")["size"] = 128L * 1024 * 1024 + 1 },
        { "huge checksums", codeberg => codeberg.AssetOf("SHA256SUMS")["size"] = 64 * 1024 + 1 },
        { "no size", codeberg => codeberg.AssetOf("gallery-dl.exe").Remove("size") },
        { "no address", codeberg => codeberg.AssetOf("gallery-dl.exe").Remove("browser_download_url") },
    };

    public static TheoryData<string> InvalidReleases => new(Changes.Keys);

    [Theory]
    [MemberData(nameof(InvalidReleases))]
    public async Task RejectsAReleaseThatIsNotExactlyWhatItShouldBe(string problem)
    {
        Changes[problem](_codeberg);

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));

        Assert.Single(_codeberg.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("<html>")]
    [InlineData("{\"tag_name\": 5}")]
    public async Task RejectsMetadataThatCannotBeRead(string text)
    {
        _codeberg.Answer(FakeCodeberg.Latest, () => FakeCodeberg.Text(text));

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));
    }

    public static TheoryData<string> UntrustedAddresses => new()
    {
        "http://codeberg.org/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "https://codeberg.org.example.test/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "https://example.test/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "https://codeberg.org:8443/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "https://user@codeberg.org/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "https://codeberg.org/other/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "https://codeberg.org/mikf/gallery-dl/releases/download/v1.32.22/gallery-dl.exe",
        "https://codeberg.org/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe.sig",
        "https://codeberg.org/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe?x=1",
        "https://codeberg.org/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe#x",
        "https://codeberg.org/attachments/" + FakeCodeberg.SumsUuid,
        "/mikf/gallery-dl/releases/download/v1.32.23/gallery-dl.exe",
        "file:///C:/gallery-dl.exe",
        "not an address",
    };

    [Theory]
    [MemberData(nameof(UntrustedAddresses))]
    public async Task RejectsAnAssetFromAnywhereElse(string url)
    {
        _codeberg.AssetOf("gallery-dl.exe")["browser_download_url"] = url;

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));

        Assert.Single(_codeberg.Requests);
    }

    [Theory]
    [MemberData(nameof(UntrustedAddresses))]
    public async Task NeverFollowsARedirectToAnywhereElse(string url)
    {
        // A path alone leads back to the asset itself, which is a loop.
        _codeberg.Redirect(_codeberg.ExeUrl, url);

        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => DownloadAsync());

        Assert.Contains("redirect", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(_codeberg.Requests, request => Assert.Contains(request, new[] { FakeCodeberg.Latest, _codeberg.ExeUrl }));
    }

    [Theory]
    [InlineData("https://codeberg.org/attachments/" + FakeCodeberg.ExeUuid)]
    [InlineData("/attachments/" + FakeCodeberg.ExeUuid)]
    public async Task FollowsARedirectToTheSameAsset(string url)
    {
        _codeberg.Redirect(_codeberg.ExeUrl, url);
        _codeberg.Answer("https://codeberg.org/attachments/" + FakeCodeberg.ExeUuid, () => FakeCodeberg.Bytes(_codeberg.Executable));

        Assert.Equal(_codeberg.Executable, await DownloadAsync());
    }

    [Fact]
    public async Task AcceptsTheAttachmentAddressOfAnAsset()
    {
        var url = "https://codeberg.org/attachments/" + FakeCodeberg.ExeUuid;
        _codeberg.AssetOf("gallery-dl.exe")["browser_download_url"] = url;
        _codeberg.Answer(url, () => FakeCodeberg.Bytes(_codeberg.Executable));

        Assert.Equal(_codeberg.Executable, await DownloadAsync());
    }

    [Fact]
    public async Task ARedirectLoopEnds()
    {
        _codeberg.Redirect(_codeberg.ExeUrl, _codeberg.ExeUrl);

        await Assert.ThrowsAsync<GalleryDlException>(() => DownloadAsync());

        Assert.Equal(4, _codeberg.Count(_codeberg.ExeUrl));
    }

    [Fact]
    public async Task MetadataIsNeverRedirected()
    {
        _codeberg.Redirect(FakeCodeberg.Latest, "https://codeberg.org/api/v1/repos/other/gallery-dl/releases/latest");

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));

        Assert.Single(_codeberg.Requests);
    }

    [Theory]
    [InlineData("{0}  gallery-dl.exe")]
    [InlineData("{0} *gallery-dl.exe\r\n")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  gallery-dl.exe.sig\n{0}  gallery-dl.exe\n")]
    public async Task ReadsTheHashOfTheExecutable(string text)
    {
        var hash = FakeCodeberg.Hash(_codeberg.Executable);
        _codeberg.AnswerSums(string.Format(text, hash));

        Assert.Equal(hash, await HashAsync(), ignoreCase: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{0}  gallery-dl.bin")]
    [InlineData("{0}  other/gallery-dl.exe")]
    [InlineData("{0}  gallery-dl.exe\n{0}  gallery-dl.exe")]
    [InlineData("{0}  gallery-dl.exe\nbroken  gallery-dl.exe")]
    [InlineData("{0}  gallery-dl.exe\n{0} *Gallery-DL.exe")]
    [InlineData("{0}00  gallery-dl.exe")]
    [InlineData("g{0}  gallery-dl.exe")]
    [InlineData("{0} gallery-dl.exe")]
    [InlineData("SHA256 (gallery-dl.exe) = {0}")]
    public async Task RejectsChecksumsWithoutExactlyOneForTheExecutable(string text)
    {
        _codeberg.AnswerSums(string.Format(text, FakeCodeberg.Hash(_codeberg.Executable)));

        await Assert.ThrowsAsync<GalleryDlException>(HashAsync);
    }

    [Fact]
    public async Task StopsReadingDocumentsThatAreTooLarge()
    {
        var metadata = new EndlessStream();
        var sums = new EndlessStream();
        _codeberg.Answer(_codeberg.SumsUrl, () => FakeCodeberg.Streamed(sums));
        await Assert.ThrowsAsync<GalleryDlException>(HashAsync);
        _codeberg.Answer(FakeCodeberg.Latest, () => FakeCodeberg.Streamed(metadata));
        await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));

        Assert.InRange(sums.Delivered, 1, 256 * 1024);
        Assert.InRange(metadata.Delivered, 1, 2 * 1024 * 1024);
        Assert.Empty(_pauses);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsAnExecutableWithAnotherLength(bool longer)
    {
        var content = longer ? [.. _codeberg.Executable, 1] : _codeberg.Executable[..^1];
        _codeberg.Answer(_codeberg.ExeUrl, () => FakeCodeberg.Bytes(content));
        await Assert.ThrowsAsync<GalleryDlException>(() => DownloadAsync());

        _codeberg.Answer(_codeberg.ExeUrl, () => FakeCodeberg.Streamed(new MemoryStream(content)));
        await Assert.ThrowsAsync<GalleryDlException>(() => DownloadAsync());
    }

    [Fact]
    public async Task NeverKeepsMoreThanTheAnnouncedLength()
    {
        _codeberg.Answer(_codeberg.ExeUrl, () => FakeCodeberg.Streamed(new EndlessStream()));
        using var output = new MemoryStream();

        await Assert.ThrowsAsync<GalleryDlException>(() => DownloadAsync(output: output));

        Assert.InRange(output.Length, 0, _codeberg.Executable.Length);
    }

    [Fact]
    public async Task TriesAgainAfterATemporaryProblem()
    {
        var attempts = 0;
        _codeberg.Answer(_codeberg.ExeUrl, () => ++attempts switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.BadGateway),
            // Breaks off after a part, which the next attempt must not keep.
            2 => FakeCodeberg.Streamed(new BrokenStream(_codeberg.Executable[..5])),
            _ => FakeCodeberg.Bytes(_codeberg.Executable),
        });

        Assert.Equal(_codeberg.Executable, await DownloadAsync());
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], _pauses);
    }

    [Fact]
    public async Task GivesUpAfterAFewAttempts()
    {
        _codeberg.Answer(FakeCodeberg.Latest, () => throw new HttpRequestException("private detail"));

        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));

        Assert.Equal(3, _codeberg.Requests.Count);
        Assert.DoesNotContain("private detail", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task DoesNotRepeatARequestThatWasRefused(HttpStatusCode status)
    {
        _codeberg.Answer(FakeCodeberg.Latest, () => new HttpResponseMessage(status));

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().GetLatestAsync(CancellationToken.None));

        Assert.Single(_codeberg.Requests);
    }

    [Fact]
    public async Task ARequestWithoutAnAnswerTimesOut()
    {
        _codeberg.Hold(FakeCodeberg.Latest);
        var source = Create(new GalleryDlDownloadLimits { RequestTimeout = TimeSpan.FromMilliseconds(30), MaximumAttempts = 2 });

        await Assert.ThrowsAsync<GalleryDlException>(() => source.GetLatestAsync(CancellationToken.None));

        Assert.Equal(2, _codeberg.Requests.Count);
    }

    [Theory]
    [InlineData(30, 60_000, 2)]
    [InlineData(60_000, 200, 1)]
    public async Task AStalledDownloadTimesOut(int stall, int total, int attempts)
    {
        _codeberg.Answer(_codeberg.ExeUrl, () => FakeCodeberg.Streamed(new StalledStream(_codeberg.Executable[..3])));
        var limits = new GalleryDlDownloadLimits
        {
            StallTimeout = TimeSpan.FromMilliseconds(stall), DownloadTimeout = TimeSpan.FromMilliseconds(total), MaximumAttempts = 2,
        };

        await Assert.ThrowsAsync<GalleryDlException>(() => DownloadAsync(limits));

        Assert.Equal(attempts, _codeberg.Count(_codeberg.ExeUrl));
    }

    [Fact]
    public async Task CancellingIsNotReportedAsAProblem()
    {
        var (asked, _) = _codeberg.Hold(FakeCodeberg.Latest);
        using var cancellation = new CancellationTokenSource();
        var request = Create().GetLatestAsync(cancellation.Token);
        await asked;

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Single(_codeberg.Requests);
    }

    private GalleryDlReleaseSource Create(GalleryDlDownloadLimits? limits = null) => new(_codeberg, limits ?? new GalleryDlDownloadLimits(), (pause, _) =>
    {
        _pauses.Add(pause);
        return Task.CompletedTask;
    });

    private async Task<string> HashAsync()
    {
        var source = Create();
        return await source.GetExecutableHashAsync(await source.GetLatestAsync(CancellationToken.None), CancellationToken.None);
    }

    private async Task<byte[]> DownloadAsync(GalleryDlDownloadLimits? limits = null, MemoryStream? output = null)
    {
        var source = Create(limits);
        var release = await source.GetLatestAsync(CancellationToken.None);
        output ??= new MemoryStream();
        await source.DownloadExecutableAsync(release, output, CancellationToken.None);
        return output.ToArray();
    }

    private sealed class BrokenStream(byte[] beginning) : MemoryStream(beginning)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            return read > 0 ? ValueTask.FromResult(read) : throw new IOException("The connection was closed.");
        }
    }
}
