using System.Collections.Concurrent;
using System.Text.Json;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;
using static RaysLoader.Tests.BunkrFixtures;

namespace RaysLoader.Tests;

public sealed class BunkrInspectionServiceTests
{
    private const string Tool = @"C:\Fake tools\gallery-dl.exe";
    private const string Limited = "[bunkr][error] HttpError: '429 Too Many Requests' for 'https://bunkr.si/a/FakeAlbum?token=FAKE-SIGNATURE'";
    private const string Unavailable = "[bunkr][error] HttpError: '503 Service Unavailable' for 'https://bunkr.si/a/FakeAlbum'";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly FakeRunner _runner = new();
    private readonly StubSettings _settings = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly FakeGalleryDl _galleryDl;
    private string _tool = Tool;
    private TimeSpan _now = TimeSpan.FromHours(1);

    public BunkrInspectionServiceTests() => _galleryDl = new FakeGalleryDl(() => _tool);

    [Fact]
    public async Task RunsAnIsolatedInspectionOnly()
    {
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal(Tool, request.FileName);
        Assert.Equal(
            [
                "--config-ignore", "--no-input", "--no-colors", "--no-postprocessors", "-o", "cache.file=null",
                "--retries", "1", "--http-timeout", "30",
                .. GalleryDlCommand.ExtractorArguments(GalleryDlCommand.UsesOwnExtractors, AppContext.BaseDirectory),
                "--dump-json", "https://bunkr.si/a/FakeAlbum",
            ],
            request.Arguments);
        Assert.Null(request.Environment);
        Assert.NotNull(request.MaximumLineLength);
        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.Equal(Uuid(1), Assert.Single(result.Items).Uuid);
        // So that the settings can show the version in use without a check by hand.
        Assert.Equal([Tool], _galleryDl.Observed.ToArray());
    }

    [Theory]
    [InlineData("https://bunkr.si/a/FakeAlbum")]
    [InlineData("https://bunkr.si/f/fakeslug00001")]
    [InlineData("https://bunkr.si/v/fakeslug00001")]
    [InlineData("https://bunkr.si/i/fakeslug00001")]
    [InlineData("https://bunkr.si/d/fakeslug00001")]
    public async Task PassesTheNormalizedPageOfEveryPathType(string url)
    {
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Source(url + "?from=paste#x"));

