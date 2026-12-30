using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;
using static RaysLoader.Tests.BunkrFixtures;
using File = System.IO.File;

namespace RaysLoader.Tests;

public sealed class BunkrDownloadExecutorTests : IDisposable
{
    private const string Tool = @"C:\Fake tools\gallery-dl.exe";
    private const string SignedLink = "https://media.example.test/storage/private-name.mp4" + SignedQuery;
    private const string Limited = "[downloader.http][warning] '429 Too Many Requests' for '" + SignedLink + "' (1/2)";
    private const string Expired = "[downloader.http][warning] '403 Forbidden' for '" + SignedLink + "'";
    private const string Failed = "[download][error] Failed to download private-name";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "RaysLoaderTests", Guid.NewGuid().ToString("N"));
    private readonly string _output;
    private readonly FakeSite _site = new();
    private readonly StubSettings _settings = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly BunkrRequestGate _gate;
    private readonly FakeGalleryDl _galleryDl;
    private string _tool = Tool;
    private TimeSpan _now = TimeSpan.FromHours(1);

    public BunkrDownloadExecutorTests()
    {
        _output = Path.Combine(_root, "Media");
        Directory.CreateDirectory(_output);
        _galleryDl = new FakeGalleryDl(() => _tool);
        _gate = new BunkrRequestGate(
            new BunkrInspectionLimits(),
            (time, _) =>
            {
                _delays.Add(time);
                _now += time;
                return Task.CompletedTask;
            },
            () => _now);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // The transfer

    [Fact]
    public async Task SavesTheUnchangedOriginalAndNothingElse()
    {
        var task = CreateTask(file => file with { SizeBytes = _site.Original.Length });

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        var saved = Assert.Single(Directory.GetFileSystemEntries(_output));
        Assert.Equal(Path.Combine(_output, "take-01.mp4"), saved);
        Assert.Equal(_site.Original, File.ReadAllBytes(saved));
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(saved, task.OutputFilename);
        Assert.Equal(100, task.ProgressPercent);
        Assert.Null(task.ProcessId);
        Assert.NotNull(task.StartedAt);
        Assert.NotNull(task.CompletedAt);
    }

    [Fact]
    public async Task RunsOneIsolatedTransferThatIgnoresTheMediaOptions()
    {
        _settings.Current.AdditionalArguments = "--embed-metadata";
        _settings.Current.PreserveTemporaryFiles = true;
        var task = new DownloadTask(BunkrRequest(_output) with
        {
            Mode = DownloadMode.AudioOnly,
            AudioFormat = "mp3",
            BrowserCookies = "firefox",
            AdditionalArguments = "--write-subs --proxy http://ignored.example.test",
            WriteThumbnail = true,
            Trim = new TrimRange(true, 1, 2),
        });

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        var request = Assert.Single(_site.Requests);
        Assert.Equal(Tool, request.FileName);
        Assert.Equal(
            [
                "--config-ignore", "--no-input", "--no-colors", "--no-postprocessors", "-o", "cache.file=null",
                "--retries", "1", "--http-timeout", "30",
                .. GalleryDlCommand.ExtractorArguments(AppContext.BaseDirectory),
                "--no-mtime", "-o", "downloader.adjust-extensions=false",
                "-o", """output.mode={"start":"","skip":"","success":"rays-saved\n","progress":"rays-progress:{0}|{1}|\n","progress-total":"rays-progress:{0}|{1}|{3}\n"}""",
                "-D", ".", "-f", "original",
                "--filter", "uuid.lower() == '00000000-0000-4000-8000-000000000001'",
                "https://bunkr.si/f/fakeslug00001",
            ],
            request.Arguments);
        Assert.Null(request.Environment);
        Assert.NotNull(request.MaximumLineLength);
        Assert.Equal(_output, Path.GetDirectoryName(request.WorkingDirectory));
        Assert.Equal(_site.Original, File.ReadAllBytes(Path.Combine(_output, "take-01.mp4")));
    }

    [Theory]
    [InlineData("Invented album", "Invented album")]
    [InlineData("..", "Untitled")]
    [InlineData(@"..\..\%TEMP%", ".._.._%TEMP%")]
    [InlineData("NUL", "_NUL")]
    public async Task SavesIntoAFolderNamedAfterTheTitleAndNeverNestsIt(string title, string folder)
    {
        var task = new DownloadTask(BunkrRequest(_output) with { SubfolderByTitle = true, SubfolderTitle = title });
        _site.PageUuid = Uuid(2);
        await FailAsync(task);
        // A download that fails leaves no empty folder.
        Assert.Empty(Directory.GetFileSystemEntries(_output));

        _site.PageUuid = Uuid(1);
        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);
        var first = task.OutputFilename;
        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        var directory = Path.Combine(_output, folder);
        Assert.Equal([directory], Directory.GetFileSystemEntries(_output));
        Assert.Equal(Path.Combine(directory, "take-01.mp4"), first);
        Assert.Equal(Path.Combine(directory, "take-01 (1).mp4"), task.OutputFilename);
        Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);
        Assert.Equal(_output, task.OutputDirectory);
    }

    [Fact]
    public async Task ATitleDoesNotLeadThroughALink()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        CreateJunction(Path.Combine(_output, "Movies"), elsewhere);
        var task = new DownloadTask(BunkrRequest(_output) with { SubfolderByTitle = true, SubfolderTitle = "Movies" });

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(Path.Combine(_output, "Movies_", "take-01.mp4"), task.OutputFilename);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        // A recursive delete reports an error for a junction without administrator rights.
        Directory.Delete(Path.Combine(_output, "Movies"));
    }

    [Fact]
    public async Task UsesTheProxyFromTheSettings()
    {
        _settings.Current.Proxy = "http://user:FAKE-PASSWORD@proxy.example.test:8080";
        var task = CreateTask();

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        var arguments = Assert.Single(_site.Requests).Arguments.ToList();
        Assert.Equal(_settings.Current.Proxy, arguments[arguments.IndexOf("--proxy") + 1]);
        Assert.DoesNotContain("FAKE-PASSWORD", task.LogText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APageWithAnotherFileSavesNothing()
    {
        _site.PageUuid = Uuid(2);

        var failure = await FailAsync(CreateTask());

        Assert.Contains("no longer gives the expected file", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task AProviderIdNeverReplacesAUuidThatThePageNoLongerHas(int? pageUuid)
    {
        _site.PageUuid = pageUuid is { } number ? Uuid(number) : null;

        var failure = await FailAsync(CreateTask(file => file with { ProviderId = "1001" }));

        Assert.Contains("no longer gives the expected file", failure.Message, StringComparison.Ordinal);
        Assert.Equal("uuid.lower() == '00000000-0000-4000-8000-000000000001'", FilterOf(Assert.Single(_site.Requests)));
    }

    [Fact]
    public async Task AFileWithoutAUuidIsCheckedByItsProviderId()
    {
        _site.PageUuid = null;
        var task = CreateTask(file => WithoutUuid(file) with { SizeBytes = _site.Original.Length });

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        // One process checks and transfers.
        var request = Assert.Single(_site.Requests);
        Assert.Equal("id_url == '1001'", FilterOf(request));
        Assert.Equal("https://bunkr.si/f/fakeslug00001", request.Arguments[^1]);
        Assert.Equal(_site.Original, File.ReadAllBytes(Path.Combine(_output, "take-01.mp4")));
        Assert.DoesNotContain("1001", task.LogText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1002")]
    [InlineData("10010")]
    public async Task APageWithoutTheExpectedProviderIdSavesNothing(string? providerId)
    {
        _site.PageUuid = null;
        _site.PageProviderId = providerId;

        var failure = await FailAsync(CreateTask(WithoutUuid));

        Assert.Contains("no longer gives the expected file", failure.Message, StringComparison.Ordinal);
        Assert.Contains("add the file again", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("100", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheProviderIdIsCheckedAgainForEveryAttempt()
    {
        var executor = CreateExecutor();
        var task = CreateTask(WithoutUuid);
        _site.Prints(4, Expired, Failed);
        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));
        _site.PageProviderId = "1002";

        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));

        Assert.Equal(["id_url == '1001'", "id_url == '1001'"], _site.Requests.Select(FilterOf));
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public Task AFileWithoutAUuidStillNeedsTheListedSize() =>
        FailAsync(CreateTask(file => WithoutUuid(file) with { SizeBytes = _site.Original.Length + 1 }));

    [Fact]
    public async Task ARequestWithoutAnyIdentitySaysWhatToDo()
    {
        var failure = await FailAsync(CreateTask(file => file with { Uuid = null }));

        Assert.Contains("no file ID", failure.Message, StringComparison.Ordinal);
        Assert.Contains("add the file again", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task ThePageIsReadAgainForEveryAttempt()
    {
        var executor = CreateExecutor();
        var task = CreateTask();
        _site.Prints(4, Expired, Failed);

        var failure = await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));
        await executor.ExecuteAsync(task, CancellationToken.None);

        Assert.Contains("refused", failure.Message, StringComparison.Ordinal);
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(2, _site.Requests.Count);
        Assert.All(_site.Requests, request => Assert.Equal("https://bunkr.si/f/fakeslug00001", request.Arguments[^1]));
        Assert.Equal(2, _site.Requests.Select(request => request.WorkingDirectory).Distinct().Count());
    }

    // Requests

    public static TheoryData<string> MalformedRequestNames() => new(MalformedRequests.Keys);

    private static readonly Dictionary<string, Func<DownloadRequest, DownloadRequest>> MalformedRequests = new()
    {
        ["another provider"] = request => request with { Provider = DownloadProvider.YtDlp },
        ["no file"] = request => request with { BunkrFile = null },
        ["an album page"] = request => ChangePage(request, "https://bunkr.si/a/FakeAlbum"),
        ["a spoofed host"] = request => ChangePage(request, "https://bunkr.si.example.test/f/fakeslug00001"),
        ["another site"] = request => ChangePage(request, "https://example.test/f/fakeslug00001"),
        ["credentials"] = request => ChangePage(request, "https://user:pass@bunkr.si/f/fakeslug00001"),
        ["a relative page"] = request => ChangeFile(request, file => file with { Page = new Uri("/f/fakeslug00001", UriKind.Relative) }),
        ["a link to an album"] = request => request with { Url = "https://bunkr.si/a/FakeAlbum" },
        ["a link to another file"] = request => request with { Url = "https://bunkr.si/f/fakeslug00002" },
        ["a link that is no link"] = request => request with { Url = "fakeslug00001" },
        ["no identity"] = request => ChangeFile(request, file => file with { Uuid = Guid.Empty }),
        ["an empty UUID next to a provider ID"] = request => ChangeFile(request, file => file with { Uuid = Guid.Empty, ProviderId = "1001" }),
        ["a provider ID with code"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = "1001' or '1'=='1" }),
        ["a provider ID with a quote"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = "'" }),
        ["a provider ID with a line break"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = "1001\n" }),
        ["a provider ID that is a variable"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = "id_url" }),
        ["a provider ID of zero"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = "0" }),
        ["a provider ID in other digits"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = "\u0661\u0660" }),
        ["a provider ID that is too long"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = new string('1', 21) }),
        ["a null provider ID"] = request => ChangeFile(request, file => file with { Uuid = null, ProviderId = null! }),
        ["an unsupported kind"] = request => ChangeFile(request, file => file with { Kind = BunkrMediaKind.Unsupported }),
        ["an unknown kind"] = request => ChangeFile(request, file => file with { Kind = (BunkrMediaKind)9 }),
        ["an empty size"] = request => ChangeFile(request, file => file with { SizeBytes = 0 }),
        ["a negative size"] = request => ChangeFile(request, file => file with { SizeBytes = -1 }),
        ["no name"] = request => ChangeFile(request, file => file with { Name = "" }),
        ["a name without a type"] = request => ChangeFile(request, file => file with { Name = "fakeslug00001" }),
        ["a program"] = request => ChangeFile(request, file => file with { Name = "fakeslug00001.exe" }),
        ["a program that looks like a video"] = request => ChangeFile(request, file => file with { Name = "fakeslug00001.mp4 .exe" }),
        ["audio"] = request => ChangeFile(request, file => file with { Name = "fakeslug00001.mp3" }),
        ["an image called a video"] = request => ChangeFile(request, file => file with { Name = "fakeslug00001.jpg" }),
    };

    [Theory]
    [MemberData(nameof(MalformedRequestNames))]
    public async Task MalformedRequestsStartNoProcess(string problem)
    {
        var task = new DownloadTask(MalformedRequests[problem](BunkrRequest(_output)));

        var failure = await FailAsync(task);

        Assert.DoesNotContain("fakeslug", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task AnUnusableFolderFailsWithoutAProcess()
    {
        var task = new DownloadTask(BunkrRequest(@"relative\folder"));

        var failure = await FailAsync(task);

        Assert.Contains("output folder", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("relative", failure.ToString(), StringComparison.Ordinal);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task ALongFolderPathWorks()
    {
        var folder = Path.Combine([_output, .. Enumerable.Repeat(new string('d', 60), 5)]);
        var task = new DownloadTask(BunkrRequest(folder));

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(Path.Combine(folder, "take-01.mp4"), Assert.Single(Directory.GetFileSystemEntries(folder)));
        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
    }

    [Fact]
    public async Task AMissingToolIsNamedWithoutAProcess()
    {
        _tool = string.Empty;

        var failure = await Assert.ThrowsAsync<MissingToolException>(() => CreateExecutor().ExecuteAsync(CreateTask(), CancellationToken.None));

        Assert.Contains("gallery-dl", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_site.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task AFirstDownloadInstallsTheToolBeforeItTakesItsTurn()
    {
        _tool = string.Empty;
        var installing = string.Empty;
        var task = CreateTask();
        _galleryDl.Install = async _ =>
        {
            installing = task.CurrentOperation;
            // Installing needs a turn itself.
            await _gate.EnterAsync(CancellationToken.None).WaitAsync(Patience);
            _gate.Leave();
            _tool = Tool;
        };

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.Contains("Installing gallery-dl", installing, StringComparison.Ordinal);
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(Tool, Assert.Single(_site.Requests).FileName);
    }

    [Fact]
    public async Task CancellingADownloadDuringTheInstallationEndsIt()
    {
        _tool = string.Empty;
        _galleryDl.Install = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        using var cancellation = new CancellationTokenSource();
        var download = CreateExecutor().ExecuteAsync(CreateTask(), cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(Patience));
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task UsesTheToolThatIsThereWhenItsTurnComes()
    {
        const string Managed = @"C:\Fake managed tools\gallery-dl.exe";
        await _gate.EnterAsync(CancellationToken.None);
        var download = CreateExecutor().ExecuteAsync(CreateTask(), CancellationToken.None);

        _tool = Managed;
        _gate.Leave();
        await download.WaitAsync(Patience);

        Assert.Equal(Managed, Assert.Single(_site.Requests).FileName);
    }

    [Fact]
    public async Task AToolThatDisappearedWhileWaitingIsMissing()
    {
        await _gate.EnterAsync(CancellationToken.None);
        var download = CreateExecutor().ExecuteAsync(CreateTask(), CancellationToken.None);

        _tool = string.Empty;
        _gate.Leave();

        await Assert.ThrowsAsync<MissingToolException>(() => download.WaitAsync(Patience));
        await _gate.EnterAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task AToolThatCannotStartFailsWithoutItsPath()
    {
        _site.Runs(_ => Task.FromException<int>(new ProcessLaunchException($"Could not start '{Tool}'.", new InvalidOperationException())));

        var failure = await FailAsync(CreateTask());

        Assert.DoesNotContain("Fake tools", failure.ToString(), StringComparison.Ordinal);
    }

    // What the tool leaves

    [Fact]
    public Task ANonzeroExitFailsEvenWithACompleteFile() => FailsAfter(run => { run.Save(); return 4; });

    [Fact]
    public async Task AReportedErrorFailsEvenWithACompleteFile()
    {
        _site.Runs(async run =>
        {
            run.Save();
            await run.ReportSavedAsync();
            await run.PrintErrorAsync("[bunkr][error] HttpError: something private");
            return 0;
        });

        await FailAsync(CreateTask());
    }

    [Fact]
    public Task AMissingFileFails() => FailsAfter(_ => 0);

    [Fact]
    public Task AnUnfinishedFileFails() => FailsAfter(run => { run.Save("original.part"); return 0; });

    [Fact]
    public Task ASecondFileFails() => FailsAfter(run => { run.Save(); run.Save("another"); return 0; });

    [Fact]
    public Task AFileWithAnotherNameFails() => FailsAfter(run => { run.Save("another"); return 0; });

    [Fact]
    public Task AnEmptyFileFails() => FailsAfter(run => { File.WriteAllBytes(run.PathOf("original"), []); return 0; });

    [Fact]
    public Task AFolderFails() => FailsAfter(run => { Directory.CreateDirectory(run.PathOf("original")); return 0; });

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task AnotherSizeThanExpectedFails(int difference)
    {
        var failure = await FailAsync(CreateTask(file => file with { SizeBytes = _site.Original.Length + difference }));

        Assert.Contains("size", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALinkFailsAndWhatItPointsToIsLeftAlone()
    {
        var elsewhere = CreateFolderElsewhere();

        await FailsAfter(run => { CreateJunction(run.PathOf("original"), elsewhere); return 0; });

        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "original")));
    }

    [Fact]
    public async Task TheWorkingFolderCannotBeReplacedOrRedirectedDuringTheTransfer()
    {
        var elsewhere = CreateFolderElsewhere();
        _site.Runs(async run =>
        {
            var folder = run.Request.WorkingDirectory!;
            Assert.ThrowsAny<IOException>(() => Directory.Move(folder, Path.Combine(_root, "Moved")));
            Assert.ThrowsAny<IOException>(() => Directory.Delete(folder));
            Assert.ThrowsAny<IOException>(() => Directory.Move(_output, _output + " moved"));
            // Nothing that the app holds may be removable, because Windows can turn an empty folder into a link.
            foreach (var file in Directory.GetFiles(folder)) Assert.ThrowsAny<IOException>(() => File.Delete(file));
            Assert.Equal(ErrorDirectoryNotEmpty, TurnIntoJunction(folder, elsewhere));
            return await run.ServeAsync();
        });
        var task = CreateTask(file => file with { SizeBytes = _site.Original.Length });

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(task.OutputFilename, Assert.Single(Directory.GetFileSystemEntries(_output)));
        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "original")));
        Assert.Single(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task ARealProcessCanWriteAndRenameInTheHeldFolder()
    {
        var staging = BunkrStaging.Create(Guid.NewGuid(), _output);
        staging.BeginUse();
        var lines = new ConcurrentQueue<string>();

        // Like gallery-dl, which finishes a partial file by renaming it.
        var run = await new ProcessRunnerService().RunAsync(
            new ProcessRequest(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "echo content>original.part&&ren original.part original&&echo rays-saved"], staging.Root),
            line =>
            {
                lines.Enqueue(line.Text);
                return ValueTask.CompletedTask;
            });
        var saved = staging.Publish(expectedSize: 9, _output, "take-01.mp4");
        staging.EndUse();

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("rays-saved", Assert.Single(lines));
        Assert.Equal(BunkrStaging.DeleteResult.Deleted, await staging.DeleteAsync());
        Assert.Equal(saved, Assert.Single(Directory.GetFileSystemEntries(_output)));
        Assert.Equal("content\r\n", File.ReadAllText(saved));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkingFolderReplacedBeforeTheStartStartsNothingAndIsLeftAlone(bool discardAll)
    {
        FileStream? locked = null;
        var executor = CreateExecutor(probe: new BunkrStagingProbe
        {
            FolderCreated = path =>
            {
                MoveAway(path);
                Directory.CreateDirectory(Path.Combine(path, "Nested"));
                File.WriteAllText(Path.Combine(path, "Nested", "notes.txt"), "unrelated");
                // Would make the app try the deletion again later, if it took the folder for its own.
                locked = new FileStream(Path.Combine(path, "Nested", "locked"), FileMode.Create, FileAccess.Write, FileShare.None);
            },
        });
        var task = CreateTask();

        await FailBeforeTheStartAsync(executor, task, () => locked!.Dispose(), discardAll);

        var replacement = Assert.Single(Directory.GetFileSystemEntries(_output));
        Assert.Equal("Nested", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(replacement))));
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(replacement, "Nested", "notes.txt")));
        Assert.True(File.Exists(Path.Combine(replacement, "Nested", "locked")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkingFolderReplacedByALinkBeforeTheStartStartsNothingAndIsLeftAlone(bool discardAll)
    {
        var elsewhere = CreateFolderElsewhere();
        var executor = CreateExecutor(probe: new BunkrStagingProbe
        {
            FolderCreated = path =>
            {
                MoveAway(path);
                CreateJunction(path, elsewhere);
            },
        });

        await FailBeforeTheStartAsync(executor, CreateTask(), null, discardAll);

        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "original")));
        Assert.Single(Directory.GetFileSystemEntries(elsewhere));
        // The link is not the folder that was created for the download, so it is not deleted either.
        var link = Assert.Single(Directory.GetFileSystemEntries(_output));
        Assert.Equal(elsewhere, new DirectoryInfo(link).LinkTarget);
        // The recursive deletion after the test fails on a link inside a folder.
        Directory.Delete(link);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkingFolderTurnedIntoALinkBeforeTheStartStartsNothing(bool discardAll)
    {
        var elsewhere = CreateFolderElsewhere();
        // Still the same folder to Windows, unlike one that was replaced.
        var executor = CreateExecutor(probe: new BunkrStagingProbe { FolderCreated = path => Assert.Equal(0, TurnIntoJunction(path, elsewhere)) });

        await FailBeforeTheStartAsync(executor, CreateTask(), null, discardAll);

        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "original")));
        Assert.Single(Directory.GetFileSystemEntries(elsewhere));
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task AWorkingFolderThatIsNotEmptyStartsNothing()
    {
        // Just what the tool would leave, in the app's own folder.
        var executor = CreateExecutor(probe: new BunkrStagingProbe { FolderCreated = path => File.WriteAllBytes(Path.Combine(path, "original"), Other()) });
        _site.PageUuid = Uuid(2);

        await FailBeforeTheStartAsync(executor, CreateTask(file => file with { SizeBytes = _site.Original.Length }), null, discardAll: true);

        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileThatAppearsDuringTheTransferIsNotTakenForTheDownload(bool pageMatches)
    {
        if (!pageMatches) _site.PageUuid = Uuid(2);
        _site.Runs(run =>
        {
            File.WriteAllBytes(run.PathOf("original"), Other());
            // Skips a file that is there already, or finds no match. Both end well.
            return run.ServeAsync();
        });

        await FailAsync(CreateTask(file => file with { SizeBytes = _site.Original.Length }));

        Assert.Single(_site.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rays-saved private-name")]
    [InlineData("# original")]
    public async Task ACompleteFileWithoutTheReportOfASuccessFails(string printed)
    {
        _site.Runs(async run =>
        {
            run.Save();
            await run.Print(printed, false);
            // Only standard output counts.
            await run.PrintErrorAsync("rays-saved");
            return 0;
        });
        var task = CreateTask(file => file with { SizeBytes = _site.Original.Length });

        await FailAsync(task);

        Assert.DoesNotContain("private-name", task.LogText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatSomethingCanStillWriteToIsNotSaved()
    {
        FileStream? writer = null;
        _site.Runs(async run =>
        {
            var exitCode = await run.ServeAsync();
            writer = new FileStream(run.PathOf("original"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return exitCode;
        });
        var executor = CreateExecutor();
        var task = CreateTask(file => file with { SizeBytes = _site.Original.Length });

        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));
        writer!.Dispose();
        await executor.DiscardAsync(task);

        Assert.NotEqual(DownloadState.Completed, task.State);
        Assert.Empty(task.OutputFilename);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task TheCheckedFileCannotBeSwappedWhileAFreeNameIsSought()
    {
        var existing = new[] { "take-01.mp4", "take-01 (1).mp4" }.Select(name => Path.Combine(_output, name)).ToArray();
        foreach (var file in existing) File.WriteAllText(file, "mine");
        var other = Other();
        var attempts = 0;
        var succeeded = 0;
        void Attempt(Action change)
        {
            attempts++;
            try { change(); succeeded++; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        var executor = CreateExecutor(probe: new BunkrStagingProbe
        {
            NameTaken = original =>
            {
                Attempt(() => { using var writer = new FileStream(original, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); writer.Write(other); });
                Attempt(() => { File.Move(original, Path.Combine(_root, "Moved " + attempts)); File.WriteAllBytes(original, other); });
                Attempt(() => { File.Delete(original); File.WriteAllBytes(original, other); });
            },
        });
        var task = CreateTask(file => file with { SizeBytes = _site.Original.Length });

        await executor.ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
        Assert.Equal((6, 0), (attempts, succeeded));
        Assert.Equal(Path.Combine(_output, "take-01 (2).mp4"), task.OutputFilename);
        Assert.All(existing, file => Assert.Equal("mine", File.ReadAllText(file)));
        Assert.Equal(3, Directory.GetFileSystemEntries(_output).Length);
    }

    [Theory]
    [InlineData(Expired, "refused")]
    [InlineData(Limited, "limiting")]
    [InlineData("[downloader.http][warning] '404 Not Found' for '" + SignedLink + "'", "no longer exists")]
    [InlineData("[downloader.http][warning] '503 Service Unavailable' for '" + SignedLink + "' (2/2)", "could not be reached")]
    [InlineData("[bunkr][error] HttpError: '404 Not Found' for 'https://bunkr.si/f/private-name'", "no longer exists")]
    [InlineData("[bunkr][error] HttpError: '400 Bad Request' for 'https://media.example.test/api/_001_v2'", "does not show whether")]
    [InlineData("[bunkr][error] HttpError: '404 Not Found' for 'https://media.example.test/api/_001_v2'", "does not show whether")]
    [InlineData("[bunkr][error] HttpError: '404 Not Found' for 'https://bunkr.si/sign?path=/private-name'", "does not show whether")]
    [InlineData("[bunkr][error] HttpError: '403 Forbidden' for 'https://media.example.test/sign?path=/private-name'", "refused")]
    [InlineData("Traceback: private-name", "could not download")]
    public async Task ProblemsAreExplainedWithoutWhatTheToolPrinted(string line, string explanation)
    {
        _site.Prints(4, line, Failed);
        var task = CreateTask();

        var failure = await FailAsync(task);

        Assert.Contains(explanation, failure.Message, StringComparison.Ordinal);
        foreach (var secret in new[] { "private-name", "FAKE-SIGNATURE", "media.example.test", "fakeslug", "take-01" })
        {
            Assert.DoesNotContain(secret, failure.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, task.LogText, StringComparison.Ordinal);
        }
    }

    // Requests to the site

    [Fact]
    public async Task ARateLimitDelaysTheNextInspectionToo()
    {
        _site.Prints(4, Limited, "[downloader.http][info] Retry-After: 40", Failed);
        await FailAsync(CreateTask());
        Assert.Empty(_delays);

        _site.PrintsListing();
        await CreateInspection().InspectAsync(FilePage);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(48));
    }

    [Theory]
    [InlineData("[downloader.http][info] Retry-After: 40", false)]
    [InlineData("[downloader.http][info] Retry-After: 40", true)]
    [InlineData("[downloader.http][warning] '429 Too Many Requests' (retry-after=40)", false)]
    [InlineData("[downloader.http][warning] '429 Too Many Requests' (retry-after=40)", true)]
    public async Task ARateLimitHoldsForAWaitingInspectionWhenTheToolEndsWellWithoutTheFile(string message, bool leavesAnotherSize)
    {
        Task? inspection = null;
        _site.Runs(async run =>
        {
            // Waits for its turn from now on, so it starts the moment the download gives that up.
            inspection = CreateInspection().InspectAsync(FilePage);
            await run.PrintErrorAsync(message);
            return leavesAnotherSize ? await run.ServeAsync() : 0;
        });
        _site.PrintsListing();

        await FailAsync(CreateTask(file => file with { SizeBytes = _site.Original.Length + 1 }));
        await inspection!.WaitAsync(Patience);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(48));
        Assert.Equal(1, _site.MostAtOnce);
    }

    [Fact]
    public async Task ALongRateLimitFromAnInspectionFailsTheDownloadWithoutAProcess()
    {
        _site.Prints(4, "[bunkr][error] HttpError: '429 Too Many Requests' (retry-after=600)");
        await CreateInspection().InspectAsync(FilePage);

        var failure = await FailAsync(CreateTask());

        Assert.Contains("minutes", failure.Message, StringComparison.Ordinal);
        Assert.Single(_site.Requests);
        Assert.Empty(_delays);
    }

    [Fact]
    public async Task ADelayThatAStoppedDownloadWasAskedForStillHolds()
    {
        using var cancellation = new CancellationTokenSource();
        _site.Runs(async run =>
        {
            await run.PrintErrorAsync("[bunkr][info] Retry-After: 30");
            cancellation.Cancel();
            run.Token.ThrowIfCancellationRequested();
            return 0;
        });
        var executor = CreateExecutor();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(CreateTask(), cancellation.Token));
        await executor.ExecuteAsync(CreateTask(), CancellationToken.None);

        Assert.InRange(Assert.Single(_delays), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(36));
    }

    [Fact]
    public async Task ATransferThatRecoveredFromARateLimitStartsNoCooldown()
    {
        _site.Runs(async run => { await run.PrintErrorAsync(Limited); return await run.ServeAsync(); });
        var executor = CreateExecutor();

        await executor.ExecuteAsync(CreateTask(), CancellationToken.None);
        await executor.ExecuteAsync(CreateTask(), CancellationToken.None);

        Assert.Empty(_delays);
    }

    [Fact]
    public async Task InspectionsAndDownloadsTakeTurns()
    {
        var release = _site.WaitsThenServes();
        _site.PrintsListing();
        var download = CreateExecutor().ExecuteAsync(CreateTask(), CancellationToken.None);
        await _site.Started.WaitAsync(Patience);

        var inspection = CreateInspection().InspectAsync(FilePage);
        await Task.Delay(50);
        Assert.Single(_site.Requests);
        release.SetResult();
        await Task.WhenAll(download, inspection).WaitAsync(Patience);

        Assert.Equal(1, _site.MostAtOnce);
        Assert.Equal(2, _site.Requests.Count);
    }

    // Stopping

    [Fact]
    public async Task StoppingEndsTheProcessAndLeavesNothing()
    {
        using var cancellation = new CancellationTokenSource();
        _site.RunsUntilStopped(run => run.Save("original.part"));
        var task = CreateTask();
        var execution = CreateExecutor().ExecuteAsync(task, cancellation.Token);
        await _site.Started.WaitAsync(Patience);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(Patience));
        Assert.Equal(1, _site.Stopped);
        Assert.Null(task.ProcessId);
        Assert.NotEqual(DownloadState.Completed, task.State);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task StoppingJustAsTheTransferEndsSavesNothing()
    {
        using var cancellation = new CancellationTokenSource();
        _site.Runs(async run =>
        {
            var exitCode = await run.ServeAsync();
            cancellation.Cancel();
            return exitCode;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateExecutor().ExecuteAsync(CreateTask(), cancellation.Token));

        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task ADownloadStoppedWhileItWaitsForItsTurnNeverStarts()
    {
        await _gate.EnterAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var executor = CreateExecutor();
        var execution = executor.ExecuteAsync(CreateTask(), cancellation.Token);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(Patience));
        Assert.Empty(_site.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(_output));

        _gate.Leave();
        await executor.ExecuteAsync(CreateTask(), CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task ASilentTransferIsStopped()
    {
        _site.RunsUntilStopped();

        var failure = await FailAsync(CreateTask(), new BunkrDownloadLimits { IdleTimeout = TimeSpan.FromMilliseconds(50) });

        Assert.Contains("stopped responding", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, _site.Stopped);
    }

    [Fact]
    public async Task OutputKeepsASlowTransferAliveUntilTheOverallLimit()
    {
        var limits = new BunkrDownloadLimits { IdleTimeout = TimeSpan.FromSeconds(2), MaximumRunTime = TimeSpan.FromSeconds(4) };
        _site.Runs(async run =>
        {
            while (true)
            {
                await run.PrintErrorAsync("rays-progress:1.00M|1.00k|");
                await Task.Delay(100, run.Token);
            }
        });
        var elapsed = Stopwatch.StartNew();

        await FailAsync(CreateTask(), limits);

        Assert.True(elapsed.Elapsed > TimeSpan.FromSeconds(3), $"It was stopped after {elapsed.Elapsed}.");
    }

    // Progress

    [Fact]
    public async Task ProgressAndTheFinalStateGoThroughTheRunOnly()
    {
        var updates = new RecordingUi();
        var other = new RecordingUi();
        _site.Runs(async run =>
        {
            await run.PrintErrorAsync("rays-progress:12.34M|1.20M|45");
            return await run.ServeAsync();
        });
        var task = CreateTask();
        var states = new List<DownloadState>();
        task.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(DownloadTask.State)) states.Add(task.State); };

        await CreateExecutor(dispatcher: other).ExecuteAsync(task, updates, CancellationToken.None);

        Assert.Equal(DownloadState.Queued, task.State);
        Assert.Empty(other.Pending);
        updates.RunUntil(() => task.State is DownloadState.Downloading);
        Assert.Equal(45, task.ProgressPercent);
        Assert.Equal("1.20MB/s", task.DownloadSpeed);
        updates.RunUntil(() => task.State is DownloadState.Completed);
        Assert.Empty(updates.Pending);
        Assert.Equal([DownloadState.Preparing, DownloadState.Downloading, DownloadState.Completed], states);
    }

    [Fact]
    public async Task AnUnknownTotalShowsWhatWasReceivedInsteadOfAPercentage()
    {
        var updates = new RecordingUi();
        _site.Runs(async run =>
        {
            await run.PrintErrorAsync("rays-progress:12.34M|1.20M|");
            return await run.ServeAsync();
        });
        var task = CreateTask();

        await CreateExecutor().ExecuteAsync(task, updates, CancellationToken.None);

        updates.RunUntil(() => task.State is DownloadState.Downloading);
        Assert.True(task.IsProgressIndeterminate);
        Assert.Equal("Downloading  \u2022  1.20MB/s", task.StatusSummary);
        Assert.Contains("12.34MB", task.CurrentOperation, StringComparison.Ordinal);
        updates.RunAll();
        Assert.False(task.IsProgressIndeterminate);
        Assert.StartsWith("100% Complete", task.StatusSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APercentageIsOnlyShownWhileTheTotalIsKnown()
    {
        var updates = new RecordingUi();
        _site.Runs(async run =>
        {
            foreach (var progress in new[] { "1.00M|1.20M|", "2.00M|1.20M|40", "3.00M|1.20M|" })
            {
                await run.PrintErrorAsync("rays-progress:" + progress);
                // Longer than the interval between two updates.
                await Task.Delay(150);
            }
            return await run.ServeAsync();
        });
        var task = CreateTask();
        var shown = RecordSummaries(task);

        await CreateExecutor().ExecuteAsync(task, updates, CancellationToken.None);
        Assert.Empty(shown);
        updates.RunAll();

        var percentages = shown.Where(summary => summary.Contains('%')).Select(summary => summary.Split(' ')[0]).Distinct();
        Assert.Equal(["40%", "100%"], percentages);
        Assert.Contains(shown.SkipWhile(summary => !summary.StartsWith("40%", StringComparison.Ordinal)), summary => summary.StartsWith("Downloading", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnreadableProgressIsIgnored()
    {
        _site.Runs(async run =>
        {
            await run.PrintErrorAsync("rays-progress:private-name|x|999");
            await run.PrintErrorAsync("rays-progress:");
            return await run.ServeAsync();
        });
        var task = CreateTask();

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.DoesNotContain("private-name", task.LogText + task.DownloadSpeed + task.CurrentOperation, StringComparison.Ordinal);
        Assert.Equal(DownloadState.Completed, task.State);
    }

    // Names

    [Theory]
    [InlineData(@"..\..\evil.mp4", ".._.._evil.mp4")]
    [InlineData("../evil.mp4", ".._evil.mp4")]
    [InlineData(@"C:\Windows\evil.mp4", "C__Windows_evil.mp4")]
    [InlineData("name.txt:stream.mp4", "name.txt_stream.mp4")]
    [InlineData("a<b>c\"d|e?f*g.mp4", "a_b_c_d_e_f_g.mp4")]
    [InlineData("CON.mp4", "_CON.mp4")]
    [InlineData("nul.tar.mp4", "_nul.tar.mp4")]
    [InlineData("COM1 .mp4", "_COM1.mp4")]
    [InlineData("LPT\u00B9.mp4", "_LPT\u00B9.mp4")]
    [InlineData("trailing. . .mp4", "trailing.mp4")]
    [InlineData("  spaced  .mp4", "spaced.mp4")]
    [InlineData(".mp4", "Bunkr file.mp4")]
    [InlineData(" . .mp4", "Bunkr file.mp4")]
    [InlineData("gpj\u202E\u0007.mp4", "gpj.mp4")]
    [InlineData("Caf\u00E9 \U0001F600.MP4", "Caf\u00E9 \U0001F600.MP4")]
    public async Task HostileNamesStayInTheChosenFolder(string name, string expected)
    {
        await CreateExecutor().ExecuteAsync(CreateTask(file => file with { Name = name }), CancellationToken.None);

        Assert.Equal(expected, Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(_output))));
        Assert.Equal([_output], Directory.GetFileSystemEntries(_root));
        Assert.DoesNotContain(_site.Requests.Single().Arguments, argument => argument.Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALongNameKeepsItsExtension()
    {
        await CreateExecutor().ExecuteAsync(CreateTask(file => file with { Name = new string('x', 5000) + ".mp4" }), CancellationToken.None);

        var name = Path.GetFileName(Assert.Single(Directory.GetFiles(_output)));
        Assert.EndsWith("x.mp4", name, StringComparison.Ordinal);
        Assert.InRange(name.Length, 100, 210);
    }

    [Fact]
    public async Task AnExistingFileIsNeverReplaced()
    {
        var existing = Path.Combine(_output, "take-01.mp4");
        File.WriteAllText(existing, "mine");
        var task = CreateTask();

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.Equal("mine", File.ReadAllText(existing));
        Assert.Equal(Path.Combine(_output, "take-01 (1).mp4"), task.OutputFilename);
        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
    }

    [Fact]
    public async Task AFolderWithTheSameNameIsLeftAloneToo()
    {
        var existing = Path.Combine(_output, "take-01.mp4");
        Directory.CreateDirectory(existing);
        var task = CreateTask();

        await CreateExecutor().ExecuteAsync(task, CancellationToken.None);

        Assert.Empty(Directory.GetFileSystemEntries(existing));
        Assert.Equal(Path.Combine(_output, "take-01 (1).mp4"), task.OutputFilename);
        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
    }

    [Fact]
    public async Task DownloadsThatFinishTogetherGetDifferentNames()
    {
        // Separate gates, so that they really overlap.
        var executors = Enumerable.Range(0, 8).Select(_ => CreateExecutor(gate: new BunkrRequestGate())).ToArray();
        var tasks = executors.Select(_ => CreateTask()).ToArray();

        await Task.WhenAll(executors.Select((executor, index) => Task.Run(() => executor.ExecuteAsync(tasks[index], CancellationToken.None))));

        Assert.Equal(8, tasks.Select(task => task.OutputFilename).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(8, Directory.GetFileSystemEntries(_output).Length);
        Assert.All(tasks, task => Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename)));
    }

    // Cleanup

    [Fact]
    public async Task CleanupLeavesEverythingElseInTheFolderAlone()
    {
        var lookalike = Path.Combine(_output, BunkrStaging.FolderPrefix + "00000000");
        Directory.CreateDirectory(lookalike);
        File.WriteAllText(Path.Combine(lookalike, "original"), "not from this run");
        var clip = Path.Combine(_output, ".rays-clip-00000000");
        Directory.CreateDirectory(clip);
        var executor = CreateExecutor();
        var task = CreateTask();

        await executor.ExecuteAsync(task, CancellationToken.None);
        await executor.DiscardAsync(task);
        var left = await executor.DiscardAllAsync();

        Assert.Empty(left);
        Assert.Equal("not from this run", File.ReadAllText(Path.Combine(lookalike, "original")));
        Assert.True(Directory.Exists(clip));
        Assert.True(File.Exists(task.OutputFilename));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALockedFolderIsReportedAndDeletedLater(bool discardAll)
    {
        FileStream? locked = null;
        _site.Runs(run =>
        {
            locked = new FileStream(run.PathOf("original.part"), FileMode.Create, FileAccess.Write, FileShare.None);
            return Task.FromResult(4);
        });
        var executor = CreateExecutor();
        var task = CreateTask();

        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));
        var folder = Assert.Single(Directory.GetFileSystemEntries(_output));
        Assert.Equal([folder], await executor.DiscardAllAsync());

        // Another download has no business with it.
        locked!.Dispose();
        await executor.DiscardAsync(CreateTask());
        Assert.True(Directory.Exists(folder));

        if (discardAll) Assert.Empty(await executor.DiscardAllAsync());
        else await executor.DiscardAsync(task);
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFolderThatReplacedALeftoverIsNeverDeleted(bool discardAll)
    {
        FileStream? locked = null;
        _site.Runs(run =>
        {
            locked = new FileStream(run.PathOf("original.part"), FileMode.Create, FileAccess.Write, FileShare.None);
            return Task.FromResult(4);
        });
        var executor = CreateExecutor();
        var task = CreateTask();
        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));
        var folder = Assert.Single(Directory.GetFileSystemEntries(_output));
        locked!.Dispose();
        Directory.Move(folder, Path.Combine(_root, "Moved"));
        Directory.CreateDirectory(Path.Combine(folder, "Nested"));
        File.WriteAllText(Path.Combine(folder, "original"), "unrelated");
        File.WriteAllText(Path.Combine(folder, "Nested", "notes.txt"), "unrelated too");

        if (discardAll) Assert.Empty(await executor.DiscardAllAsync());
        else await executor.DiscardAsync(task);
        // Nor by a later attempt to clean up.
        await executor.DiscardAsync(task);
        Assert.Empty(await executor.DiscardAllAsync());

        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(folder, "original")));
        Assert.Equal("unrelated too", File.ReadAllText(Path.Combine(folder, "Nested", "notes.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderCannotBeRedirectedWhileItIsBeingEmptied(bool hasSubfolder)
    {
        var elsewhere = CreateFolderElsewhere();
        var results = new List<(string Name, int Error)>();
        _site.Runs(run =>
        {
            if (hasSubfolder) Directory.CreateDirectory(run.PathOf("Nested"));
            return Task.FromResult(4);
        });
        var executor = CreateExecutor(probe: new BunkrStagingProbe { Emptying = path => results.Add((Path.GetFileName(path), TurnIntoJunction(path, elsewhere))) });
        var task = CreateTask();

        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "original")));
        Assert.Single(Directory.GetFileSystemEntries(elsewhere));
        var root = Path.GetFileName(_site.Requests.Single().WorkingDirectory!);
        Assert.Equal((hasSubfolder ? [root, "Nested"] : new[] { root }).Select(name => (name, ErrorDirectoryNotEmpty)), results);
        // Refused at the first attempt, so nothing is left for a later one.
        Assert.Empty(Directory.GetFileSystemEntries(_output));
        Assert.Empty(await executor.DiscardAllAsync());
    }

    [Fact]
    public async Task CleanupRemovesALinkInsideTheFolderAndNotWhatItPointsTo()
    {
        var elsewhere = CreateFolderElsewhere();
        _site.Runs(run =>
        {
            var nested = Directory.CreateDirectory(run.PathOf("Nested")).FullName;
            run.Save(Path.Combine("Nested", "file"));
            CreateJunction(run.PathOf("link"), elsewhere);
            CreateJunction(Path.Combine(nested, "link"), elsewhere);
            return Task.FromResult(4);
        });

        await FailAsync(CreateTask());

        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "original")));
        Assert.Single(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task CleaningUpTwiceAtOnceIsHarmless()
    {
        FileStream? locked = null;
        _site.Runs(run =>
        {
            locked = new FileStream(run.PathOf("original.part"), FileMode.Create, FileAccess.Write, FileShare.None);
            return Task.FromResult(4);
        });
        var executor = CreateExecutor();
        var task = CreateTask();
        await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None));
        locked!.Dispose();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(() => index % 2 == 0 ? executor.DiscardAsync(task) : executor.DiscardAllAsync())));

        Assert.Empty(await executor.DiscardAllAsync());
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task DiscardingEverythingSparesARunningTransfer()
    {
        var release = _site.WaitsThenServes();
        var executor = CreateExecutor();
        var task = CreateTask();
        var execution = executor.ExecuteAsync(task, CancellationToken.None);
        await _site.Started.WaitAsync(Patience);
        var folder = _site.Requests.Single().WorkingDirectory!;

        await executor.DiscardAsync(task);
        Assert.Equal([folder], await executor.DiscardAllAsync());
        Assert.True(Directory.Exists(folder));

        release.SetResult();
        await execution.WaitAsync(Patience);
        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
        Assert.Empty(await executor.DiscardAllAsync());
    }

    // The queue

    [Fact]
    public async Task ARetryAfterAnExpiredLinkCompletesWithoutYtDlp()
    {
        var ytDlp = new UnusedExecutor();
        await using var queue = CreateQueue(ytDlp, new ImmediateUiDispatcher());
        _site.Prints(4, Expired, Failed);

        var task = queue.Enqueue(BunkrRequest(_output), "Invented title");
        await WaitUntilAsync(() => task.State is DownloadState.Failed && queue.ActiveCount == 0);
        Assert.DoesNotContain("FAKE-SIGNATURE", task.ErrorMessage + task.LogText, StringComparison.Ordinal);
        queue.Retry(task);
        await WaitUntilAsync(() => task.State is DownloadState.Completed);

        Assert.Equal(2, _site.Requests.Count);
        Assert.Equal(0, ytDlp.Calls);
        Assert.Equal(_site.Original, File.ReadAllBytes(task.OutputFilename));
    }

    [Fact]
    public async Task ARetryShowsNoPercentageOfTheRunBeforeIt()
    {
        var ui = new RecordingUi();
        await using var queue = CreateQueue(new UnusedExecutor(), ui);
        _site.Prints(4, "rays-progress:12.34M|1.20M|45", Failed);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _site.Runs(async run =>
        {
            await run.PrintErrorAsync("rays-progress:1.00M|1.20M|");
            await release.Task.WaitAsync(run.Token);
            return await run.ServeAsync();
        });
        var task = queue.Enqueue(BunkrRequest(_output));
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        ui.RunUntil(() => task.State is DownloadState.Failed);
        Assert.Equal(45, task.ProgressPercent);
        var shown = RecordSummaries(task);

        queue.Retry(task);
        await WaitUntilAsync(() =>
        {
            ui.RunAll();
            return task.State is DownloadState.Downloading;
        });
        Assert.True(task.IsProgressIndeterminate);
        Assert.Equal(0, task.ProgressPercent);
        Assert.DoesNotContain(shown, summary => summary.Contains('%'));

        release.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);
        ui.RunAll();
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.False(task.IsProgressIndeterminate);
        Assert.All(shown.Where(summary => summary.Contains('%')), summary => Assert.StartsWith("100% Complete", summary, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnusableFolderStaysOutOfTheQueuesErrorAndLog()
    {
        await using var queue = CreateQueue(new UnusedExecutor(), new ImmediateUiDispatcher());

        var task = queue.Enqueue(BunkrRequest(@"FAKE-PRIVATE\folder"));
        await WaitUntilAsync(() => task.State is DownloadState.Failed && queue.ActiveCount == 0);

        Assert.Contains("output folder", task.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKE-PRIVATE", task.ErrorMessage + task.LogText, StringComparison.Ordinal);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task AFolderThatCannotBeDeletedStaysOutOfTheQueuesErrorAndLog()
    {
        var output = Path.Combine(_output, "FAKE-PRIVATE");
        FileStream? locked = null;
        _site.Runs(run =>
        {
            locked = new FileStream(run.PathOf("original.part"), FileMode.Create, FileAccess.Write, FileShare.None);
            return Task.FromResult(4);
        });
        await using var queue = CreateQueue(new UnusedExecutor(), new ImmediateUiDispatcher());

        var task = queue.Enqueue(BunkrRequest(output));
        await WaitUntilAsync(() => task.State is DownloadState.Failed && queue.ActiveCount == 0);
        locked!.Dispose();

        Assert.Contains("temporary folder", task.LogText, StringComparison.Ordinal);
        foreach (var secret in new[] { "FAKE-PRIVATE", BunkrStaging.FolderPrefix, _root })
            Assert.DoesNotContain(secret, task.ErrorMessage + task.LogText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UpdatesOfAStoppedRunDoNotReachItsRetry()
    {
        var ui = new RecordingUi();
        await using var queue = CreateQueue(new UnusedExecutor(), ui);
        _site.Runs(async run =>
        {
            await run.PrintErrorAsync("rays-progress:12.34M|1.20M|45");
            await Task.Delay(Timeout.InfiniteTimeSpan, run.Token);
            return 0;
        });
        var release = _site.WaitsThenServes();

        var task = queue.Enqueue(BunkrRequest(_output));
        await _site.Started.WaitAsync(Patience);
        ui.RunUntil(() => task.State is DownloadState.Preparing);
        queue.Stop(task);
        await WaitUntilAsync(() => queue.ActiveCount == 0);
        // As if the user retried a cancelled download while updates of its first run still wait.
        var stale = ui.Take();
        Assert.NotEmpty(stale);
        task.State = DownloadState.Cancelled;
        queue.Retry(task);
        await WaitUntilAsync(() => _site.Requests.Count == 2);
        foreach (var update in stale) update();

        Assert.Equal(DownloadState.Queued, task.State);
        Assert.Equal(0, task.ProgressPercent);
        release.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);
        ui.RunAll();
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(_site.Original, File.ReadAllBytes(Assert.Single(Directory.GetFileSystemEntries(_output))));
    }

    [Fact]
    public async Task RemovingARunningDownloadCleansUpAfterItEnds()
    {
        await using var queue = CreateQueue(new UnusedExecutor(), new ImmediateUiDispatcher());
        _site.RunsUntilStopped(run => run.Save("original.part"));
        var task = queue.Enqueue(BunkrRequest(_output));
        await _site.Started.WaitAsync(Patience);

        queue.Remove(task);
        await WaitUntilAsync(() => queue.ActiveCount == 0);

        Assert.Equal(1, _site.Stopped);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task TheAppsContainerCreatesDownloadsAndInspectionsThatShareTheirTurns()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProcessRunnerService>(_site);
        services.AddSingleton<IGalleryDlMaintenanceService>(_galleryDl);
        services.AddSingleton<ISettingsService>(_settings);
        services.AddSingleton<IUiDispatcher>(new ImmediateUiDispatcher());
        services.AddSingleton<BunkrRequestGate>();
        services.AddSingleton<BunkrDownloadExecutor>();
        services.AddSingleton<BunkrInspectionService>();
        await using var provider = services.BuildServiceProvider();
        var release = _site.WaitsThenServes();
        _site.PrintsListing();

        var download = provider.GetRequiredService<BunkrDownloadExecutor>().ExecuteAsync(CreateTask(), CancellationToken.None);
        await _site.Started.WaitAsync(Patience);
        var inspection = provider.GetRequiredService<BunkrInspectionService>().InspectAsync(FilePage);
        await Task.Delay(50);
        Assert.Single(_site.Requests);
        release.SetResult();

        await Task.WhenAll(download, inspection).WaitAsync(Patience);
    }

    // Helpers

    private static DownloadRequest ChangeFile(DownloadRequest request, Func<BunkrOriginalFile, BunkrOriginalFile> change) =>
        request with { BunkrFile = change(request.BunkrFile!) };

    private static DownloadRequest ChangePage(DownloadRequest request, string page) =>
        ChangeFile(request, file => file with { Page = new Uri(page) }) with { Url = page };

    private DownloadTask CreateTask(Func<BunkrOriginalFile, BunkrOriginalFile>? change = null) =>
        new(ChangeFile(BunkrRequest(_output), change ?? (file => file)));

    private BunkrDownloadExecutor CreateExecutor(BunkrDownloadLimits? limits = null, IUiDispatcher? dispatcher = null, BunkrRequestGate? gate = null, BunkrStagingProbe? probe = null) =>
        new(_site, _galleryDl, _settings, dispatcher ?? new ImmediateUiDispatcher(), gate ?? _gate, limits ?? new BunkrDownloadLimits()) { StagingProbe = probe };

    private BunkrInspectionService CreateInspection() =>
        new(_site, _galleryDl, _settings, new BunkrInspectionLimits { MaximumAttempts = 1 }, _gate);

    private DownloadQueueService CreateQueue(IDownloadExecutor ytDlp, IUiDispatcher ui) =>
        new(new DownloadExecutorRouter(ytDlp, CreateExecutor(), ytDlp), _settings, ui);

    /// <summary>Runs a download that has to fail with a fixed text, save nothing, and never look like a success.</summary>
    private async Task<BunkrDownloadException> FailAsync(DownloadTask task, BunkrDownloadLimits? limits = null)
    {
        var failure = await Assert.ThrowsAsync<BunkrDownloadException>(() => CreateExecutor(limits).ExecuteAsync(task, CancellationToken.None).WaitAsync(Patience));

        Assert.NotEqual(DownloadState.Completed, task.State);
        Assert.Empty(task.OutputFilename);
        Assert.Null(task.ProcessId);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
        return failure;
    }

    private async Task FailsAfter(Func<FakeRun, int> run)
    {
        // The tool claims a success, so that only its exit code and what it left can tell.
        _site.Runs(async current =>
        {
            var exitCode = run(current);
            await current.ReportSavedAsync();
            return exitCode;
        });
        await FailAsync(CreateTask());
        Assert.Single(_site.Requests);
    }

    /// <summary>Every text that the list would show for the download, in order.</summary>
    private static List<string> RecordSummaries(DownloadTask task)
    {
        var shown = new List<string>();
        task.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(DownloadTask.StatusSummary)) shown.Add(task.StatusSummary); };
        return shown;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    /// <summary>A folder that a link can point to, with a file named like a finished transfer.</summary>
    private string CreateFolderElsewhere()
    {
        var elsewhere = Path.Combine(_root, "Elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "original"), "keep");
        return elsewhere;
    }

    private void MoveAway(string path) => Directory.Move(path, Path.Combine(_root, "Moved"));

    /// <summary>As long as the original, so that only its content gives it away.</summary>
    private byte[] Other() => new byte[_site.Original.Length];

    /// <summary>Runs a download that has to fail without a process, and then cleans up in one of the two ways.</summary>
    private async Task FailBeforeTheStartAsync(BunkrDownloadExecutor executor, DownloadTask task, Action? afterwards, bool discardAll)
    {
        var failure = await Assert.ThrowsAsync<BunkrDownloadException>(() => executor.ExecuteAsync(task, CancellationToken.None).WaitAsync(Patience));
        afterwards?.Invoke();
        if (discardAll) Assert.Empty(await executor.DiscardAllAsync());
        else await executor.DiscardAsync(task);

        Assert.Empty(_site.Requests);
        Assert.NotEqual(DownloadState.Completed, task.State);
        Assert.Empty(task.OutputFilename);
        Assert.DoesNotContain(_root, failure + task.LogText, StringComparison.OrdinalIgnoreCase);
    }

    private static BunkrOriginalFile WithoutUuid(BunkrOriginalFile file) => file with { Uuid = null, ProviderId = "1001" };

    private static string FilterOf(ProcessRequest request) => request.Arguments[request.Arguments.ToList().IndexOf("--filter") + 1];

    private const int ErrorDirectoryNotEmpty = 145;

    /// <summary>Makes an existing folder a link without replacing it, which mklink cannot do. Returns the error of Windows, or 0.</summary>
    internal static int TurnIntoJunction(string folder, string target)
    {
        const uint GenericWrite = 0x40000000, OpenExisting = 3, OpenTheLinkItself = 0x02200000, SetReparsePoint = 0x000900A4, MountPoint = 0xA0000003;
        var name = Encoding.Unicode.GetBytes(@"\??\" + target);
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write(MountPoint);
            writer.Write((ushort)(8 + name.Length + 4));
            writer.Write((ushort)0);
            // Where the name is, and an empty one for display after it.
            writer.Write((ushort)0);
            writer.Write((ushort)name.Length);
            writer.Write((ushort)(name.Length + 2));
            writer.Write((ushort)0);
            writer.Write(name);
            writer.Write(0);
        }

        using var handle = CreateFileW(folder, GenericWrite, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting, OpenTheLinkItself, IntPtr.Zero);
        if (handle.IsInvalid) return Marshal.GetLastPInvokeError();
        return DeviceIoControl(handle, SetReparsePoint, buffer.ToArray(), (uint)buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero) ? 0 : Marshal.GetLastPInvokeError();
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr securityAttributes, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    private static void CreateJunction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>One invented process of gallery-dl, working in the folder it was started in.</summary>
    private sealed record FakeRun(FakeSite Site, ProcessRequest Request, Func<string, bool, ValueTask> Print, CancellationToken Token)
    {
        public string PathOf(string name) => Path.Combine(Request.WorkingDirectory!, name);
        public ValueTask PrintErrorAsync(string line) => Print(line, true);
        public void Save(string name = "original") => File.WriteAllBytes(PathOf(name), Site.Original);

        /// <summary>Like the real tool, saves the page's file only if it passes the filter and is not there yet, and ends well either way.</summary>
        public async Task<int> ServeAsync()
        {
            var arguments = Request.Arguments.ToList();
            var name = arguments[arguments.IndexOf("-f") + 1];
            var passes = FilterOf(Request) is var filter && (filter == $"uuid.lower() == '{Site.PageUuid:D}'" || filter == $"id_url == '{Site.PageProviderId}'");
            if (!passes || File.Exists(PathOf(name))) return 0;
            Save(name);
            await ReportSavedAsync();
            return 0;
        }

        /// <summary>What the real tool prints on standard output for a file that it downloaded, and only then.</summary>
        public ValueTask ReportSavedAsync() => Print("rays-saved", false);
    }

    /// <summary>Plays the prepared runs, and after those serves the page. Like the real runner, reports a cancelled run instead of throwing.</summary>
    private sealed class FakeSite : IProcessRunnerService
    {
        private readonly ConcurrentQueue<Func<FakeRun, Task<int>>> _runs = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;
        private int _stopped;

        public byte[] Original { get; } = Enumerable.Range(0, 5000).Select(number => (byte)(number * 31)).ToArray();
        public Guid? PageUuid { get; set; } = Uuid(1);
        public string? PageProviderId { get; set; } = "1001";
        public ConcurrentQueue<ProcessRequest> Requests { get; } = new();
        public Task Started => _started.Task;
        public int Stopped => _stopped;
        public int MostAtOnce { get; private set; }

        public void Runs(Func<FakeRun, Task<int>> run) => _runs.Enqueue(run);

        public void RunsUntilStopped(Action<FakeRun>? first = null) => Runs(async run =>
        {
            first?.Invoke(run);
            await Task.Delay(Timeout.InfiniteTimeSpan, run.Token);
            return 0;
        });

        public void Prints(int exitCode, params string[] errors) => Runs(async run =>
        {
            foreach (var error in errors) await run.PrintErrorAsync(error);
            return exitCode;
        });

        public void PrintsListing() => Runs(async run =>
        {
            await run.Print(Listing(BunkrFixtures.File(1)), false);
            return 0;
        });

        public TaskCompletionSource WaitsThenServes()
        {
            var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Runs(async run =>
            {
                await allowed.Task.WaitAsync(run.Token);
                return await run.ServeAsync();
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
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
            try
            {
                var run = new FakeRun(this, request, (text, isError) => onOutput(new ProcessOutputLine(text, isError, default)), cancellationToken);
                var play = _runs.TryDequeue(out var prepared) ? prepared : current => current.ServeAsync();
                onStarted?.Invoke(1234);
                _started.TrySetResult();
                return new ProcessRunResult(await play(run), false);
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

    /// <summary>Holds every update until the test runs it, like a busy UI thread.</summary>
    private sealed class RecordingUi : IUiDispatcher
    {
        public ConcurrentQueue<Action> Pending { get; } = new();
        public void Enqueue(Action action) => Pending.Enqueue(action);

        public void RunUntil(Func<bool> condition)
        {
            while (!condition())
            {
                Assert.True(Pending.TryDequeue(out var action), "The expected update never came.");
                action();
            }
        }

        public void RunAll()
        {
            while (Pending.TryDequeue(out var action)) action();
        }

        public Action[] Take()
        {
            var taken = Pending.ToArray();
            Pending.Clear();
            return taken;
        }
    }

    private sealed class UnusedExecutor : IDownloadExecutor
    {
        public int Calls { get; private set; }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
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
