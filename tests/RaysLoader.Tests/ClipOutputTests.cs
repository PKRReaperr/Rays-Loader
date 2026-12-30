using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

/// <summary>
/// Runs clips through the real service and argument builder. Only the processes are
/// simulated: the fake yt-dlp and FFmpeg write real files where their arguments say.
/// </summary>
public sealed class ClipOutputTests : IDisposable
{
    private const string ClipName = "Example Video [abc123] [10-30]";
    private readonly string _root = Directory.CreateTempSubdirectory("RaysLoaderClips").FullName;
    private readonly string _output;
    private readonly FakeTools _tools;
    private readonly StubSettingsService _settings = new();
    private readonly StubToolMaintenanceService _maintenance = new();
    private readonly YtDlpService _service;
    private string _requestArguments = string.Empty;

    public ClipOutputTests()
    {
        _output = Path.Combine(_root, "output");
        Directory.CreateDirectory(_output);
        var toolDirectory = Path.Combine(_root, "tools");
        Directory.CreateDirectory(toolDirectory);
        var ytDlp = Path.Combine(toolDirectory, "yt-dlp.exe");
        var ffmpeg = Path.Combine(toolDirectory, "ffmpeg.exe");
        File.WriteAllText(ytDlp, string.Empty);
        File.WriteAllText(ffmpeg, string.Empty);
        _tools = new FakeTools(ffmpeg);
        _service = new YtDlpService(
            _tools,
            new YtDlpArgumentBuilder(),
            new ProgressParserService(),
            new StubToolLocator(new ToolPaths(ytDlp, ffmpeg, ffmpeg)),
            _maintenance,
            _settings,
            new ImmediateUiDispatcher());
    }