        Assert.Equal(url, Assert.Single(_runner.Requests).Arguments[^1]);
        Assert.NotEqual(BunkrListingStatus.Failed, result.Status);
    }

    [Theory]
    [MemberData(nameof(BunkrSourceTests.InvalidLinks), MemberType = typeof(BunkrSourceTests))]
    public async Task InvalidLinksStartNoProcess(string url, BunkrLinkProblem problem)
    {
        var link = BunkrSource.Classify(new Uri(url));

        await Assert.ThrowsAsync<ArgumentNullException>(() => CreateService().InspectAsync(link.Source!));

        Assert.Equal(problem, link.Problem);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task UsesTheProxyFromTheSettings()
    {
        _settings.Current.Proxy = "http://user:FAKE-PASSWORD@proxy.example.test:8080";
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        var arguments = Assert.Single(_runner.Requests).Arguments.ToList();
        Assert.Equal(_settings.Current.Proxy, arguments[arguments.IndexOf("--proxy") + 1]);
        Assert.DoesNotContain("FAKE-PASSWORD", JsonSerializer.Serialize(result) + result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExplicitDirectConnectionIgnoresTheSystemProxy()
    {
        _settings.Current.Proxy = "http://proxy.example.test:8080";
        _settings.Current.AdditionalArguments = "--proxy \"\"";
        _runner.Prints(Listing(File(1)));

        await CreateService().InspectAsync(Album);

        var request = Assert.Single(_runner.Requests);
        Assert.DoesNotContain("--proxy", request.Arguments);
        Assert.Equal("*", request.Environment!["NO_PROXY"]);
    }

    [Fact]
    public async Task AMissingToolFailsWithoutAProcess()
    {
        _tool = string.Empty;

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.MissingTool, result.Problem);
        Assert.Contains("Bunkr links only", result.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Requests);
        Assert.Empty(_galleryDl.Observed);
    }

    [Fact]
    public async Task TheFirstInspectionInstallsTheTool()
    {
        _tool = string.Empty;
        _galleryDl.Install = async _ =>
        {
            await Task.Yield();
            // What the user changes in the meantime counts.
            _settings.Current.Proxy = "http://proxy.example.test:8080";
            _tool = Tool;
        };
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.None, result.Problem);
        var request = Assert.Single(_runner.Requests);
        Assert.Equal(Tool, request.FileName);
        Assert.Contains("http://proxy.example.test:8080", request.Arguments);
    }

    [Fact]
    public async Task CancellingAnInspectionDuringTheInstallationEndsIt()
    {
        _tool = string.Empty;
        _galleryDl.Install = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        using var cancellation = new CancellationTokenSource();
        var inspection = CreateService().InspectAsync(Album, cancellationToken: cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection.WaitAsync(Patience));
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task AnInspectionUsesTheToolThatIsThereWhenItsTurnComes()
    {
        const string Managed = @"C:\Fake managed tools\gallery-dl.exe";
        var release = _runner.PrintsWhenAllowed(Listing(File(1)));
        var service = CreateService();
        var first = service.InspectAsync(Album);
        await _runner.Started.WaitAsync(Patience);
        _runner.Prints(Listing(File(2)));
        var second = service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum"));

        _tool = Managed;
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Patience);

        Assert.Equal([Tool, Managed], _runner.Requests.Select(request => request.FileName));
        Assert.Equal([Tool, Managed], _galleryDl.Observed.ToArray());
    }

    [Fact]
    public async Task AToolThatCannotStartFailsWithoutItsPath()
    {
        _runner.Runs((_, _, _) => throw new ProcessLaunchException($"Could not start '{Tool}'.", new InvalidOperationException()));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.LaunchFailed, result.Problem);
        Assert.DoesNotContain("Fake tools", result.Message + result, StringComparison.Ordinal);
        Assert.Single(_runner.Requests);
        // A tool that did not start says nothing about which version is installed.
        Assert.Empty(_galleryDl.Observed);
    }

    [Fact]
    public async Task KeepsErrorsOutOfTheListing()
    {
        _runner.Runs(async (_, print, _) =>
        {
            var lines = Listing(File(1), File(2)).Split('\n');
            foreach (var line in lines)
            {
                await print(line, false);
                await print("[bunkr][warning] noise in between", true);
            }
            return 0;
        });

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.Equal(2, result.Items.Count);
    }

    [Fact]
    public async Task ANonzeroExitWithoutAListingFailsWithoutToolText()
    {
        _runner.Prints(string.Empty, exitCode: 4, "[bunkr][error] NotFoundError: https://bunkr.si/a/FakeAlbum FAKE-TEXT");

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Failed, result.Status);
        Assert.Equal(BunkrInspectionProblem.NotFound, result.Problem);
        Assert.DoesNotContain("FAKE-TEXT", JsonSerializer.Serialize(result) + result, StringComparison.Ordinal);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task MalformedOutputIsNotRetried()
    {
        _runner.Prints("[[2, {\"album_name\": ");

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.MalformedOutput, result.Problem);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task AnOversizedLineStopsTheProcess()
    {
        _runner.Runs(async (request, _, token) =>
        {
            var line = new string('x', request.MaximumLineLength!.Value);
            await _runner.Output!(new ProcessOutputLine(line, false, default) { IsTruncated = true });
            await Task.Delay(Patience, token);
            return 0;
        });

        var result = await CreateService().InspectAsync(Album).WaitAsync(Patience);

        Assert.Equal(BunkrInspectionProblem.OutputTooLarge, result.Problem);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task TooMuchOutputStopsTheProcess()
    {
        var printed = 0;
        _runner.Runs(async (_, print, token) =>
        {
            for (; printed < 1_000_000; printed++)
            {
                token.ThrowIfCancellationRequested();
                await print(new string('x', 100), false);
            }
            return 0;
        });

        var result = await CreateService(new() { MaximumOutputLength = 1000 }).InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.OutputTooLarge, result.Problem);
        Assert.InRange(printed, 1, 20);
    }

    [Fact]
    public async Task ManyErrorLinesDoNotCountAsListingOutput()
    {
        _runner.Runs(async (_, print, _) =>
        {
            for (var index = 0; index < 1000; index++) await print("[bunkr][warning] " + new string('x', 100), true);
            await print("[]", false);
            return 0;
        });

        var result = await CreateService(new() { MaximumOutputLength = 1000 }).InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.NothingListed, result.Problem);
    }

    [Fact]
    public async Task ATimeoutStopsTheProcessAndIsNotRetried()
    {
        _runner.RunsUntilStopped();

        var result = await CreateService(new() { Timeout = TimeSpan.FromMilliseconds(50) }).InspectAsync(Album).WaitAsync(Patience);

        Assert.Equal(BunkrInspectionProblem.TimedOut, result.Problem);
        Assert.Equal(1, _runner.Stopped);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task CancellationStopsTheProcess()
    {
        _runner.RunsUntilStopped();
        _runner.Prints(Listing(File(1)));
        using var cancellation = new CancellationTokenSource();
        var service = CreateService();

        var inspection = service.InspectAsync(Album, cancellationToken: cancellation.Token);
        await _runner.Started.WaitAsync(Patience);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection.WaitAsync(Patience));
        // The next inspection waits for the stopped process and starts its own.
        var next = await service.InspectAsync(Album).WaitAsync(Patience);
        Assert.Equal(BunkrListingStatus.Uncertain, next.Status);
        Assert.Equal(1, _runner.Stopped);
        Assert.Equal(1, _runner.MostAtOnce);
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Fact]
    public async Task ACancelledCallStartsNothing()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().InspectAsync(Album, cancellationToken: new CancellationToken(canceled: true)));

        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task SharesOneProcessBetweenEquivalentInspections()
    {
        var finish = _runner.PrintsWhenAllowed(Listing(File(1)));
        var service = CreateService();

        var first = service.InspectAsync(Album);
        var second = service.InspectAsync(Source("http://BUNKR.si/a/FakeAlbum/?advanced=1"));
        var third = service.InspectAsync(Album, refresh: true);
        await _runner.Started.WaitAsync(Patience);
        finish.SetResult();

        Assert.Same(await first, await second);
        Assert.Same(await first, await third);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task CancellingOneSharedInspectionKeepsTheOther()
    {
        var finish = _runner.PrintsWhenAllowed(Listing(File(1)));
        using var cancellation = new CancellationTokenSource();
        var service = CreateService();
        var kept = service.InspectAsync(Album);
        var cancelled = service.InspectAsync(Album, cancellationToken: cancellation.Token);
        await _runner.Started.WaitAsync(Patience);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Patience));
        finish.SetResult();

        Assert.Equal(BunkrListingStatus.Uncertain, (await kept.WaitAsync(Patience)).Status);
        Assert.Single(_runner.Requests);
    }

    /// <summary>The dialog closes while its album is read, and the queue goes on with the same process.</summary>
    [Fact]
    public async Task AnInspectionThatIsHandedOverOutlivesItsCaller()
    {
        var finish = _runner.PrintsWhenAllowed(Listing(File(1)));
        using var dialog = new CancellationTokenSource();
        var service = CreateService();
        var first = service.InspectAsync(Album, cancellationToken: dialog.Token);
        await _runner.Started.WaitAsync(Patience);

        service.HandOver(Album);
        service.HandOver(Album);
        await dialog.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Patience));
        using var queue = new CancellationTokenSource();
        var next = service.InspectAsync(Album, cancellationToken: queue.Token);
        Assert.Equal(0, _runner.Stopped);

        finish.SetResult();
        Assert.Single((await next.WaitAsync(Patience)).Items);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task WhoTakesAnInspectionOverCanStillCancelIt()
    {
        _runner.RunsUntilStopped();
        using var dialog = new CancellationTokenSource();
        using var queue = new CancellationTokenSource();
        var service = CreateService();
        var first = service.InspectAsync(Album, cancellationToken: dialog.Token);
        await _runner.Started.WaitAsync(Patience);
        service.HandOver(Album);
        await dialog.CancelAsync();
        var next = service.InspectAsync(Album, cancellationToken: queue.Token);

        await queue.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Patience));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(Patience));
        await WaitUntilStoppedAsync();
    }

    [Fact]
    public async Task AnInspectionThatNobodyTakesOverEnds()
    {
        _runner.RunsUntilStopped();
        using var dialog = new CancellationTokenSource();
        var service = CreateService(new BunkrInspectionLimits { HandOverTime = TimeSpan.FromMilliseconds(50) });
        var first = service.InspectAsync(Album, cancellationToken: dialog.Token);
        await _runner.Started.WaitAsync(Patience);

        service.HandOver(Album);
        await dialog.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Patience));
        await WaitUntilStoppedAsync();
    }

    [Fact]
    public void HandingOverWithoutAnInspectionDoesNothing()
    {
        CreateService().HandOver(Album);
        Assert.Empty(_runner.Requests);
    }

    private async Task WaitUntilStoppedAsync()
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (_runner.Stopped == 0) await Task.Delay(5, timeout.Token);
    }

    [Fact]
    public async Task ReusesAListingUntilItIsRefreshed()
    {
        _runner.Prints(Listing(File(1)));
        _runner.Prints(Listing(File(1), File(2)));
        var service = CreateService();

        var first = await service.InspectAsync(Album);
        Assert.Same(first, await service.InspectAsync(Album));
        var refreshed = await service.InspectAsync(Album, refresh: true);

        Assert.Equal(2, refreshed.Items.Count);
        Assert.Same(refreshed, await service.InspectAsync(Album));
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Fact]
    public async Task AFailedRefreshDoesNotBringBackTheOldListing()
    {
        _runner.Prints(Listing(File(1)));
        _runner.Prints("not json");
        _runner.Prints("not json");
        var service = CreateService();
        await service.InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Failed, (await service.InspectAsync(Album, refresh: true)).Status);
        Assert.Equal(BunkrListingStatus.Failed, (await service.InspectAsync(Album)).Status);
        Assert.Equal(3, _runner.Requests.Count);
    }

    [Fact]
    public async Task OtherSourcesAndSettingsAreInspectedSeparatelyAndInTurn()
    {
        for (var index = 0; index < 4; index++) _runner.Prints(Listing(File(1)));
        var service = CreateService();

        var inspections = new List<Task<BunkrInspectionResult>>
        {
            service.InspectAsync(Album),
            service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum")),
            service.InspectAsync(FilePage),
        };
        _settings.Current.Proxy = "http://proxy.example.test:8080";
        inspections.Add(service.InspectAsync(Album));
        await Task.WhenAll(inspections).WaitAsync(Patience);

        Assert.Equal(4, _runner.Requests.Count);
        Assert.Equal(1, _runner.MostAtOnce);
    }

    [Fact]
    public async Task ForgetsTheOldestListingsBeyondItsLimit()
    {
        for (var index = 0; index < 4; index++) _runner.Prints(Listing(File(1)));
        var service = CreateService(new() { MaximumKeptListings = 2 });
        string[] albums = ["https://bunkr.si/a/One", "https://bunkr.si/a/Two", "https://bunkr.si/a/Three"];

        foreach (var album in albums) await service.InspectAsync(Source(album));
        await service.InspectAsync(Source(albums[2]));
        await service.InspectAsync(Source(albums[1]));
        Assert.Equal(3, _runner.Requests.Count);
        await service.InspectAsync(Source(albums[0]));

        Assert.Equal(4, _runner.Requests.Count);
    }

    [Fact]
    public async Task RetriesARateLimitAfterACooldown()
    {
        _runner.Prints("[]", exitCode: 4, Limited);
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(36));
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Fact]
    public async Task WaitsAtLeastAsLongAsTheSiteAsks()
    {
        _runner.Prints("[]", exitCode: 4, Limited, "[bunkr][info] Retry-After: 42");
        _runner.Prints(Listing(File(1)));

        await CreateService().InspectAsync(Album);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(42), TimeSpan.FromSeconds(50.4));
    }

    [Fact]
    public async Task GivesUpAfterTheLastAttempt()
    {
        for (var index = 0; index < 5; index++) _runner.Prints("[]", exitCode: 4, Limited);

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrInspectionProblem.RateLimited, result.Problem);
        Assert.Equal(2, _runner.Requests.Count);
        Assert.Single(_delays);
    }

    [Fact]
    public async Task ALongCooldownFailsAtOnceAndHoldsForOtherAlbums()
    {
        _runner.Prints("[]", exitCode: 4, Limited, "[bunkr][info] Retry-After: 600");
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        var first = await service.InspectAsync(Album);
        var second = await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum"), refresh: true);

        Assert.Equal(TimeSpan.FromSeconds(600), first.RetryAfter);
        Assert.Equal(BunkrInspectionProblem.RateLimited, second.Problem);
        Assert.InRange(second.RetryAfter!.Value, TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(720));
        Assert.Single(_runner.Requests);
        Assert.Empty(_delays);

        _now += TimeSpan.FromSeconds(721);
        Assert.Equal(BunkrListingStatus.Uncertain, (await service.InspectAsync(Album)).Status);
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Fact]
    public async Task AnAbsurdRetryAfterIsBounded()
    {
        _runner.Prints("[]", exitCode: 4, Limited, "[bunkr][info] Retry-After: 999999999");
        _runner.Prints(Listing(File(1)));
        var service = CreateService();
        await service.InspectAsync(Album);

        _now += TimeSpan.FromMinutes(18) + TimeSpan.FromSeconds(1);

        Assert.Equal(BunkrListingStatus.Uncertain, (await service.InspectAsync(Album)).Status);
    }

    [Fact]
    public async Task APartialListingIsKeptInsteadOfRetriedButStartsACooldown()
    {
        _runner.Prints(Listing([File(1)], count: 2), exitCode: 0, Limited);
        _runner.Prints(Listing(File(1), File(2)));
        var service = CreateService();

        var partial = await service.InspectAsync(Album);
        Assert.Equal(BunkrListingStatus.Partial, partial.Status);
        Assert.Equal(BunkrInspectionProblem.RateLimited, partial.Problem);
        Assert.Empty(_delays);

        Assert.Equal(2, (await service.InspectAsync(Album, refresh: true)).Items.Count);
        Assert.Single(_delays);
    }

    [Fact]
    public async Task RetriesANetworkFailureAfterAPause()
    {
        _runner.Prints("[]", exitCode: 4, Unavailable);
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task ANetworkFailureWaitsAtLeastAsLongAsTheSiteAsks()
    {
        _runner.Prints("[]", exitCode: 4, Unavailable, "[bunkr][info] Retry-After: 80");
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Fact]
    public async Task ANetworkFailureNeverRetriesSoonerThanItsOwnPause()
    {
        _runner.Prints("[]", exitCode: 4, Unavailable, "[bunkr][info] Retry-After: 1");
        _runner.Prints(Listing(File(1)));

        await CreateService().InspectAsync(Album);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task ADelayAfterTheLastNetworkFailureHoldsForOtherAlbums()
    {
        _runner.Prints("[]", exitCode: 4, Unavailable, "[bunkr][info] Retry-After: 80");
        _runner.Prints("[]", exitCode: 4, Unavailable, "[bunkr][info] Retry-After: 80");
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        var first = await service.InspectAsync(Album);
        Assert.Equal(BunkrInspectionProblem.Network, first.Problem);
        Assert.Equal(TimeSpan.FromSeconds(80), first.RetryAfter);
        Assert.Single(_delays);

        var second = await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum"));

        Assert.Equal(BunkrListingStatus.Uncertain, second.Status);
        Assert.Equal(2, _delays.Count);
        Assert.InRange(_delays[1], TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
        Assert.Equal(3, _runner.Requests.Count);
    }

    [Fact]
    public async Task ALongDelayAfterANetworkFailureFailsAtOnceAndHoldsForOtherAlbums()
    {
        _runner.Prints("[]", exitCode: 4, Unavailable, "[bunkr][info] Retry-After: 600");
        _runner.Prints(Listing(File(1)));
        var service = CreateService();
        var other = Source("https://bunkr.si/a/OtherAlbum");

        var first = await service.InspectAsync(Album);
        var second = await service.InspectAsync(other);

        Assert.Equal(BunkrInspectionProblem.Network, first.Problem);
        Assert.Equal(TimeSpan.FromSeconds(600), first.RetryAfter);
        Assert.Equal(BunkrListingStatus.Failed, second.Status);
        Assert.InRange(second.RetryAfter!.Value, TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(720));
        Assert.Single(_runner.Requests);
        Assert.Empty(_delays);

        _now += TimeSpan.FromSeconds(721);
        Assert.Equal(BunkrListingStatus.Uncertain, (await service.InspectAsync(other)).Status);
    }

    [Fact]
    public async Task AFailedApiRequestIsNotRepeatedAndIsNotKept()
    {
        _runner.Prints(Dump(Error("AbortExtraction", "Album deleted")), exitCode: 1,
            "[bunkr][error] HttpError: '400 Bad Request' for 'https://dl.example.test/api/_001_v2'");
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        Assert.Equal(BunkrInspectionProblem.ServiceError, (await service.InspectAsync(Album)).Problem);
        Assert.Single(_runner.Requests);
        Assert.Equal(BunkrListingStatus.Uncertain, (await service.InspectAsync(Album)).Status);
        Assert.Empty(_delays);
    }

    [Theory]
    [InlineData(Unavailable)]
    // The worst error names the problem, but the site still asked for the delay.
    [InlineData("[bunkr][error] HttpError: '404 Not Found' for 'https://bunkr.si/f/fakeslug00002'")]
    public async Task ADelayDuringAPartialListingHoldsForOtherAlbums(string error)
    {
        _runner.Prints(Listing([File(1)], count: 2), exitCode: 4, Unavailable, "[bunkr][info] Retry-After: 80", error);
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        Assert.Equal(BunkrListingStatus.Partial, (await service.InspectAsync(Album)).Status);
        Assert.Empty(_delays);
        await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum"));

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShorterDelayDoesNotReplaceALongOne(bool inListing)
    {
        PrintsDelays(600, 1, inListing);
        var service = CreateService();

        var first = await service.InspectAsync(Album);
        var second = await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum"));

        Assert.Equal(BunkrInspectionProblem.Network, first.Problem);
        Assert.Equal(TimeSpan.FromSeconds(600), first.RetryAfter);
        Assert.Equal(BunkrInspectionProblem.RateLimited, second.Problem);
        Assert.InRange(second.RetryAfter!.Value, TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(720));
        Assert.Single(_runner.Requests);
        Assert.Empty(_delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForTheLongestDelayOfARun(bool inListing)
    {
        PrintsDelays(80, 1, inListing);
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Theory]
    [InlineData(BunkrInspectionProblem.UnexpectedContent)]
    [InlineData(BunkrInspectionProblem.TimedOut)]
    [InlineData(BunkrInspectionProblem.OutputTooLarge)]
    public async Task ADelayBeforeAnUnusableRunHoldsForOtherAlbums(BunkrInspectionProblem problem)
    {
        RunsInto(problem, Unavailable, "[bunkr][info] Retry-After: 80");
        _runner.Prints(Listing(File(1)));
        var service = CreateService(ShortTimeout);

        var first = await service.InspectAsync(FilePage).WaitAsync(Patience);

        // The delay does not replace the reason, and does not make it worth another run.
        Assert.Equal(BunkrListingStatus.Failed, first.Status);
        Assert.Equal(problem, first.Problem);
        Assert.Equal(TimeSpan.FromSeconds(80), first.RetryAfter);
        Assert.Single(_runner.Requests);
        Assert.Empty(_delays);

        await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum")).WaitAsync(Patience);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Theory]
    [InlineData(BunkrInspectionProblem.UnexpectedContent)]
    [InlineData(BunkrInspectionProblem.TimedOut)]
    [InlineData(BunkrInspectionProblem.OutputTooLarge)]
    public async Task ALongDelayBeforeAnUnusableRunStartsNothingForOtherAlbums(BunkrInspectionProblem problem)
    {
        RunsInto(problem, Unavailable, "[bunkr][info] Retry-After: 600");
        var service = CreateService(ShortTimeout);

        var first = await service.InspectAsync(FilePage).WaitAsync(Patience);
        var second = await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum")).WaitAsync(Patience);

        Assert.Equal(problem, first.Problem);
        Assert.Equal(TimeSpan.FromSeconds(600), first.RetryAfter);
        Assert.Equal(BunkrInspectionProblem.RateLimited, second.Problem);
        Assert.InRange(second.RetryAfter!.Value, TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(720));
        Assert.Single(_runner.Requests);
        Assert.Empty(_delays);
    }

    [Theory]
    [InlineData(BunkrInspectionProblem.UnexpectedContent)]
    [InlineData(BunkrInspectionProblem.TimedOut)]
    [InlineData(BunkrInspectionProblem.OutputTooLarge)]
    public async Task ARateLimitBeforeAnUnusableRunStartsTheUsualCooldown(BunkrInspectionProblem problem)
    {
        RunsInto(problem, Limited);
        _runner.Prints(Listing(File(1)));
        var service = CreateService(ShortTimeout);

        Assert.Equal(problem, (await service.InspectAsync(FilePage).WaitAsync(Patience)).Problem);
        Assert.Single(_runner.Requests);
        await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum")).WaitAsync(Patience);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(36));
    }

    [Fact]
    public async Task ADelayBeforeACancelledRunHoldsForOtherAlbums()
    {
        var printed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.Runs(async (_, print, token) =>
        {
            await print("[bunkr][info] Retry-After: 80", true);
            printed.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        });
        _runner.Prints(Listing(File(1)));
        using var cancellation = new CancellationTokenSource();
        var service = CreateService();

        var inspection = service.InspectAsync(Album, cancellationToken: cancellation.Token);
        await printed.Task.WaitAsync(Patience);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection.WaitAsync(Patience));
        await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum")).WaitAsync(Patience);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
        Assert.Equal(1, _runner.MostAtOnce);
    }

    [Fact]
    public async Task ADelayBeforeAnUnexpectedErrorHoldsForOtherAlbums()
    {
        _runner.Runs(async (_, print, _) =>
        {
            await print("[bunkr][info] Retry-After: 80", true);
            throw new IOException("pipe");
        });
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        await Assert.ThrowsAsync<IOException>(() => service.InspectAsync(Album));
        await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum")).WaitAsync(Patience);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task ADelayThatARunRecoveredFromStartsNoCooldown()
    {
        _runner.Prints(Listing(File(1)), exitCode: 0, "[bunkr][info] Retry-After: 80");
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        await service.InspectAsync(Album);
        await service.InspectAsync(Source("https://bunkr.si/a/OtherAlbum"));

        Assert.Empty(_delays);
    }

    [Theory]
    [InlineData(Limited)]
    [InlineData(Unavailable)]
    public async Task JitterDoesNotTurnAnAcceptableDelayIntoAFailure(string error)
    {
        _runner.Prints("[]", exitCode: 4, error, "[bunkr][info] Retry-After: 90");
        _runner.Prints(Listing(File(1)));

        var result = await CreateService().InspectAsync(Album);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.Equal(TimeSpan.FromSeconds(90), Assert.Single(_delays));
    }

    [Theory]
    [InlineData("'403 Forbidden'")]
    [InlineData("'404 Not Found'")]
    [InlineData("KeyError")]
    public async Task DoesNotRetryOtherFailures(string error)
    {
        _runner.Prints("[]", exitCode: 1, $"[bunkr][error] {error}");

        Assert.Equal(BunkrListingStatus.Failed, (await CreateService().InspectAsync(Album)).Status);

        Assert.Single(_runner.Requests);
        Assert.Empty(_delays);
    }

    [Fact]
    public async Task CancellationEndsACooldown()
    {
        _runner.Prints("[]", exitCode: 4, Limited);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var service = CreateService(delay: (_, token) =>
        {
            waiting.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var inspection = service.InspectAsync(Album, cancellationToken: cancellation.Token);
        await waiting.Task.WaitAsync(Patience);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection.WaitAsync(Patience));
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task AnUnexpectedErrorReachesTheCallerAndDoesNotBlockTheNextInspection()
    {
        _runner.Runs((_, _, _) => throw new IOException("pipe"));
        _runner.Prints(Listing(File(1)));
        var service = CreateService();

        await Assert.ThrowsAsync<IOException>(() => service.InspectAsync(Album));

        Assert.Equal(BunkrListingStatus.Uncertain, (await service.InspectAsync(Album).WaitAsync(Patience)).Status);
    }

    // Real time, unlike the cooldowns. The runs that should finish do so without waiting.
    private static BunkrInspectionLimits ShortTimeout { get; } = new() { Timeout = TimeSpan.FromMilliseconds(50) };

    /// <summary>Prepares a run for <see cref="FilePage"/> that prints the errors first and then ends in the given way.</summary>
    private void RunsInto(BunkrInspectionProblem problem, params string[] errors) => _runner.Runs(async (request, print, token) =>
    {
        foreach (var error in errors) await print(error, true);
        switch (problem)
        {
            case BunkrInspectionProblem.UnexpectedContent:
                await print(Listing(File(2)), false);
                return 4;
            case BunkrInspectionProblem.OutputTooLarge:
                var line = new string('x', request.MaximumLineLength!.Value);
                await _runner.Output!(new ProcessOutputLine(line, false, default) { IsTruncated = true });
                break;
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return 0;
    });

    /// <summary>Prepares a failed run with one delay in standard error, and then another there or in the listing.</summary>
    private void PrintsDelays(int first, int second, bool inListing)
    {
        string[] errors = [Unavailable, $"[bunkr][info] Retry-After: {first}"];
        if (inListing) _runner.Prints(Dump(Error("HttpError", $"'503 Service Unavailable' (retry-after={second})")), exitCode: 4, errors);
        else _runner.Prints("[]", exitCode: 4, [.. errors, $"[bunkr][info] Retry-After: {second}"]);
    }

    private BunkrInspectionService CreateService(BunkrInspectionLimits? limits = null, Func<TimeSpan, CancellationToken, Task>? delay = null) => new(
        _runner,
        _galleryDl,
        _settings,
        limits ?? new BunkrInspectionLimits(),
        new BunkrRequestGate(
            limits ?? new BunkrInspectionLimits(),
            delay ?? ((time, _) =>
            {
                _delays.Add(time);
                _now += time;
                return Task.CompletedTask;
            }),
            () => _now));

    private delegate Task<int> FakeRun(ProcessRequest request, Func<string, bool, ValueTask> print, CancellationToken token);

    /// <summary>Plays one prepared run per process, and like the real runner reports a cancelled one instead of throwing.</summary>
    private sealed class FakeRunner : IProcessRunnerService
    {
        private readonly ConcurrentQueue<FakeRun> _runs = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;
        private int _stopped;

        public ConcurrentQueue<ProcessRequest> Requests { get; } = new();
        public Func<ProcessOutputLine, ValueTask>? Output { get; private set; }
        public Task Started => _started.Task;
        public int Stopped => _stopped;
        public int MostAtOnce { get; private set; }

        public void Runs(FakeRun run) => _runs.Enqueue(run);

        public void RunsUntilStopped() => Runs(async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        });

        public void Prints(string output, int exitCode = 0, params string[] errors) => Runs(async (_, print, _) =>
        {
            // Leaves the caller, so that inspections which are not serialized would overlap.
            await Task.Yield();
            foreach (var error in errors) await print(error, true);
            foreach (var line in output.Split('\n')) await print(line.TrimEnd('\r'), false);
            return exitCode;
        });

        public TaskCompletionSource PrintsWhenAllowed(string output)
        {
            var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Runs(async (_, print, token) =>
            {
                await allowed.Task.WaitAsync(token);
                await print(output, false);
                return 0;
            });
            return allowed;
        }

        public async Task<ProcessRunResult> RunAsync(
            ProcessRequest request,
            Func<ProcessOutputLine, ValueTask> onOutput,
            Action<int>? onStarted = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            Output = onOutput;
            Assert.True(_runs.TryDequeue(out var run), "An unexpected process was started.");
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
            _started.TrySetResult();
            try
            {
                return new ProcessRunResult(
                    await run(request, (text, isError) => onOutput(new ProcessOutputLine(text, isError, default)), cancellationToken),
                    false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _stopped);
                return new ProcessRunResult(-1, true);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    private sealed class StubSettings : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