    public static TheoryData<ClipDownloadMethod> Methods => new()
    {
        ClipDownloadMethod.DownloadThenTrim,
        ClipDownloadMethod.PartialDownload,
        ClipDownloadMethod.FastPartialDownload,
    };

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task RepeatedClipsAreNumberedAndNeverReplaceAnEarlierClip(ClipDownloadMethod method)
    {
        var first = await RunClipAsync(method);
        var firstContent = File.ReadAllText(first.OutputFilename);
        var second = await RunClipAsync(method);
        var third = await RunClipAsync(method);

        Assert.Equal(Clip($"{ClipName}.mp4"), first.OutputFilename);
        Assert.Equal(Clip($"{ClipName} (1).mp4"), second.OutputFilename);
        Assert.Equal(Clip($"{ClipName} (2).mp4"), third.OutputFilename);
        Assert.Equal(firstContent, File.ReadAllText(first.OutputFilename));
        Assert.NotEqual(firstContent, File.ReadAllText(second.OutputFilename));
        AssertOutput($"{ClipName}.mp4", $"{ClipName} (1).mp4", $"{ClipName} (2).mp4");
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task TheLowestFreeNumberIsReused(ClipDownloadMethod method)
    {
        File.WriteAllText(Clip($"{ClipName}.mp4"), "mine");
        File.WriteAllText(Clip($"{ClipName} (2).mp4"), "mine too");

        var next = await RunClipAsync(method);
        var after = await RunClipAsync(method);

        Assert.Equal(Clip($"{ClipName} (1).mp4"), next.OutputFilename);
        Assert.Equal(Clip($"{ClipName} (3).mp4"), after.OutputFilename);
        Assert.Equal("mine", File.ReadAllText(Clip($"{ClipName}.mp4")));
        Assert.Equal("mine too", File.ReadAllText(Clip($"{ClipName} (2).mp4")));
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task IdenticalClipsRunningTogetherStayIsolated(ClipDownloadMethod method)
    {
        const int count = 4;
        _tools.HoldDownloadsUntil(count);

        var tasks = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => RunClipAsync(method)));

        Assert.Equal(count, tasks.Select(task => task.OutputFilename).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(count, tasks.Select(task => File.ReadAllText(task.OutputFilename)).Distinct().Count());
        AssertOutput($"{ClipName}.mp4", $"{ClipName} (1).mp4", $"{ClipName} (2).mp4", $"{ClipName} (3).mp4");
    }

    [Theory]
    [InlineData("Déjà vu 日本語 🎬")]
    [InlineData("Who： am I？ 100% [live] & 'you'")]
    [InlineData("v1.2.3 ... final.mp4 cut")]
    public async Task SpecialNamesKeepTheirTextAndExtension(string title)
    {
        _tools.Title = title;

        var first = await RunClipAsync();
        var second = await RunClipAsync();

        Assert.Equal(Clip($"{title} [abc123] [10-30].mp4"), first.OutputFilename);
        Assert.Equal(Clip($"{title} [abc123] [10-30] (1).mp4"), second.OutputFilename);
        Assert.True(File.Exists(first.OutputFilename));
        Assert.True(File.Exists(second.OutputFilename));
    }

    [Fact]
    public async Task ADifferentExtensionIsADifferentFile()
    {
        await RunClipAsync();
        _tools.Extension = "mkv";

        var other = await RunClipAsync();

        Assert.Equal(Clip($"{ClipName}.mkv"), other.OutputFilename);
    }

    [Fact]
    public async Task FailedTrimmingLeavesExistingClipsAlone()
    {
        var existing = await RunClipAsync();
        var content = File.ReadAllText(existing.OutputFilename);
        _tools.TrimExitCode = 1;

        await Assert.ThrowsAsync<YtDlpException>(() => RunClipAsync());

        Assert.Equal(content, File.ReadAllText(existing.OutputFilename));
        AssertOutput($"{ClipName}.mp4");
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task CancellingLeavesExistingClipsAndOtherDownloadsAlone(ClipDownloadMethod method)
    {
        var existing = await RunClipAsync(method);
        var content = File.ReadAllText(existing.OutputFilename);
        File.WriteAllText(Clip("Other [xyz] [10-30].mp4.part"), "someone else's partial");
        using var cancellation = new CancellationTokenSource();
        _tools.DownloadStarted = cancellation.Cancel;

        var cancelled = await RunClipAsync(method, cancellation.Token);

        Assert.Equal(DownloadState.Cancelled, cancelled.State);
        Assert.Equal(content, File.ReadAllText(existing.OutputFilename));
        AssertOutput($"{ClipName}.mp4", "Other [xyz] [10-30].mp4.part");
    }

    [Fact]
    public async Task CancellingDuringTheTrimLeavesNoClipBehind()
    {
        using var cancellation = new CancellationTokenSource();
        _tools.TrimStarted = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunClipAsync(ClipDownloadMethod.DownloadThenTrim, cancellation.Token));

        AssertOutput();
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task IntermediateFilesAreRemovedAfterSuccess(ClipDownloadMethod method)
    {
        await RunClipAsync(method);

        Assert.Equal(new[] { Clip($"{ClipName}.mp4") }, Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task PreservingKeepsTheFullSourceBesideEveryClip()
    {
        _settings.Current.PreserveTemporaryFiles = true;

        var first = await RunClipAsync();
        var firstSource = File.ReadAllText(Clip($"{ClipName}.full-source.mp4"));
        var second = await RunClipAsync();

        Assert.Equal(firstSource, File.ReadAllText(Clip($"{ClipName}.full-source.mp4")));
        Assert.NotEqual(firstSource, File.ReadAllText(Clip($"{ClipName} (1).full-source.mp4")));
        Assert.True(File.Exists(first.OutputFilename));
        Assert.True(File.Exists(second.OutputFilename));
        AssertOutput(
            $"{ClipName}.mp4", $"{ClipName}.full-source.mp4",
            $"{ClipName} (1).mp4", $"{ClipName} (1).full-source.mp4");
    }

    [Fact]
    public async Task AnEarlierPreservedSourceIsNeverReusedOrRemoved()
    {
        File.WriteAllText(Clip($"{ClipName}.full-source.mp4"), "kept from before");

        var clip = await RunClipAsync();

        Assert.Equal("kept from before", File.ReadAllText(Clip($"{ClipName}.full-source.mp4")));
        Assert.DoesNotContain("kept from before", File.ReadAllText(clip.OutputFilename));
        AssertOutput($"{ClipName}.mp4", $"{ClipName}.full-source.mp4");
    }

    [Fact]
    public async Task PreservingDoesNotKeepUnusablePartials()
    {
        _settings.Current.PreserveTemporaryFiles = true;
        _tools.LeavePartial = true;

        await RunClipAsync();

        AssertOutput($"{ClipName}.mp4", $"{ClipName}.full-source.mp4");
    }

    [Fact]
    public async Task SubtitlesAndThumbnailsFollowTheClipName()
    {
        _tools.Sidecars = ["en.vtt", "jpg"];

        await RunClipAsync();
        await RunClipAsync();

        AssertOutput(
            $"{ClipName}.mp4", $"{ClipName}.en.vtt", $"{ClipName}.jpg",
            $"{ClipName} (1).mp4", $"{ClipName} (1).en.vtt", $"{ClipName} (1).jpg");
    }

    [Fact]
    public async Task OrdinaryDownloadsKeepTheirNameAndFolder()
    {
        var task = new DownloadTask(Request() with { Trim = new TrimRange() });

        await _service.ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(Clip("Example Video [abc123].mp4"), task.OutputFilename);
        AssertOutput("Example Video [abc123].mp4");
    }

    [Fact]
    public async Task RetryContinuesTheSameFullSource()
    {
        using var cancellation = new CancellationTokenSource();
        _tools.DownloadStarted = cancellation.Cancel;
        var task = new DownloadTask(Request());
        await _service.ExecuteAsync(task, cancellation.Token);
        var workspace = Assert.Single(Directory.GetDirectories(_output));
        var partial = Assert.Single(Directory.GetFiles(workspace, "*.part"));
        _tools.DownloadStarted = () => Assert.True(File.Exists(partial));

        await _service.ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(new[] { Clip($"{ClipName}.mp4") }, Directory.GetFileSystemEntries(_output));
    }

    [Theory]
    [InlineData(ClipDownloadMethod.PartialDownload)]
    [InlineData(ClipDownloadMethod.FastPartialDownload)]
    public async Task AStoppedPartialClipLeavesNothingBehind(ClipDownloadMethod method)
    {
        using var cancellation = new CancellationTokenSource();
        _tools.DownloadStarted = cancellation.Cancel;

        await RunClipAsync(method, cancellation.Token);

        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task DiscardingAStoppedClipDeletesOnlyItsOwnFiles()
    {
        using var first = new CancellationTokenSource();
        _tools.DownloadStarted = first.Cancel;
        var kept = await RunClipAsync(ClipDownloadMethod.DownloadThenTrim, first.Token);
        using var second = new CancellationTokenSource();
        _tools.DownloadStarted = second.Cancel;
        var discarded = await RunClipAsync(ClipDownloadMethod.DownloadThenTrim, second.Token);
        Assert.Equal(2, Directory.GetDirectories(_output).Length);
        File.WriteAllText(Clip("unrelated.mp4.part"), "not ours");

        await _service.DiscardAsync(discarded);

        Assert.Single(Directory.GetDirectories(_output));
        await _service.DiscardAsync(kept);
        Assert.Equal(new[] { Clip("unrelated.mp4.part") }, Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public void LongNamesMakeRoomForTheNumber()
    {
        var name = new string('a', 246) + "🎬xyz.mp4";
        Assert.Equal(255, name.Length);

        var numbered = ClipWorkspace.NumberedName(name, 12);

        Assert.True(numbered.Length <= 255);
        Assert.EndsWith(" (12).mp4", numbered);
        Assert.False(char.IsSurrogate(numbered[^10]));
        Assert.Equal(name, ClipWorkspace.NumberedName(name, 0));
    }

    [Fact]
    public async Task LongTitlesCanStillBeRepeated()
    {
        _tools.Title = new string('t', 200);

        await RunClipAsync();
        var second = await RunClipAsync();

        Assert.EndsWith("[abc123] [10-30] (1).mp4", second.OutputFilename);
        Assert.True(File.Exists(second.OutputFilename));
    }

    [Fact]
    public async Task AFolderWithTheClipNameIsSkipped()
    {
        Directory.CreateDirectory(Clip($"{ClipName}.mp4"));

        var clip = await RunClipAsync();

        Assert.Equal(Clip($"{ClipName} (1).mp4"), clip.OutputFilename);
    }

    [Fact]
    public async Task AClipSentElsewhereByAdvancedArgumentsStaysThereAndKeepsItsSource()
    {
        _requestArguments = $"-P {Quote(Elsewhere)}";
        _settings.Current.PreserveTemporaryFiles = true;

        var first = await RunClipAsync();
        var second = await RunClipAsync();

        Assert.Equal(Path.Combine(Elsewhere, $"{ClipName}.mp4"), first.OutputFilename);
        Assert.Equal(Path.Combine(Elsewhere, $"{ClipName} (1).mp4"), second.OutputFilename);
        Assert.True(File.Exists(Path.Combine(Elsewhere, $"{ClipName}.full-source.mp4")));
        Assert.True(File.Exists(Path.Combine(Elsewhere, $"{ClipName} (1).full-source.mp4")));
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    /// <summary>A run that a retry replaced must not be able to change the task, so nothing may bypass its updates.</summary>
    [Theory]
    [MemberData(nameof(Methods))]
    public async Task EveryUpdateGoesThroughTheRunThatMadeIt(ClipDownloadMethod method)
    {
        var updates = new RecordingUi();
        var task = new DownloadTask(Request(method));

        await _service.ExecuteAsync(task, updates, CancellationToken.None);

        Assert.Equal(DownloadState.Queued, task.State);
        Assert.Equal("Queued", task.StatusText);
        Assert.Empty(task.OutputFilename);
        updates.RunAll();
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(Clip($"{ClipName}.mp4"), task.OutputFilename);
    }

    /// <summary>From the independent review.</summary>
    [Theory]
    [InlineData(ClipDownloadMethod.PartialDownload)]
    [InlineData(ClipDownloadMethod.FastPartialDownload)]
    public async Task AuditRedirectedCopy(ClipDownloadMethod method)
    {
        _requestArguments = $"-P {Quote(Elsewhere)}";

        var first = await RunClipAsync(method);
        var firstContent = File.ReadAllText(first.OutputFilename);
        var second = await RunClipAsync(method);

        Assert.Equal(Path.Combine(Elsewhere, $"{ClipName}.mp4"), first.OutputFilename);
        Assert.Equal($"{ClipName} (1).mp4", Path.GetFileName(second.OutputFilename));
        Assert.Equal(Elsewhere, Path.GetDirectoryName(second.OutputFilename));
        Assert.Equal(firstContent, File.ReadAllText(first.OutputFilename));
        Assert.NotEqual(firstContent, File.ReadAllText(second.OutputFilename));
    }

    public static TheoryData<ClipDownloadMethod, string, bool> Redirects()
    {
        var data = new TheoryData<ClipDownloadMethod, string, bool>();
        foreach (var method in Enum.GetValues<ClipDownloadMethod>())
        {
            foreach (var form in new[] { "-P {0}", "-P{0}", "--paths {0}", "--paths={0}", "--path home:{0}", "-kP {0}", "-P C:\\Unused -P {0}" }) data.Add(method, form, false);
            data.Add(method, "-P {0}", true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Redirects))]
    public async Task RepeatedClipsAreNumberedInARedirectedFolder(ClipDownloadMethod method, string form, bool fromSettings)
    {
        var arguments = string.Format(System.Globalization.CultureInfo.InvariantCulture, form, Quote(Elsewhere));
        if (fromSettings) _settings.Current.AdditionalArguments = arguments;
        else _requestArguments = arguments;
        Directory.CreateDirectory(Elsewhere);
        var existing = Path.Combine(Elsewhere, $"{ClipName}.mp4");
        File.WriteAllText(existing, "mine");
        // Neither a leftover of another download nor a similar folder belongs to this clip.
        File.WriteAllText(existing + ".part", "someone else's partial");
        Directory.CreateDirectory(Path.Combine(Elsewhere, ".rays-clip-mine"));

        var first = await RunClipAsync(method);
        var second = await RunClipAsync(method);

        Assert.Equal(Path.Combine(Elsewhere, $"{ClipName} (1).mp4"), first.OutputFilename);
        Assert.Equal(Path.Combine(Elsewhere, $"{ClipName} (2).mp4"), second.OutputFilename);
        Assert.NotEqual(File.ReadAllText(first.OutputFilename), File.ReadAllText(second.OutputFilename));
        Assert.Equal("mine", File.ReadAllText(existing));
        AssertFiles(Elsewhere, $"{ClipName}.mp4", $"{ClipName}.mp4.part", $"{ClipName} (1).mp4", $"{ClipName} (2).mp4");
        Assert.Equal(new[] { Path.Combine(Elsewhere, ".rays-clip-mine") }, Directory.GetDirectories(Elsewhere));
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task RedirectedClipsRunningTogetherStayIsolated(ClipDownloadMethod method)
    {
        const int count = 4;
        _requestArguments = $"-P {Quote(Elsewhere)} -P temp:{Quote(Path.Combine(_root, "shared temp"))}";
        _tools.HoldDownloadsUntil(count);

        var tasks = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => RunClipAsync(method)));

        Assert.Equal(count, tasks.Select(task => File.ReadAllText(task.OutputFilename)).Distinct().Count());
        AssertFiles(Elsewhere, $"{ClipName}.mp4", $"{ClipName} (1).mp4", $"{ClipName} (2).mp4", $"{ClipName} (3).mp4");
        Assert.Empty(Directory.GetDirectories(Elsewhere));
    }

    [Theory]
    // Folders that are the same for every file, fields as folders, and a relative step up.
    [InlineData("{0}\\Cuts\\%(id)s\\%(title)s.%(ext)s", "Cuts\\abc123\\Example Video{1}.mp4")]
    [InlineData("{0}/%(title)s.%(ext)s", "Example Video{1}.mp4")]
    [InlineData("Cuts/%(id)s/%(title)s.%(ext)s", "..\\output\\Cuts\\abc123\\Example Video{1}.mp4")]
    [InlineData("..\\else where\\%(title)s.%(ext)s", "Example Video{1}.mp4")]
    [InlineData("fixed.mp4", "..\\output\\fixed{1}.mp4")]
    public async Task ACustomNameAndFolderAreKeptAndNumbered(string template, string expected)
    {
        _requestArguments = "-o " + Quote(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, Elsewhere));

        var first = await RunClipAsync(ClipDownloadMethod.PartialDownload);
        var second = await RunClipAsync(ClipDownloadMethod.PartialDownload);

        Assert.Equal(Expected(string.Empty), first.OutputFilename);
        Assert.Equal(Expected(" (1)"), second.OutputFilename);
        Assert.NotEqual(File.ReadAllText(first.OutputFilename), File.ReadAllText(second.OutputFilename));
        Assert.Empty(Directory.GetDirectories(_root, ".rays-*", SearchOption.AllDirectories));

        string Expected(string number) => Path.GetFullPath(Path.Combine(Elsewhere, string.Format(System.Globalization.CultureInfo.InvariantCulture, expected, null, number)));
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task SidecarsWithTheirOwnFolderAreNumberedToo(ClipDownloadMethod method)
    {
        var thumbnails = Path.Combine(_root, "thumbnails");
        _requestArguments = $"-P {Quote(Elsewhere)} -P subtitle:subs -P thumbnail:{Quote(thumbnails)}";
        _tools.Sidecars = ["en.vtt", "jpg"];

        await RunClipAsync(method);
        var subtitle = Path.Combine(Elsewhere, "subs", $"{ClipName}.en.vtt");
        var content = File.ReadAllText(subtitle);
        await RunClipAsync(method);

        AssertFiles(Elsewhere, $"{ClipName}.mp4", $"{ClipName} (1).mp4");
        AssertFiles(Path.Combine(Elsewhere, "subs"), $"{ClipName}.en.vtt", $"{ClipName} (1).en.vtt");
        AssertFiles(thumbnails, $"{ClipName}.jpg", $"{ClipName} (1).jpg");
        Assert.Equal(content, File.ReadAllText(subtitle));
        Assert.Equal(new[] { Path.Combine(Elsewhere, "subs") }, Directory.GetDirectories(Elsewhere));
    }

    [Theory]
    [InlineData("-o -")]
    [InlineData("-o \"\"")]
    [InlineData("-o %(id)s/../../%(title)s.%(ext)s")]
    [InlineData("-o D:%(title)s.%(ext)s")]
    [InlineData("-o subtitle:%(id)s/../../x.%(ext)s")]
    [InlineData("--no-mtime -P")]
    public async Task AnOutputThatCannotBeKeptSafeIsRejectedBeforeAnythingStarts(string arguments)
    {
        _requestArguments = arguments;

        var error = await Assert.ThrowsAsync<FormatException>(() => RunClipAsync(ClipDownloadMethod.PartialDownload));

        Assert.Contains("advanced argument", error.Message);
        Assert.Equal(0, _tools.Runs);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    /// <summary>yt-dlp naming a file does not make it this download's file.</summary>
    [Theory]
    [MemberData(nameof(Methods))]
    public async Task AReportedFileOutsideTheClipFolderIsNeverUsed(ClipDownloadMethod method)
    {
        var mine = Path.Combine(_root, "my video.mp4");
        File.WriteAllText(mine, "mine");
        _tools.ReportedFile = mine;

        var error = await Assert.ThrowsAsync<YtDlpException>(() => RunClipAsync(method));

        Assert.Contains("outside", error.Message);
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.Empty(Directory.GetFiles(_output));
    }

    [Theory]
    [InlineData(ClipDownloadMethod.PartialDownload)]
    [InlineData(ClipDownloadMethod.FastPartialDownload)]
    public async Task AClipWithoutAFileIsNotReportedAsCompleted(ClipDownloadMethod method)
    {
        _tools.SavesNothing = true;

        await Assert.ThrowsAsync<YtDlpException>(() => RunClipAsync(method));
    }

    [Fact]
    public async Task ARedirectedFullQualityClipKeepsItsSourceOnlyWhenAsked()
    {
        _requestArguments = $"-P {Quote(Elsewhere)}";
        Directory.CreateDirectory(Elsewhere);
        var kept = Path.Combine(Elsewhere, $"{ClipName}.full-source.mp4");
        File.WriteAllText(kept, "kept from before");
        await RunClipAsync();
        AssertFiles(Elsewhere, $"{ClipName}.mp4", $"{ClipName}.full-source.mp4");

        _settings.Current.PreserveTemporaryFiles = true;
        await RunClipAsync();

        AssertFiles(Elsewhere, $"{ClipName}.mp4", $"{ClipName}.full-source.mp4", $"{ClipName} (1).mp4", $"{ClipName} (1).full-source.mp4");
        Assert.Equal("kept from before", File.ReadAllText(kept));
    }

    [Fact]
    public async Task OrdinaryDownloadsStillFollowTheAdvancedArgumentsAsGiven()
    {
        _requestArguments = $"-P {Quote(Elsewhere)} -o %(id)s.%(ext)s";
        var task = new DownloadTask(Request() with { Trim = new TrimRange() });

        await _service.ExecuteAsync(task, CancellationToken.None);

        Assert.Equal(Path.Combine(Elsewhere, "abc123.mp4"), task.OutputFilename);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    /// <summary>From the independent review: closing the app must not leave a stopped clip's files behind.</summary>
    [Fact]
    public async Task AuditStoppedClipOnShutdown()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tools.DownloadStarted = () => { started.TrySetResult(); release.Task.Wait(TimeSpan.FromSeconds(5)); };
        await using (var queue = new DownloadQueueService(_service, _settings, new ImmediateUiDispatcher()))
        {
            var task = queue.Enqueue(Request());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var stopped = queue.StopAllAsync();
            release.TrySetResult();
            await stopped.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(DownloadState.Cancelled, task.State);
        }

        Assert.Empty(Directory.GetDirectories(_output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownWaitsForTheRunningProcessBeforeItDeletesTheClipFolder(bool whileTrimming)
    {
        _tools.RunsUntilCancelled = true;
        _tools.HoldsTrimInstead = whileTrimming;
        var queue = CreateQueue();
        queue.Enqueue(Request());
        await _tools.Running.Task.WaitAsync(Timeout);
        var workspace = Assert.Single(Directory.GetDirectories(_output));

        var closing = queue.DisposeAsync().AsTask();
        await _tools.Cancelled.Task.WaitAsync(Timeout);
        Assert.False(closing.IsCompleted);
        Assert.True(Directory.Exists(workspace));
        _tools.ProcessMayEnd.SetResult();
        await closing.WaitAsync(Timeout);

        Assert.True(_tools.ProcessEnded);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task ShutdownDeletesTheFilesOfAFailedClip()
    {
        _tools.TrimExitCode = 1;
        await using (var queue = CreateQueue())
        {
            var task = queue.Enqueue(Request());
            await WaitUntilAsync(() => queue.UnfinishedCount == 0);
            Assert.Equal(DownloadState.Failed, task.State);
            // Kept while the app is open, so that a retry does not download the source again.
            Assert.Single(Directory.GetDirectories(_output));
        }

        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    /// <summary>The user asked to keep full sources, and this one is complete: only its trim failed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompleteSourceSurvivesWhenTemporaryFilesArePreserved(bool removed)
    {
        _settings.Current.PreserveTemporaryFiles = true;
        _tools.TrimExitCode = 1;
        _tools.LeavePartial = true;
        await using (var queue = CreateQueue())
        {
            var task = queue.Enqueue(Request());
            await WaitUntilAsync(() => queue.UnfinishedCount == 0);
            if (removed) queue.Remove(task);
        }

        AssertOutput($"{ClipName}.full-source.mp4");
        Assert.Equal("media 1", File.ReadAllText(Clip($"{ClipName}.full-source.mp4")));
        Assert.Empty(Directory.GetDirectories(_output));
    }

    [Fact]
    public async Task ShutdownDeletesOnlyFoldersThatBelongToItsClips()
    {
        var similar = Directory.CreateDirectory(Clip(".rays-clip-0a1b2c3d")).FullName;
        File.WriteAllText(Path.Combine(similar, "mine.mp4"), "mine");
        File.WriteAllText(Clip("holiday.mp4"), "mine");
        _settings.Current.PreserveTemporaryFiles = true;
        await using (var queue = CreateQueue())
        {
            var finished = queue.Enqueue(Request());
            await WaitUntilAsync(() => finished.State is DownloadState.Completed);
            await StopClipsAsync(queue, 3);
            Assert.Equal(4, Directory.GetDirectories(_output).Length);
        }

        Assert.Equal(new[] { similar }, Directory.GetDirectories(_output));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(similar, "mine.mp4")));
        AssertOutput("holiday.mp4", $"{ClipName}.mp4", $"{ClipName}.full-source.mp4");
    }

    [Fact]
    public async Task AStoppedClipContinuesInTheSameSessionAndLeavesNothingBehind()
    {
        await using var queue = CreateQueue();
        var task = Assert.Single(await StopClipsAsync(queue, 1));
        var partial = Assert.Single(Directory.GetFiles(Assert.Single(Directory.GetDirectories(_output)), "*.part"));
        var continued = false;
        _tools.DownloadStarted = () => continued = File.Exists(partial);

        queue.Retry(task);
        await WaitUntilAsync(() => task.State is DownloadState.Completed);

        Assert.True(continued);
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(new[] { Clip($"{ClipName}.mp4") }, Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task RemovingAStoppedClipDeletesItsFolderAndKeepsTheOthers()
    {
        await using var queue = CreateQueue();
        var tasks = await StopClipsAsync(queue, 2);

        queue.Remove(tasks[0]);
        await WaitUntilAsync(() => Directory.GetDirectories(_output).Length == 1);

        queue.ClearCompleted();
        await WaitUntilAsync(() => Directory.GetDirectories(_output).Length == 0);
    }

    [Fact]
    public async Task AFileInUseIsReportedAndDoesNotKeepOtherClipsOrTheAppFromClosing()
    {
        await using var queue = CreateQueue();
        await StopClipsAsync(queue, 3);
        var folders = Directory.GetDirectories(_output);
        var inUse = Assert.Single(Directory.GetFiles(folders[1]));

        using (new FileStream(inUse, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var left = await queue.ShutDownAsync().WaitAsync(Timeout);
            Assert.Equal(new[] { folders[1] }, left);
            Assert.Equal(new[] { folders[1] }, Directory.GetDirectories(_output));
        }

        // Closing again is the same shutdown, not a second one.
        Assert.Same(await queue.ShutDownAsync(), await queue.ShutDownAsync());
    }

    [Fact]
    public async Task AFolderThatCouldNotBeDeletedOnRemovalIsDeletedAtShutdown()
    {
        await using var queue = CreateQueue();
        var task = Assert.Single(await StopClipsAsync(queue, 1));
        var folder = Assert.Single(Directory.GetDirectories(_output));

        using (new FileStream(Assert.Single(Directory.GetFiles(folder)), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            queue.Remove(task);
            await WaitUntilAsync(() => task.LogText.Contains("still in use"));
        }

        Assert.Empty(await queue.ShutDownAsync().WaitAsync(Timeout));
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task AnInstallationDeletesRetryFilesOnlyWhileNothingCanStart()
    {
        await using var queue = CreateQueue();
        var task = Assert.Single(await StopClipsAsync(queue, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.DiscardRetryFilesAsync());
        Assert.Single(Directory.GetDirectories(_output));

        Assert.True(queue.TryHoldForInstall());
        Assert.Empty(await queue.DiscardRetryFilesAsync());
        Assert.Empty(Directory.GetFileSystemEntries(_output));

        // The installer did not start after all: the clip starts over and still works.
        queue.ReleaseHold();
        queue.Retry(task);
        await WaitUntilAsync(() => task.State is DownloadState.Completed);
        AssertOutput($"{ClipName}.mp4");
    }

    /// <summary>From the second independent review: a source can have any name, including the one the trim used to write to.</summary>
    [Fact]
    public async Task Pass2PreserveCustomSource()
    {
        _settings.Current.PreserveTemporaryFiles = true;
        _requestArguments = "-o trimming.%(ext)s";

        var clip = await RunClipAsync();

        AssertOutput("trimming.mp4", "trimming.clip.mp4");
        Assert.Equal("media 1", File.ReadAllText(Clip("trimming.mp4")));
        Assert.Equal("trimmed media 1", File.ReadAllText(Clip("trimming.clip.mp4")));
        Assert.Equal(Clip("trimming.clip.mp4"), clip.OutputFilename);
    }

    [Theory]
    [CombinatorialNames]
    public async Task ASourceIsNeverTrimmedIntoItself(string name, string extension, bool preserve)
    {
        _settings.Current.PreserveTemporaryFiles = preserve;
        _settings.Current.AdditionalArguments = $"-o {name}.%(ext)s";
        _tools.Extension = extension;

        var first = await RunClipAsync();
        var second = await RunClipAsync();

        Assert.Equal(Clip($"{name}.clip.{extension}"), first.OutputFilename);
        Assert.Equal(Clip($"{name}.clip (1).{extension}"), second.OutputFilename);
        Assert.Equal("trimmed media 1", File.ReadAllText(first.OutputFilename));
        Assert.Equal("trimmed media 2", File.ReadAllText(second.OutputFilename));
        string[] clips = [$"{name}.clip.{extension}", $"{name}.clip (1).{extension}"];
        AssertOutput(preserve ? [.. clips, $"{name}.{extension}", $"{name} (1).{extension}"] : clips);
        if (preserve)
        {
            Assert.Equal("media 1", File.ReadAllText(Clip($"{name}.{extension}")));
            Assert.Equal("media 2", File.ReadAllText(Clip($"{name} (1).{extension}")));
        }
        Assert.All(_tools.Trims, trim =>
        {
            Assert.NotEqual(trim.Input, trim.Output, StringComparer.OrdinalIgnoreCase);
            // Inside the clip's own folder, with the extension FFmpeg picks the container from.
            Assert.Equal(Path.GetDirectoryName(trim.Input), Path.GetDirectoryName(trim.Output));
            Assert.Equal("." + extension, Path.GetExtension(trim.Output));
        });
        Assert.Empty(Directory.GetDirectories(_output));
    }

    private sealed class CombinatorialNamesAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from extension in new[] { "mp4", "webm", "mkv", "m4a", "mp3", "opus" }
            from name in extension == "mp4" ? new[] { "trimming", "TRIMMING", "Trimming", "looks.temp" } : ["trimming"]
            from preserve in new[] { false, true }
            select new object[] { name, extension, preserve };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ASourceWithACustomNameSurvivesAnUnfinishedTrim(bool cancelled, bool preserve)
    {
        _settings.Current.PreserveTemporaryFiles = preserve;
        _requestArguments = "-o trimming.%(ext)s";
        await using var queue = CreateQueue();
        DownloadTask? task = null;
        if (cancelled) _tools.TrimStarted = () => queue.StopAll();
        else _tools.TrimExitCode = 1;
        task = queue.Enqueue(Request());
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(cancelled ? DownloadState.Cancelled : DownloadState.Failed, task.State);
        // Only the source is left for a retry, not the half-finished clip.
        Assert.Equal("trimming.mp4", Path.GetFileName(Assert.Single(Directory.GetFiles(Assert.Single(Directory.GetDirectories(_output))))));

        _tools.TrimStarted = null;
        _tools.TrimExitCode = 0;
        queue.Retry(task);
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal("trimmed media 1", File.ReadAllText(Clip("trimming.clip.mp4")));
        AssertOutput(preserve ? ["trimming.mp4", "trimming.clip.mp4"] : ["trimming.clip.mp4"]);
        Assert.Equal(2, _tools.Trims.Select(trim => trim.Output).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Empty(Directory.GetDirectories(_output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnfinishedTrimWithACustomNameLeavesOnlyAPreservedSourceAtShutdown(bool preserve)
    {
        _settings.Current.PreserveTemporaryFiles = preserve;
        _requestArguments = "-o trimming.%(ext)s";
        _tools.TrimExitCode = 1;
        await using (var queue = CreateQueue())
        {
            queue.Enqueue(Request());
            await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        }

        AssertOutput(preserve ? ["trimming.mp4"] : []);
        if (preserve) Assert.Equal("media 1", File.ReadAllText(Clip("trimming.mp4")));
        Assert.Empty(Directory.GetDirectories(_output));
    }

    [Fact]
    public async Task ClipsWithTheSameCustomNameRunningTogetherStayIsolated()
    {
        const int count = 4;
        _settings.Current.PreserveTemporaryFiles = true;
        _requestArguments = "-o trimming.%(ext)s";
        File.WriteAllText(Clip("trimming.clip.mp4"), "mine");
        _tools.HoldDownloadsUntil(count);

        var tasks = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => RunClipAsync()));

        Assert.Equal("mine", File.ReadAllText(Clip("trimming.clip.mp4")));
        Assert.Equal(
            Enumerable.Range(1, count).Select(number => $"trimmed media {number}"),
            tasks.Select(task => File.ReadAllText(task.OutputFilename)).Order());
        AssertOutput(
            "trimming.clip.mp4", "trimming.clip (1).mp4", "trimming.clip (2).mp4", "trimming.clip (3).mp4", "trimming.clip (4).mp4",
            "trimming.mp4", "trimming (1).mp4", "trimming (2).mp4", "trimming (3).mp4");
    }

    /// <summary>A virus scanner can hold a half-finished clip for longer than the app tries to delete it.</summary>
    [Fact]
    public async Task AHalfFinishedClipThatCouldNotBeDeletedIsNotPublishedByARetry()
    {
        FileStream? scanner = null;
        await using var queue = CreateQueue();
        _tools.TrimExitCode = 1;
        _tools.TrimStarted = () => scanner = new FileStream(_tools.Trims.Last().Output, FileMode.Open, FileAccess.Read, FileShare.None);
        var task = queue.Enqueue(Request());
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        scanner!.Dispose();
        Assert.True(File.Exists(_tools.Trims.Last().Output));

        _tools.TrimStarted = null;
        _tools.TrimExitCode = 0;
        queue.Retry(task);
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);

        AssertOutput($"{ClipName}.mp4");
        Assert.Empty(Directory.GetDirectories(_output));
    }

    /// <summary>From the second independent review: a retry must not publish what an earlier attempt left.</summary>
    [Fact]
    public async Task Pass2ChangedTemplate()
    {
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, "-o first.%(ext)s");

        await RetryAsync(queue, task, "-o second.%(ext)s");

        AssertOutput("second.clip.mp4");
        Assert.Equal("trimmed media 2", File.ReadAllText(Clip("second.clip.mp4")));
        Assert.Equal(Clip("second.clip.mp4"), task.OutputFilename);
        Assert.Empty(Directory.GetDirectories(_output));
    }

    [Theory]
    [InlineData("-o first.%(ext)s", "", ClipName + ".mp4")]
    [InlineData("", "-o second.%(ext)s", "second.clip.mp4")]
    [InlineData("", "-o %(id)s/second.%(ext)s", "abc123/second.clip.mp4")]
    [InlineData("-o one/first.%(ext)s", "-o two/first.%(ext)s", "two/first.clip.mp4")]
    [InlineData("-P one", "-P two", null)]
    [InlineData("-o First.%(ext)s", "-o first.%(ext)s", "first.clip.mp4")]
    // yt-dlp would continue a file of the old format when the new one has the same name.
    [InlineData("-f 18", "-f 22", ClipName + ".mp4")]
    [InlineData("", "--remux-video mkv", ClipName + ".mp4")]
    public async Task ARetryWithADifferentOutputStartsOverAndPublishesOnlyItsOwnClip(string before, string after, string? expected)
    {
        // Relative -P folders depend on the current directory, so those cases use full ones.
        before = before.Replace("-P one", $"-P {Quote(Path.Combine(_root, "one"))}");
        after = after.Replace("-P two", $"-P {Quote(Path.Combine(_root, "two"))}");
        var clip = expected is null ? Path.Combine(_root, "two", $"{ClipName}.mp4") : Path.GetFullPath(Clip(expected));
        File.WriteAllText(Clip("holiday.mp4"), "mine");
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, before);

        await RetryAsync(queue, task, after);

        Assert.Equal(clip, task.OutputFilename);
        Assert.Equal("trimmed media 2", File.ReadAllText(clip));
        Assert.Equal("mine", File.ReadAllText(Clip("holiday.mp4")));
        AssertMedia(clip, Clip("holiday.mp4"));
    }

    [Fact]
    public async Task RepeatedFailuresWithDifferentNamesLeaveOneClip()
    {
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, "-o one.%(ext)s");
        foreach (var name in new[] { "two", "three", "one" })
        {
            _tools.TrimExitCode = 1;
            await RetryAsync(queue, task, $"-o {name}.%(ext)s", DownloadState.Failed);
            // The folder of the attempt before it is gone.
            Assert.Single(Directory.GetDirectories(_output));
        }

        _tools.TrimExitCode = 0;
        await RetryAsync(queue, task, "-o four.%(ext)s");

        AssertMedia(Clip("four.clip.mp4"));
        Assert.Equal("trimmed media 5", File.ReadAllText(Clip("four.clip.mp4")));
    }

    [Theory]
    [InlineData("-o same.%(ext)s", "-o same.%(ext)s")]
    [InlineData("-o unused.%(ext)s -o same.%(ext)s", "--output=same.%(ext)s")]
    // How fast and how persistently yt-dlp downloads does not change what it downloads.
    [InlineData("-o same.%(ext)s", "-o same.%(ext)s --retries 50 -R 20 --limit-rate=1M --socket-timeout 60 -N 4")]
    [InlineData("-o same.%(ext)s", "-o same.%(ext)s --proxy=")]
    public async Task ARetryWithTheSameOutputContinuesWithTheSameSource(string before, string after)
    {
        _tools.Sidecars = ["en.vtt"];
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, before);

        _settings.Current.RateLimit = "2M";
        _settings.Current.ConcurrentFragments = 3;
        _settings.Current.VerboseLogging = true;
        await RetryAsync(queue, task, after);

        // The first download, not a second one.
        Assert.Equal("trimmed media 1", File.ReadAllText(Clip("same.clip.mp4")));
        AssertMedia(Clip("same.clip.mp4"), Clip("same.en.vtt"));
    }

    [Fact]
    public async Task SidecarsOfAnEarlierAttemptAreNotAttachedToAChangedOne()
    {
        _tools.Sidecars = ["en.vtt", "jpg"];
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, "--write-subs -P subtitle:subs");
        _tools.Sidecars = ["jpg"];

        await RetryAsync(queue, task, string.Empty);

        AssertMedia(Clip($"{ClipName}.mp4"), Clip($"{ClipName}.jpg"));
        Assert.Equal("sidecar 5", File.ReadAllText(Clip($"{ClipName}.jpg")));
    }

    [Fact]
    public async Task SidecarsMoveToTheFolderOfTheAttemptThatSucceeds()
    {
        _tools.Sidecars = ["en.vtt", "jpg"];
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, "-P subtitle:old");

        await RetryAsync(queue, task, "-P subtitle:new -P thumbnail:art");

        AssertMedia(Clip($"{ClipName}.mp4"), Clip($"new\\{ClipName}.en.vtt"), Clip($"art\\{ClipName}.jpg"));
    }

    /// <summary>Whether complete sources are kept follows the setting at the time of the latest attempt.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangingWhetherSourcesAreKeptAppliesToEveryAttempt(bool before, bool after)
    {
        _tools.KeepsStreams = true;
        await using var queue = CreateQueue();
        _settings.Current.PreserveTemporaryFiles = before;
        var changedName = await FailTrimAsync(queue, "-o first.%(ext)s");
        var sameName = await FailTrimAsync(queue, "-o same.%(ext)s");
        _settings.Current.PreserveTemporaryFiles = after;

        await RetryAsync(queue, changedName, "-o second.%(ext)s");
        await RetryAsync(queue, sameName, "-o same.%(ext)s");

        Assert.Equal("trimmed media 3", File.ReadAllText(Clip("second.clip.mp4")));
        Assert.Equal("trimmed media 2", File.ReadAllText(Clip("same.clip.mp4")));
        var expected = new List<string> { Clip("second.clip.mp4"), Clip("same.clip.mp4") };
        if (after)
        {
            expected.AddRange([Clip("first.mp4"), Clip("second.mp4"), Clip("second.f137.mp4"), Clip("same.mp4")]);
            // The separate streams were only downloaded while the setting was on.
            if (before) expected.Add(Clip("same.f137.mp4"));
            Assert.Equal("media 1", File.ReadAllText(Clip("first.mp4")));
            Assert.Equal("media 3", File.ReadAllText(Clip("second.mp4")));
            Assert.Equal("media 2", File.ReadAllText(Clip("same.mp4")));
        }
        AssertMedia([.. expected]);
    }

    [Fact]
    public async Task StreamsFromBeforeTheSettingWasTurnedOffStayUnpublishedAfterMoreFailures()
    {
        _tools.KeepsStreams = true;
        _tools.Sidecars = ["en.vtt"];
        await using var queue = CreateQueue();
        _settings.Current.PreserveTemporaryFiles = true;
        var task = await FailTrimAsync(queue, string.Empty);
        _settings.Current.PreserveTemporaryFiles = false;
        _tools.TrimExitCode = 1;
        await RetryAsync(queue, task, string.Empty, DownloadState.Failed);
        await RetryAsync(queue, task, string.Empty, DownloadState.Failed);

        _tools.TrimExitCode = 0;
        await RetryAsync(queue, task, string.Empty);

        // The subtitles were asked for either way, and yt-dlp does not write them again.
        AssertMedia(Clip($"{ClipName}.mp4"), Clip($"{ClipName}.en.vtt"));
        Assert.Equal("trimmed media 1", File.ReadAllText(task.OutputFilename));
    }

    /// <summary>The same template can give another name later: %(epoch)s always does, and a site can change a title.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANameThatChangesBetweenAttemptsLeavesNothingObsolete(bool preserve)
    {
        _settings.Current.PreserveTemporaryFiles = preserve;
        _tools.KeepsStreams = true;
        _tools.Sidecars = ["en.vtt"];
        await using var queue = CreateQueue();
        _tools.Title = "Old";
        var task = await FailTrimAsync(queue, "-o %(title)s.%(ext)s");
        _tools.Title = "New";

        await RetryAsync(queue, task, "-o %(title)s.%(ext)s");

        Assert.Equal(Clip("New.clip.mp4"), task.OutputFilename);
        string[] expected = [Clip("New.clip.mp4"), Clip("New.en.vtt")];
        // Every complete source is kept when that is asked for, but nothing else of the old attempt is.
        AssertMedia(preserve ? [.. expected, Clip("New.mp4"), Clip("New.f137.mp4"), Clip("Old.mp4")] : expected);
    }

    /// <summary>From the third independent review: the same template can give a source in another container later.</summary>
    [Fact]
    public async Task Pass3ChangedSourceExtension()
    {
        _settings.Current.PreserveTemporaryFiles = false;
        await using var queue = CreateQueue();
        _tools.Extension = "mp4";
        var task = await FailTrimAsync(queue, "");

        _tools.Extension = "webm";
        await RetryAsync(queue, task, "");

        Assert.Equal(Clip($"{ClipName}.webm"), task.OutputFilename);
        Assert.Equal("trimmed media 2", File.ReadAllText(task.OutputFilename));
        AssertOutput($"{ClipName}.webm");
        Assert.Empty(Directory.GetDirectories(_output));
    }

    [Theory]
    [InlineData("webm", "mp4")]
    [InlineData("mp4", "mkv")]
    [InlineData("m4a", "opus")]
    public async Task AChangedContainerKeepsTheSidecarsAndTheUsersOwnFiles(string before, string after)
    {
        _tools.Sidecars = ["en.vtt", "jpg", "info.json"];
        string[] mine = [$"{ClipName}.{after}", $"{ClipName}.full-source.{before}", $"{ClipName}.full-source.{after}"];
        foreach (var name in mine) File.WriteAllText(Clip(name), "mine " + name);
        await using var queue = CreateQueue();
        _tools.Extension = before;
        var task = await FailTrimAsync(queue, string.Empty);

        _tools.Extension = after;
        await RetryAsync(queue, task, string.Empty);

        Assert.Equal(Clip($"{ClipName} (1).{after}"), task.OutputFilename);
        Assert.Equal("trimmed media 5", File.ReadAllText(task.OutputFilename));
        // yt-dlp does not write these again, so they are still the ones of the first attempt.
        Assert.Equal("sidecar 2", File.ReadAllText(Clip($"{ClipName} (1).en.vtt")));
        Assert.Equal("sidecar 3", File.ReadAllText(Clip($"{ClipName} (1).jpg")));
        Assert.Equal("sidecar 4", File.ReadAllText(Clip($"{ClipName} (1).info.json")));
        Assert.All(mine, name => Assert.Equal("mine " + name, File.ReadAllText(Clip(name))));
        AssertMedia([.. mine.Select(Clip), task.OutputFilename, Clip($"{ClipName} (1).en.vtt"), Clip($"{ClipName} (1).jpg"), Clip($"{ClipName} (1).info.json")]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SourcesInSeveralContainersAreAllKeptOnceOrNotAtAll(bool before, bool after)
    {
        var earlier = Clip($"{ClipName}.full-source.mp4");
        File.WriteAllText(earlier, "kept from before");
        await using var queue = CreateQueue();
        _settings.Current.PreserveTemporaryFiles = before;
        var task = await FailTrimAsync(queue, string.Empty);
        _tools.TrimExitCode = 1;
        _tools.Extension = "webm";
        await RetryAsync(queue, task, string.Empty, DownloadState.Failed);

        _settings.Current.PreserveTemporaryFiles = after;
        _tools.TrimExitCode = 0;
        _tools.Extension = "mkv";
        await RetryAsync(queue, task, string.Empty);

        Assert.Equal(Clip($"{ClipName}.mkv"), task.OutputFilename);
        Assert.Equal("trimmed media 3", File.ReadAllText(task.OutputFilename));
        Assert.Equal("kept from before", File.ReadAllText(earlier));
        if (!after)
        {
            AssertMedia(task.OutputFilename, earlier);
            return;
        }
        string[] kept = [Clip($"{ClipName}.full-source (1).mp4"), Clip($"{ClipName}.full-source.webm"), Clip($"{ClipName}.full-source.mkv")];
        AssertMedia([task.OutputFilename, earlier, .. kept]);
        Assert.Equal(["media 1", "media 2", "media 3"], kept.Select(File.ReadAllText));
    }

    [Fact]
    public async Task AContainerThatComesBackContinuesWithItsOwnSource()
    {
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, string.Empty);
        _tools.TrimExitCode = 1;
        _tools.Extension = "webm";
        await RetryAsync(queue, task, string.Empty, DownloadState.Failed);

        _tools.TrimExitCode = 0;
        _tools.Extension = "mp4";
        await RetryAsync(queue, task, string.Empty);

        // The first download, not a third one.
        Assert.Equal("trimmed media 1", File.ReadAllText(Clip($"{ClipName}.mp4")));
        AssertMedia(Clip($"{ClipName}.mp4"));
    }

    /// <summary>From the fourth independent review: with --quiet, yt-dlp does not name the files it writes.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task StopBeforeSourceRegistration(bool quiet, bool reportsPath)
    {
        _settings.Current.PreserveTemporaryFiles = false;
        var args = quiet ? "--quiet" : "";
        _settings.Current.AdditionalArguments = args;
        await using var queue = CreateQueue();
        _tools.SourceWritten = queue.StopAll;
        _tools.ReportBeforeStop = reportsPath;
        var task = queue.Enqueue(Request());
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(DownloadState.Cancelled, task.State);

        _tools.SourceWritten = null;
        _tools.Extension = "webm";
        await RetryAsync(queue, task, args);

        Assert.Equal("trimmed media 2", File.ReadAllText(task.OutputFilename));
        AssertOutput($"{ClipName}.webm");
        AssertMedia(task.OutputFilename);
    }

    /// <summary>Quiet mode can come from Settings, from the download, or from both, where the download's own arguments win.</summary>
    [Theory]
    [InlineData("--quiet", "", "mp4", "webm", true)]
    [InlineData("", "--quiet", "webm", "mp4", true)]
    [InlineData("-q", "", "m4a", "opus", true)]
    [InlineData("", "-q", "mp4", "mkv", true)]
    [InlineData("--no-quiet", "-xq", "m4a", "mp3", true)]
    [InlineData("-q", "--no-quiet", "mp4", "webm", false)]
    public async Task HowQuietYtDlpIsDoesNotChangeWhatIsPublished(string settings, string request, string before, string after, bool quiet)
    {
        _requestArguments = request;
        _tools.Sidecars = ["en.vtt", "jpg", "info.json", "gif"];
        string[] mine = [$"{ClipName}.{after}", $"{ClipName}.full-source.{before}"];
        foreach (var name in mine) File.WriteAllText(Clip(name), "mine " + name);
        await using var queue = CreateQueue();
        _tools.Extension = before;
        var task = await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, settings);

        _tools.Extension = after;
        await RetryAsync(queue, task, settings);

        Assert.Equal(Clip($"{ClipName} (1).{after}"), task.OutputFilename);
        Assert.Equal("trimmed media 6", File.ReadAllText(task.OutputFilename));
        Assert.All(mine, name => Assert.Equal("mine " + name, File.ReadAllText(Clip(name))));
        string[] sidecars = [Clip($"{ClipName} (1).en.vtt"), Clip($"{ClipName} (1).jpg"), Clip($"{ClipName} (1).info.json"), Clip($"{ClipName} (1).full-source.gif")];
        Assert.Equal(["sidecar 2", "sidecar 3", "sidecar 4", "sidecar 5"], sidecars.Select(File.ReadAllText));
        AssertMedia([.. mine.Select(Clip), task.OutputFilename, .. sidecars]);
        // The user's choice reached yt-dlp, and what Ray's Loader asks for itself is not shown.
        Assert.Equal(quiet, !task.LogText.Contains("Destination:"));
        Assert.DoesNotContain("rays-media", task.LogText);
    }

    /// <summary>Whether complete sources are kept follows the setting at the time of the latest attempt.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SourcesOfSeveralQuietInterruptedAttemptsAreAllKeptOnceOrNotAtAll(bool before, bool after)
    {
        await using var queue = CreateQueue();
        _settings.Current.PreserveTemporaryFiles = before;
        var task = await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, "-q");
        _tools.Extension = "webm";
        await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, "-q", task);

        _settings.Current.PreserveTemporaryFiles = after;
        _tools.Extension = "mkv";
        await RetryAsync(queue, task, "-q");

        Assert.Equal("trimmed media 3", File.ReadAllText(Clip($"{ClipName}.mkv")));
        string[] sources = [Clip($"{ClipName}.full-source.mp4"), Clip($"{ClipName}.full-source.webm"), Clip($"{ClipName}.full-source.mkv")];
        AssertMedia([Clip($"{ClipName}.mkv"), .. after ? sources : []]);
        if (after) Assert.Equal(["media 1", "media 2", "media 3"], sources.Select(File.ReadAllText));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuietRetryContinuesWithASourceThatWasNeverReported(bool otherContainerBetween)
    {
        await using var queue = CreateQueue();
        var task = await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, "-q");
        if (otherContainerBetween)
        {
            _tools.Extension = "webm";
            await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, "-q", task);
            _tools.Extension = "mp4";
        }

        await RetryAsync(queue, task, "-q");

        Assert.Equal("trimmed media 1", File.ReadAllText(Clip($"{ClipName}.mp4")));
        AssertMedia(Clip($"{ClipName}.mp4"));
    }

    /// <summary>yt-dlp only knows the name it downloads to beforehand, not the one a conversion gives.</summary>
    [Theory]
    [InlineData(Interruption.AfterMerging)]
    [InlineData(Interruption.BeforeTheSourceIsReported)]
    public async Task AQuietConversionLeavesNeitherItsOriginalNorItsResult(Interruption interruption)
    {
        await using var queue = CreateQueue();
        (_tools.ConvertedFrom, _tools.Extension) = ("m4a", "mp3");
        var task = await InterruptAsync(queue, interruption, "-q");

        (_tools.ConvertedFrom, _tools.Extension) = ("webm", "opus");
        await RetryAsync(queue, task, "-q");

        Assert.Equal("trimmed media 2", File.ReadAllText(Clip($"{ClipName}.opus")));
        AssertMedia(Clip($"{ClipName}.opus"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-q")]
    [InlineData("-q -k")]
    public async Task StreamsAreObsoleteWhenARetryGetsASingleFileInTheSameContainer(string arguments)
    {
        _tools.Streams = ["f137.mp4", "f140.m4a"];
        await using var queue = CreateQueue();
        var task = await InterruptAsync(queue, Interruption.WhileMerging, arguments);

        _tools.Streams = [];
        await RetryAsync(queue, task, arguments);

        AssertMedia(Clip($"{ClipName}.mp4"));
    }

    /// <summary>-f a,b downloads both, so the one that is not trimmed is no leftover.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("-q")]
    public async Task AnotherFormatThatTheUserAskedForIsPublishedToo(string arguments)
    {
        _tools.OtherOutput = "m4a";
        await using var queue = CreateQueue();
        var task = await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, arguments);

        await RetryAsync(queue, task, arguments);

        AssertMedia(Clip($"{ClipName}.mp4"), Clip($"{ClipName}.full-source.m4a"));
    }

    /// <summary>For example by a command given with --exec. Having the name of the media does not make it a leftover.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("-q")]
    public async Task AnUnknownFileNamedLikeTheMediaIsStillPublished(string arguments)
    {
        _requestArguments = arguments;
        await using var queue = CreateQueue();
        _tools.SourceWritten = () => File.WriteAllText(Path.Combine(Assert.Single(Directory.GetDirectories(_output)), $"{ClipName}.full-source.txt"), "notes");

        var task = queue.Enqueue(Request());
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);

        Assert.Equal(DownloadState.Completed, task.State);
        AssertMedia(Clip($"{ClipName}.mp4"), Clip($"{ClipName}.full-source.txt"));
    }

    /// <summary>Without any information about a file it could be anything, so it is never deleted as obsolete.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutTheNamesOfItsMediaOnlyAReportedSourceIsObsolete(bool reportsPath)
    {
        _tools.NamesNoMedia = true;
        _tools.ReportBeforeStop = reportsPath;
        await using var queue = CreateQueue();
        var task = await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, "-q");

        _tools.Extension = "webm";
        await RetryAsync(queue, task, "-q");

        AssertMedia(reportsPath ? [Clip($"{ClipName}.webm")] : [Clip($"{ClipName}.webm"), Clip($"{ClipName}.full-source.mp4")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportedSourceSurvivesAStopWhenTemporaryFilesArePreserved(bool preserve)
    {
        _settings.Current.PreserveTemporaryFiles = preserve;
        _tools.ReportBeforeStop = true;
        await using (var queue = CreateQueue()) await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, "-q");

        AssertMedia(preserve ? [Clip($"{ClipName}.full-source.mp4")] : []);
    }

    public enum Interruption { WhileMerging, AfterMerging, BeforeTheSourceIsReported, WhileTrimming }

    public static TheoryData<Interruption, bool, bool, bool> InterruptedStreams()
    {
        var data = new TheoryData<Interruption, bool, bool, bool>();
        foreach (var interruption in Enum.GetValues<Interruption>())
            foreach (var otherFormat in new[] { false, true })
                foreach (var keepsStreams in new[] { false, true })
                    foreach (var quiet in new[] { false, true }) data.Add(interruption, otherFormat, keepsStreams, quiet);
        return data;
    }

    /// <summary>However far the first attempt came, only the streams that the clip was made from are its own.</summary>
    [Theory]
    [MemberData(nameof(InterruptedStreams))]
    public async Task StreamsOfAnInterruptedAttemptAreOnlyPublishedWhenTheClipUsesThem(Interruption interruption, bool otherFormat, bool keepsStreams, bool quiet)
    {
        // Asked for with yt-dlp's own option, so not because temporary files are preserved.
        var arguments = (keepsStreams ? "-k" : string.Empty) + (quiet ? " -q" : string.Empty);
        _tools.Streams = ["f137.mp4", "f140.m4a"];
        await using var queue = CreateQueue();
        var task = await InterruptAsync(queue, interruption, arguments);

        if (otherFormat) (_tools.Extension, _tools.Streams) = ("webm", ["f248.webm", "f140.m4a"]);
        await RetryAsync(queue, task, arguments);

        Assert.Equal(Clip($"{ClipName}.{_tools.Extension}"), task.OutputFilename);
        AssertMedia([task.OutputFilename, .. keepsStreams ? _tools.Streams.Select(stream => Clip($"{ClipName}.full-source.{stream}")) : []]);
    }

    [Theory]
    [InlineData("[download] Destination: {0}", false)]
    [InlineData("[download] Destination: {0}", true)]
    [InlineData("[ExtractAudio] Destination: {0}", false)]
    [InlineData("[VideoRemuxer] Remuxing video from mkv to mp4; Destination: {0}", false)]
    public async Task AnUnreportedSourceInAnotherContainerIsOnlyKeptWhenAsked(string announcement, bool preserve)
    {
        _tools.Announcement = announcement;
        // A kind of thumbnail that Ray's Loader does not know, and yt-dlp does not write any of them again.
        _tools.Sidecars = ["en.vtt", "gif"];
        _settings.Current.PreserveTemporaryFiles = preserve;
        await using var queue = CreateQueue();
        var task = await InterruptAsync(queue, Interruption.BeforeTheSourceIsReported, string.Empty);

        _tools.Extension = "webm";
        await RetryAsync(queue, task, string.Empty);

        Assert.Equal("trimmed media 4", File.ReadAllText(task.OutputFilename));
        string[] expected = [Clip($"{ClipName}.webm"), Clip($"{ClipName}.en.vtt"), Clip($"{ClipName}.full-source.gif")];
        AssertMedia(preserve ? [.. expected, Clip($"{ClipName}.full-source.mp4"), Clip($"{ClipName}.full-source.webm")] : expected);
    }

    /// <summary>Runs a full-quality clip, or retries one, and interrupts it at the given moment.</summary>
    private async Task<DownloadTask> InterruptAsync(DownloadQueueService queue, Interruption interruption, string arguments, DownloadTask? retry = null)
    {
        if (interruption is Interruption.WhileTrimming) return await FailTrimAsync(queue, arguments);
        _settings.Current.AdditionalArguments = arguments;
        Action stop = () => queue.StopAll();
        if (interruption is Interruption.WhileMerging) _tools.MergeStarted = stop;
        else if (interruption is Interruption.AfterMerging) _tools.MergeFinished = stop;
        else _tools.SourceWritten = stop;
        if (retry is null) retry = queue.Enqueue(Request());
        else queue.Retry(retry);
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(DownloadState.Cancelled, retry.State);
        _tools.MergeStarted = _tools.MergeFinished = _tools.SourceWritten = null;
        return retry;
    }

    [Fact]
    public async Task AnAttemptStoppedBeforeItsTrimStillFollowsTheLatestSetting()
    {
        _settings.Current.PreserveTemporaryFiles = true;
        await using (var queue = CreateQueue())
        {
            var dropped = await FailTrimAsync(queue, string.Empty);
            _tools.DownloadStarted = () => queue.StopAll();
            _settings.Current.PreserveTemporaryFiles = false;
            await RetryAsync(queue, dropped, string.Empty, DownloadState.Cancelled);
        }

        AssertMedia();
    }

    [Fact]
    public async Task AnOldAttemptWhoseFilesAreInUseIsDeletedLater()
    {
        await using var queue = CreateQueue();
        var task = await FailTrimAsync(queue, "-o first.%(ext)s");
        var old = Assert.Single(Directory.GetFiles(Assert.Single(Directory.GetDirectories(_output))));

        using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await RetryAsync(queue, task, "-o second.%(ext)s");
            AssertOutput("second.clip.mp4");
            Assert.True(File.Exists(old));
        }

        Assert.Empty(await queue.ShutDownAsync().WaitAsync(Timeout));
        AssertMedia(Clip("second.clip.mp4"));
    }

    /// <summary>The clip is complete, so a problem with its folder must not cost the user the download.</summary>
    [Theory]
    [MemberData(nameof(Methods))]
    public async Task ACompleteClipThatCannotBeMovedIsNotDeleted(ClipDownloadMethod method)
    {
        _requestArguments = "-o %(id)s/clip.%(ext)s";
        // A file where the folder has to be.
        File.WriteAllText(Clip("abc123"), "mine");
        await using var queue = CreateQueue();
        var task = queue.Enqueue(Request(method));
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(DownloadState.Failed, task.State);
        var saved = Assert.Single(Directory.GetFiles(Assert.Single(Directory.GetDirectories(_output)), "*", SearchOption.AllDirectories));
        Assert.Equal("media 1", File.ReadAllText(saved));

        File.Delete(Clip("abc123"));
        if (method is ClipDownloadMethod.DownloadThenTrim)
        {
            queue.Retry(task);
            await WaitUntilAsync(() => queue.UnfinishedCount == 0);
            Assert.Equal("trimmed media 1", File.ReadAllText(Clip("abc123\\clip.clip.mp4")));
        }
        else
        {
            // It cannot be continued, so the user is told where it is and it is never deleted.
            Assert.Contains(saved, task.ErrorMessage);
            await queue.ShutDownAsync().WaitAsync(Timeout);
            Assert.True(File.Exists(saved));
        }
    }

    /// <summary>From the second independent review: a process that has not ended still owns its files, even when they could be deleted.</summary>
    [Fact]
    public async Task Pass2LateExit()
    {
        _tools.RunsUntilCancelled = true;
        _tools.HoldsTrimInstead = true;
        await using var queue = CreateQueue(TimeSpan.FromMilliseconds(100));
        queue.Enqueue(Request());
        await _tools.Running.Task.WaitAsync(Timeout);
        var workspace = Assert.Single(Directory.GetDirectories(_output));
        try
        {
            var left = await queue.ShutDownAsync().WaitAsync(Timeout);

            Assert.False(_tools.ProcessEnded);
            Assert.True(Directory.Exists(workspace));
            Assert.Equal(new[] { workspace }, left);
        }
        finally
        {
            _tools.ProcessMayEnd.TrySetResult();
        }
        await WaitUntilAsync(() => queue.ActiveCount == 0);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task AFolderIsDeletedOnlyAfterItsLateProcessEnds(bool whileTrimming, bool locked, bool preserve)
    {
        _settings.Current.PreserveTemporaryFiles = preserve;
        _tools.RunsUntilCancelled = true;
        _tools.HoldsTrimInstead = whileTrimming;
        await using var queue = CreateQueue(TimeSpan.FromMilliseconds(50));
        queue.Enqueue(Request());
        await _tools.Running.Task.WaitAsync(Timeout);
        var workspace = Assert.Single(Directory.GetDirectories(_output));
        var files = Directory.GetFiles(workspace);
        var open = locked ? new FileStream(files[0], FileMode.Open, FileAccess.Read, FileShare.None) : null;

        var closing = queue.ShutDownAsync();
        await _tools.Cancelled.Task.WaitAsync(Timeout);
        Assert.Equal(new[] { workspace }, await closing.WaitAsync(Timeout));

        Assert.False(_tools.ProcessEnded);
        Assert.Equal(1, queue.ActiveCount);
        Assert.Equal(files, Directory.GetFiles(workspace));
        // Closing again changes nothing, and does not fail, while the process is still there.
        await queue.DisposeAsync();
        Assert.Same(closing, queue.ShutDownAsync());
        Assert.Equal(files, Directory.GetFiles(workspace));

        open?.Dispose();
        _tools.ProcessMayEnd.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);
        AssertMedia(preserve ? [Clip($"{ClipName}.full-source.mp4")] : []);
        await queue.DisposeAsync();
    }

    [Fact]
    public async Task ALateProcessDoesNotKeepOtherFoldersFromBeingDeleted()
    {
        await using var queue = CreateQueue(TimeSpan.FromMilliseconds(50));
        var finished = queue.Enqueue(Request());
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        await StopClipsAsync(queue, 3);
        var stopped = Directory.GetDirectories(_output);
        _tools.RunsUntilCancelled = true;
        queue.Enqueue(Request());
        await _tools.Running.Task.WaitAsync(Timeout);
        var active = Assert.Single(Directory.GetDirectories(_output).Except(stopped));
        var inUse = Assert.Single(Directory.GetFiles(stopped[1]));

        using (new FileStream(inUse, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var left = await queue.ShutDownAsync().WaitAsync(Timeout);
            Assert.Equal(new[] { active, stopped[1] }.Order(), left.Order());
            Assert.Equal(new[] { active, stopped[1] }.Order(), Directory.GetDirectories(_output).Order());
        }

        _tools.ProcessMayEnd.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);
        Assert.Equal(new[] { stopped[1] }, Directory.GetDirectories(_output));
        Assert.Equal("trimmed media 1", File.ReadAllText(finished.OutputFilename));
    }

    [Fact]
    public async Task ASourceThatFinishesAfterTheAppClosedIsNotTrimmed()
    {
        _tools.RunsUntilCancelled = true;
        _tools.FinishesDespiteCancellation = true;
        await using var queue = CreateQueue(TimeSpan.FromMilliseconds(50));
        queue.Enqueue(Request());
        await _tools.Running.Task.WaitAsync(Timeout);
        Assert.Single(await queue.ShutDownAsync().WaitAsync(Timeout));

        _tools.ProcessMayEnd.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);

        Assert.Empty(_tools.Trims);
        AssertMedia();
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task ADownloadThatHasNotStartedItsProcessCannotStartOneAfterTheAppClosed(ClipDownloadMethod method)
    {
        // Waits for a yt-dlp update that does not stop in time.
        _maintenance.Idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = CreateQueue(TimeSpan.FromMilliseconds(50));
        queue.Enqueue(Request(method));
        await WaitUntilAsync(() => queue.ActiveCount == 1);
        Assert.Empty(await queue.ShutDownAsync().WaitAsync(Timeout));

        _maintenance.Idle.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);

        Assert.Equal(0, _tools.Runs);
        AssertMedia();
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private DownloadQueueService CreateQueue(TimeSpan? shutdownTimeout = null) =>
        new(_service, _settings, new ImmediateUiDispatcher()) { ShutdownTimeout = shutdownTimeout ?? Timeout };

    /// <summary>Runs a full-quality clip whose source is downloaded but whose trim fails.</summary>
    private async Task<DownloadTask> FailTrimAsync(DownloadQueueService queue, string arguments)
    {
        _settings.Current.AdditionalArguments = arguments;
        _tools.TrimExitCode = 1;
        var task = queue.Enqueue(Request());
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(DownloadState.Failed, task.State);
        _tools.TrimExitCode = 0;
        return task;
    }

    private async Task RetryAsync(DownloadQueueService queue, DownloadTask task, string arguments, DownloadState expected = DownloadState.Completed)
    {
        _settings.Current.AdditionalArguments = arguments;
        queue.Retry(task);
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.Equal(expected, task.State);
    }

    /// <summary>Compares every file below the test's folder, so that nothing can be left in an unexpected place, and allows no temporary folder.</summary>
    private void AssertMedia(params string[] paths)
    {
        var tools = Path.Combine(_root, "tools") + Path.DirectorySeparatorChar;
        Assert.Equal(
            paths.Select(Path.GetFullPath).Order(StringComparer.Ordinal),
            Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Where(path => !path.StartsWith(tools, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.GetDirectories(_root, ".rays-*", SearchOption.AllDirectories));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    /// <summary>Starts full-quality clips one after another and stops each while its source is downloading.</summary>
    private async Task<IReadOnlyList<DownloadTask>> StopClipsAsync(DownloadQueueService queue, int count)
    {
        var tasks = new List<DownloadTask>();
        for (var index = 0; index < count; index++)
        {
            DownloadTask? task = null;
            var known = new TaskCompletionSource();
            _tools.DownloadStarted = () => { known.Task.Wait(Timeout); queue.Stop(task!); };
            task = queue.Enqueue(Request());
            known.SetResult();
            await WaitUntilAsync(() => queue.UnfinishedCount == 0);
            Assert.Equal(DownloadState.Cancelled, task.State);
            tasks.Add(task);
        }
        _tools.DownloadStarted = null;
        return tasks;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Elsewhere => Path.Combine(_root, "else where");

    /// <summary>Writes a value the way a user has to quote it in the advanced arguments.</summary>
    private static string Quote(string value) => $"\"{value.Replace("\\", "\\\\")}\"";

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task AClipAndItsSidecarsGoIntoTheTitleFolder(ClipDownloadMethod method)
    {
        _tools.Sidecars = ["en.vtt", "jpg"];
        var folder = Path.Combine(_output, "Example Video");

        foreach (var suffix in new[] { "", " (1)" })
        {
            var task = new DownloadTask(Request(method) with { SubfolderByTitle = true });
            await _service.ExecuteAsync(task, CancellationToken.None);
            Assert.Equal(Path.Combine(folder, $"{ClipName}{suffix}.mp4"), task.OutputFilename);
        }

        AssertFiles(folder, [.. new[] { "", " (1)" }.SelectMany(suffix => new[] { "mp4", "en.vtt", "jpg" }.Select(extension => $"{ClipName}{suffix}.{extension}"))]);
        Assert.Equal([folder], Directory.GetFileSystemEntries(_output));
    }

    private DownloadRequest Request(ClipDownloadMethod method = ClipDownloadMethod.DownloadThenTrim) => new()
    {
        Url = "https://example.test/watch",
        OutputDirectory = _output,
        AdditionalArguments = _requestArguments,
        Trim = new TrimRange(true, 10, 30, Method: method),
    };

    private async Task<DownloadTask> RunClipAsync(
        ClipDownloadMethod method = ClipDownloadMethod.DownloadThenTrim,
        CancellationToken cancellationToken = default)
    {
        var task = new DownloadTask(Request(method));
        await _service.ExecuteAsync(task, cancellationToken);
        return task;
    }

    private string Clip(string name) => Path.Combine(_output, name);

    /// <summary>Compares the user-visible files in the output folder; resumable work is covered separately.</summary>
    private void AssertOutput(params string[] names) => AssertFiles(_output, names);

    private static void AssertFiles(string directory, params string[] names) => Assert.Equal(
        names.Order(StringComparer.Ordinal),
        Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private sealed class RecordingUi : IUiDispatcher
    {
        private readonly List<Action> _actions = [];
        public void Enqueue(Action action) { lock (_actions) _actions.Add(action); }
        public void RunAll() => _actions.ForEach(action => action());
    }

    /// <summary>Writes files the way yt-dlp and FFmpeg do, including yt-dlp's skip of an existing file.</summary>
    private sealed class FakeTools(string ffmpeg) : IProcessRunnerService
    {
        private readonly TaskCompletionSource _allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;
        private int _held;
        private int _content;

        public string Title { get; set; } = "Example Video";
        public string Extension { get; set; } = "mp4";
        public IReadOnlyList<string> Sidecars { get; set; } = [];
        public bool LeavePartial { get; set; }
        public int TrimExitCode { get; set; }

        /// <summary>A file yt-dlp claims to have written, whatever its arguments said.</summary>
        public string? ReportedFile { get; set; }

        /// <summary>yt-dlp ends well without saving anything, for example because a filter skipped the media.</summary>
        public bool SavesNothing { get; set; }

        /// <summary>Every FFmpeg run, in order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string Input, string Output)> Trims { get; } = new();

        /// <summary>With --keep-video, leaves a separate video stream beside the merged file, as yt-dlp does.</summary>
        public bool KeepsStreams { get; set; }

        /// <summary>The held process was already finishing when it was cancelled, so it ends well.</summary>
        public bool FinishesDespiteCancellation { get; set; }

        /// <summary>The next process runs until it is cancelled, and then takes until <see cref="ProcessMayEnd"/> to end.</summary>
        public bool RunsUntilCancelled { get; set; }
        public bool HoldsTrimInstead { get; set; }
        public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ProcessMayEnd { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ProcessEnded { get; private set; }
        public int Runs { get; private set; }
        public Action? DownloadStarted { get; set; }
        public Action? TrimStarted { get; set; }

        /// <summary>The separate streams that yt-dlp downloads and merges into the source, by the end of their names.</summary>
        public IReadOnlyList<string> Streams { get; set; } = [];
        public Action? MergeStarted { get; set; }

        /// <summary>The merge or conversion is done, but the files it was made from are still there.</summary>
        public Action? MergeFinished { get; set; }

        /// <summary>The container that is downloaded when the source is a conversion of it.</summary>
        public string? ConvertedFrom { get; set; }

        /// <summary>A second format that is downloaded and reported as a file of its own.</summary>
        public string? OtherOutput { get; set; }

        /// <summary>The structured line that names the media is missing.</summary>
        public bool NamesNoMedia { get; set; }

        /// <summary>How yt-dlp names the source when it does not merge streams.</summary>
        public string Announcement { get; set; } = "[download] Destination: {0}";

        /// <summary>The source is complete, but yt-dlp has not reported it yet.</summary>
        public Action? SourceWritten { get; set; }

        /// <summary>The source has been reported when <see cref="SourceWritten"/> runs.</summary>
        public bool ReportBeforeStop { get; set; }

        public void HoldDownloadsUntil(int count) => _held = count;

        public Task<ProcessRunResult> RunAsync(ProcessRequest request, Func<ProcessOutputLine, ValueTask> onOutput, Action<int>? onStarted = null, CancellationToken cancellationToken = default) =>
            request.FileName == ffmpeg ? TrimAsync(request, cancellationToken) : DownloadAsync(request, onOutput, cancellationToken);

        private async Task<ProcessRunResult> TrimAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            var source = Path.GetFullPath(request.Arguments[request.Arguments.IndexOf("-i") + 1]);
            var output = Path.GetFullPath(request.Arguments[^1]);
            Trims.Enqueue((source, output));
            // The real FFmpeg refuses to write over its input too.
            if (source.Equals(output, StringComparison.OrdinalIgnoreCase)) return new ProcessRunResult(-22, false);
            File.WriteAllText(output, "trimmed " + File.ReadAllText(source));
            if (RunsUntilCancelled) return await RunUntilCancelledAsync(cancellationToken);
            TrimStarted?.Invoke();
            return new ProcessRunResult(TrimExitCode, cancellationToken.IsCancellationRequested);
        }

        private async Task<ProcessRunResult> RunUntilCancelledAsync(CancellationToken cancellationToken)
        {
            Running.TrySetResult();
            using (cancellationToken.Register(() => Cancelled.TrySetResult())) await Cancelled.Task;
            await ProcessMayEnd.Task;
            ProcessEnded = true;
            return new ProcessRunResult(-1, true);
        }

        private async Task<ProcessRunResult> DownloadAsync(ProcessRequest request, Func<ProcessOutputLine, ValueTask> onOutput, CancellationToken cancellationToken)
        {
            Runs++;
            var path = PathFor(request.Arguments, "default", Extension);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await PrintAsync("rays-title:" + Title);
            await PrintAsync("rays-id:abc123");

            if (SavesNothing) return new ProcessRunResult(0, false);
            if (RunsUntilCancelled && !HoldsTrimInstead)
            {
                File.WriteAllText(path + ".part", "partial");
                var ended = await RunUntilCancelledAsync(cancellationToken);
                if (!FinishesDespiteCancellation) return ended;
                File.Move(path + ".part", path);
                await PrintAsync("rays-file:" + path);
                return new ProcessRunResult(0, false);
            }

            if (_held > 0)
            {
                if (Interlocked.Increment(ref _started) == _held) _allStarted.TrySetResult();
                await _allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            if (DownloadStarted is not null)
            {
                File.WriteAllText(path + ".part", "partial");
                DownloadStarted();
                if (cancellationToken.IsCancellationRequested) return new ProcessRunResult(-1, true);
            }

            if (OtherOutput is not null)
            {
                var other = Path.ChangeExtension(path, OtherOutput);
                await NameMediaAsync(other, []);
                File.WriteAllText(other, "other output");
                await PrintAsync("rays-file:" + other);
            }

            // What is downloaded, before any merge or conversion makes the source of it.
            string[] parts = ConvertedFrom is null ? [.. Streams.Select(stream => Path.ChangeExtension(path, stream))] : [Path.ChangeExtension(path, ConvertedFrom)];
            await NameMediaAsync(ConvertedFrom is null ? path : parts[0], ConvertedFrom is null ? parts : []);
            if (File.Exists(path)) await AnnounceAsync($"[download] {path} has already been downloaded");
            else
            {
                foreach (var part in parts)
                {
                    await AnnounceAsync(File.Exists(part) ? $"[download] {part} has already been downloaded" : $"[download] Destination: {part}");
                    File.WriteAllText(part, "stream");
                }
                await AnnounceAsync(Streams.Count > 0 ? $"[Merger] Merging formats into \"{path}\"" : string.Format(System.Globalization.CultureInfo.InvariantCulture, Announcement, path));
                MergeStarted?.Invoke();
                if (cancellationToken.IsCancellationRequested) return new ProcessRunResult(-1, true);
                File.WriteAllText(path, $"media {Interlocked.Increment(ref _content)}");
                MergeFinished?.Invoke();
                if (cancellationToken.IsCancellationRequested) return new ProcessRunResult(-1, true);
                if (!HasFlag('k', "--keep-video")) Array.ForEach(parts, File.Delete);
                if (KeepsStreams && request.Arguments.Contains("--keep-video")) File.WriteAllText(Path.ChangeExtension(path, "f137.mp4"), "stream");
            }
            foreach (var sidecar in Sidecars)
            {
                var sidecarPath = SidecarPath(sidecar);
                Directory.CreateDirectory(Path.GetDirectoryName(sidecarPath)!);
                if (File.Exists(sidecarPath)) continue;
                // yt-dlp announces subtitles like media.
                if (IsSubtitle(sidecar)) await AnnounceAsync($"[download] Destination: {sidecarPath}");
                File.WriteAllText(sidecarPath, $"sidecar {Interlocked.Increment(ref _content)}");
            }
            if (ReportBeforeStop && SourceWritten is not null) await PrintAsync("rays-file:" + path);
            SourceWritten?.Invoke();
            if (cancellationToken.IsCancellationRequested) return new ProcessRunResult(-1, true);
            if (LeavePartial) File.WriteAllText(path + ".part", "unusable");
            await PrintAsync("rays-file:" + (ReportedFile ?? path));
            return new ProcessRunResult(0, false);

            ValueTask PrintAsync(string text) => onOutput(new ProcessOutputLine(text, false, DateTimeOffset.Now));

            // Console messages, unlike what --print asks for, are not shown in quiet mode.
            ValueTask AnnounceAsync(string text) => HasFlag('q', "--quiet", "--no-quiet") ? ValueTask.CompletedTask : PrintAsync(text);

            // --print before_dl: yt-dlp knows these names before it writes any media.
            ValueTask NameMediaAsync(string file, string[] streams) =>
                NamesNoMedia || !request.Arguments.Any(argument => argument.StartsWith("before_dl:rays-media:", StringComparison.Ordinal))
                    ? ValueTask.CompletedTask
                    : PrintAsync("rays-media:" + System.Text.Json.JsonSerializer.Serialize(new
                    {
                        file = ReportedFile ?? file,
                        formats = streams.Select(stream => Path.GetFileName(stream).Split(".f")[^1].Split('.')).Select(name => new { format_id = name[0], ext = name[1] }),
                        thumbnails = Sidecars.Where(sidecar => !IsSubtitle(sidecar) && !sidecar.EndsWith("json", StringComparison.Ordinal)).Select(SidecarPath),
                        subtitles = Sidecars.Where(IsSubtitle).Select(SidecarPath),
                    }));

            bool HasFlag(char letter, string name, string? opposite = null)
            {
                var last = request.Arguments.LastOrDefault(argument => argument == name || argument == opposite || (argument.Length > 1 && argument[0] == '-' && argument[1] != '-' && argument.Contains(letter)));
                return last is not null && last != opposite;
            }

            static bool IsSubtitle(string sidecar) => sidecar.EndsWith("vtt", StringComparison.Ordinal);
            string SidecarPath(string sidecar) => PathFor(request.Arguments, IsSubtitle(sidecar) ? "subtitle" : "thumbnail", sidecar);
        }

        /// <summary>
        /// Resolves -P and -o like yt-dlp: the last value of each kind wins, a kind without its
        /// own template uses the default one, folders are relative to the home folder, and an
        /// absolute template overrides them.
        /// </summary>
        private string PathFor(IReadOnlyList<string> arguments, string kind, string extension)
        {
            var paths = new Dictionary<string, string>();
            var templates = new Dictionary<string, string>();
            for (var index = 0; index < arguments.Count - 1; index++)
            {
                if (arguments[index] is not ("-P" or "--paths" or "-o" or "--output")) continue;
                var isPath = arguments[index] is "-P" or "--paths";
                var value = arguments[++index];
                var separator = value.IndexOf(':');
                // One letter before a colon is a drive.
                var typed = separator > 1 && value[..separator].All(char.IsLetter);
                (isPath ? paths : templates)[typed ? value[..separator] : isPath ? "home" : "default"] = typed ? value[(separator + 1)..] : value;
            }
            var name = (templates.GetValueOrDefault(kind) ?? templates["default"])
                .Replace("%(rays_folder|Untitled)s", TitleFolder.CreateName(Title)).Replace("%(title).200B", Title).Replace("%(title)s", Title).Replace("%(id)s", "abc123").Replace("%(ext)s", extension);
            return Path.GetFullPath(Path.Combine(paths["home"], paths.GetValueOrDefault(kind, string.Empty), name));
        }
    }

    private sealed class StubToolLocator(ToolPaths tools) : IToolLocatorService
    {
        public ToolPaths Locate(AppSettings settings) => tools;
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubToolMaintenanceService : IToolMaintenanceService
    {
        public ToolHealthSnapshot? LastSnapshot => null;
        public string LastMessage => string.Empty;
        public Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel channel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => Idle?.Task ?? Task.CompletedTask;

        /// <summary>Holds everything that waits for an update of the tools, without reacting to cancellation.</summary>
        public TaskCompletionSource? Idle { get; set; }
    }
}
