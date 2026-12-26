using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

public sealed class GalleryDlMaintenanceServiceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));
    private readonly FakeCodeberg _codeberg = new();
    private readonly FakeGalleryDlProcesses _processes = new();
    private readonly BunkrRequestGate _gate = new();
    private readonly StubSettings _settings;
    private readonly List<string> _junctions = [];

    public GalleryDlMaintenanceServiceTests() => _settings = new StubSettings(Path.Combine(_root, "settings"));

    private string Tools => Path.Combine(_settings.SettingsDirectory, "tools");
    private string Managed => Path.Combine(Tools, "gallery-dl.exe");
    private string Rollback => Path.Combine(Tools, "gallery-dl.rollback.exe");
    private string ExternalDirectory => Path.Combine(_root, "scoop");
    private string External => Path.Combine(ExternalDirectory, "gallery-dl.exe");

    // Installing and updating

    [Fact]
    public async Task InstallsTheVerifiedReleaseWhenNothingIsThere()
    {
        var service = Create();

        var result = await service.CheckAndUpdateAsync();

        Assert.True(result.WasUpdated);
        Assert.Equal(new GalleryDlSnapshot("1.32.23", Managed, "Managed by Ray's Loader", IsManaged: true), result.Snapshot);
        Assert.Equal(result.Snapshot, service.LastSnapshot);
        Assert.Contains("1.32.23", service.LastMessage, StringComparison.Ordinal);
        Assert.Equal(_codeberg.Executable, File.ReadAllBytes(Managed));
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task UpdatesAnOlderManagedCopy()
    {
        Install(Managed, "1.32.9");

        var result = await Create().CheckAndUpdateAsync();

        Assert.True(result.WasUpdated);
        Assert.Contains("1.32.9", result.Message, StringComparison.Ordinal);
        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    [Theory]
    [InlineData("1.32.23")]
    [InlineData("1.32.24")]
    [InlineData("1.40.0")]
    [InlineData("2.0.0-dev")]
    public async Task KeepsACopyThatIsCurrentOrNewer(string installed)
    {
        Install(Managed, installed);

        var result = await Create().CheckAndUpdateAsync();

        Assert.False(result.WasUpdated);
        Assert.Equal(installed, result.Snapshot.Version);
        AssertManaged(installed);
        Assert.Equal(FakeCodeberg.Latest, Assert.Single(_codeberg.Requests));
    }

    [Theory]
    [InlineData("1.32.23-dev")]
    [InlineData("something else")]
    [InlineData("")]
    public async Task ReplacesACopyThatIsNotAFinishedRelease(string installed)
    {
        Install(Managed, installed);

        Assert.True((await Create().CheckAndUpdateAsync()).WasUpdated);

        AssertManaged("1.32.23");
    }

    [Fact]
    public async Task ReplacesACopyThatDoesNotRun()
    {
        Directory.CreateDirectory(Tools);
        File.WriteAllText(Managed, "damaged");

        Assert.True((await Create().CheckAndUpdateAsync()).WasUpdated);

        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    // Verification

    [Fact]
    public async Task NothingRunsWithoutTheRightHash()
    {
        Install(Managed, "1.32.9");
        _codeberg.AnswerSums($"{new string('a', 64)}  gallery-dl.exe");
        var service = Create();

        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        Assert.Equal(failure.Message, service.LastMessage);
        Assert.All(_processes.Names, name => Assert.Equal("gallery-dl.exe", name));
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task NothingIsDownloadedWithoutAHash()
    {
        _codeberg.AnswerSums("no hash");

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().CheckAndUpdateAsync());

        Assert.Equal(0, _codeberg.Count(_codeberg.ExeUrl));
        Assert.Empty(_processes.Requests);
        Assert.Empty(Directory.GetFileSystemEntries(Tools));
    }

    [Theory]
    [InlineData("1.32.22")]
    [InlineData("1.32.23-dev")]
    [InlineData("1.32.230")]
    [InlineData("")]
    public async Task ACandidateHasToBeTheVersionOfItsTag(string reported)
    {
        Install(Managed, "1.32.9");
        _codeberg.Publish("1.32.23", reported);

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().CheckAndUpdateAsync());

        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task ACandidateThatHangsIsStopped()
    {
        _processes.Starting = (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token);

        await Assert.ThrowsAsync<GalleryDlException>(() => Create(probeTimeout: TimeSpan.FromMilliseconds(30)).CheckAndUpdateAsync().WaitAsync(Patience));

        Assert.Empty(Directory.GetFileSystemEntries(Tools));
    }

    [Theory]
    [InlineData("gallery-dl.candidate.exe")]
    [InlineData("gallery-dl.exe")]
    public async Task AVerifiedFileCannotBeChangedOrReplacedWhileItRuns(string name)
    {
        var other = Path.Combine(_root, "other.exe");
        Install(other, "6.6.6");
        var refused = new List<Exception?>();
        _processes.Starting = (path, _) =>
        {
            if (Path.GetFileName(path) != name) return Task.CompletedTask;
            refused.Add(Record.Exception(() => File.WriteAllText(path, "changed")));
            refused.Add(Record.Exception(() => File.Delete(path)));
            refused.Add(Record.Exception(() => File.Move(path, path + ".moved")));
            refused.Add(Record.Exception(() => File.Move(other, path, overwrite: true)));
            return Task.CompletedTask;
        };

        await Create().CheckAndUpdateAsync();

        Assert.Equal(4, refused.Count);
        Assert.All(refused, exception => Assert.True(exception is IOException or UnauthorizedAccessException));
        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    /// <summary>The other file says that it is the right version, so only its content can give it away.</summary>
    [Theory]
    [InlineData(1, "gallery-dl.download")]
    [InlineData(2, "gallery-dl.candidate.exe")]
    [InlineData(3, "gallery-dl.candidate.exe")]
    [InlineData(4, "gallery-dl.exe")]
    public async Task AFileThatTookThePlaceOfTheVerifiedOneNeitherRunsNorStays(int moment, string name)
    {
        Install(Managed, "1.32.9");
        var other = FakeGalleryDlProcesses.Program("1.32.23 ");
        var openings = new List<string>();
        var ran = new List<byte[]>();
        _processes.Starting = (path, _) =>
        {
            ran.Add(ReadShared(path));
            return Task.CompletedTask;
        };
        var service = Create(opening: path =>
        {
            openings.Add(Path.GetFileName(path));
            if (openings.Count != moment) return;
            File.Delete(path);
            File.WriteAllBytes(path, other);
        });

        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        Assert.Equal((moment, name), (openings.Count, openings[^1]));
        Assert.DoesNotContain(ran, content => content.SequenceEqual(other));
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
        Assert.Equal(Managed, service.Locate());
    }

    // Two windows with the same folder

    [Fact]
    public async Task TwoWindowsTakeTurnsAndLeaveTheFilesOfTheOtherAlone()
    {
        Install(Managed, "1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var first = Create().CheckAndUpdateAsync();
        await verified.WaitAsync(Patience);

        // Its own gate is free, so nothing but the first window holds it up.
        var second = Create(gate: new BunkrRequestGate()).CheckAndUpdateAsync();
        await Task.Delay(400);

        Assert.False(second.IsCompleted);
        Assert.Equal(_codeberg.Executable, ReadShared(Path.Combine(Tools, "gallery-dl.candidate.exe")));
        AssertManaged("1.32.9");
        _gate.Leave();
        Assert.True((await first.WaitAsync(Patience)).WasUpdated);
        var result = await second.WaitAsync(Patience);
        Assert.False(result.WasUpdated);
        Assert.Contains("current", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, _codeberg.Count(_codeberg.ExeUrl));
        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task TwoWindowsThatInstallAtTheSameTimeDownloadItOnce()
    {
        var (asked, allow) = _codeberg.Hold(FakeCodeberg.Latest);
        var first = Create().EnsureAvailableAsync();
        await asked.WaitAsync(Patience);
        var second = Create(gate: new BunkrRequestGate()).EnsureAvailableAsync();
        await WaitUntilAsync(() => _codeberg.Count(FakeCodeberg.Latest) == 2);

        allow.SetResult();

        Assert.Equal([Managed, Managed], await Task.WhenAll(first, second).WaitAsync(Patience));
        Assert.Equal(1, _codeberg.Count(_codeberg.ExeUrl));
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task TheWaitForAnotherWindowHasALimitAndCanBeCancelled()
    {
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var first = Create().CheckAndUpdateAsync();
        await verified.WaitAsync(Patience);

        var failure = await Assert.ThrowsAsync<GalleryDlException>(
            () => Create(gate: new BunkrRequestGate(), maintenanceWait: TimeSpan.FromMilliseconds(50)).CheckAndUpdateAsync().WaitAsync(Patience));
        using var cancellation = new CancellationTokenSource();
        var cancelled = Create(gate: new BunkrRequestGate()).CheckAndUpdateAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Patience));

        Assert.Contains("Another Ray's Loader window", failure.Message, StringComparison.Ordinal);
        Assert.Equal(_codeberg.Executable, ReadShared(Path.Combine(Tools, "gallery-dl.candidate.exe")));
        _gate.Leave();
        Assert.True((await first.WaitAsync(Patience)).WasUpdated);
    }

    [Theory]
    [InlineData("1.32.24")]
    [InlineData("1.40.0")]
    [InlineData("2.0.0-dev")]
    public async Task ANewerVersionThatAppearsDuringTheWaitForBunkrIsKept(string newer)
    {
        Install(Managed, "1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var service = Create();
        var update = service.CheckAndUpdateAsync();
        await verified.WaitAsync(Patience);

        Install(Managed, newer);
        _gate.Leave();
        var result = await update.WaitAsync(Patience);

        Assert.False(result.WasUpdated);
        Assert.Equal(new GalleryDlSnapshot(newer, Managed, "Managed by Ray's Loader", IsManaged: true), result.Snapshot);
        AssertManaged(newer);
        AssertOnlyManagedFile();
    }

    // Callers at the same time

    [Fact]
    public async Task StartupManualAndFirstUseShareOneInstallation()
    {
        var (asked, allow) = _codeberg.Hold(FakeCodeberg.Latest);
        var service = Create();

        var startup = service.UpdateAtStartupAsync();
        await asked.WaitAsync(Patience);
        var manual = service.CheckAndUpdateAsync();
        var firstUse = service.EnsureAvailableAsync();
        var secondUse = service.EnsureAvailableAsync();
        Assert.False(firstUse.IsCompleted);
        allow.SetResult();

        Assert.Equal(Managed, await firstUse.WaitAsync(Patience));
        Assert.Equal(Managed, await secondUse.WaitAsync(Patience));
        Assert.Same(await startup.WaitAsync(Patience), await manual.WaitAsync(Patience));
        Assert.Equal(1, _codeberg.Count(FakeCodeberg.Latest));
        Assert.Equal(1, _codeberg.Count(_codeberg.ExeUrl));
    }

    [Fact]
    public async Task ACallerThatLeavesDoesNotStopTheOthers()
    {
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var service = Create();
        using var leaving = new CancellationTokenSource();
        var startup = service.UpdateAtStartupAsync(leaving.Token);
        var firstUse = service.EnsureAvailableAsync();
        await asked.WaitAsync(Patience);

        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup);
        allow.SetResult();

        Assert.Equal(Managed, await firstUse.WaitAsync(Patience));
    }

    [Fact]
    public async Task TheLastCallerThatLeavesStopsItAndAnotherOneCanStartAgain()
    {
        Install(Managed, "1.32.9");
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var service = Create();
        using var leaving = new CancellationTokenSource();
        var first = service.CheckAndUpdateAsync(leaving.Token);
        await asked.WaitAsync(Patience);

        leaving.Cancel();
        // Before the first one has cleaned up, which this one has to wait for.
        var second = service.CheckAndUpdateAsync();
        allow.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True((await second.WaitAsync(Patience)).WasUpdated);
        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task CancellingADownloadLeavesNothingBehind()
    {
        Install(Managed, "1.32.9");
        var (asked, _) = _codeberg.Hold(_codeberg.ExeUrl);
        var service = Create();
        using var cancellation = new CancellationTokenSource();
        var update = service.CheckAndUpdateAsync(cancellation.Token);
        await asked.WaitAsync(Patience);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update);
        (await service.PauseAsync().WaitAsync(Patience)).Dispose();

        Assert.Contains("cancelled", service.LastMessage, StringComparison.Ordinal);
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task AFailedInstallationCanBeRepeated()
    {
        var service = Create();
        _codeberg.Answer(_codeberg.ExeUrl, () => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));

        Assert.Equal(string.Empty, await service.EnsureAvailableAsync());
        Assert.Contains("404", service.LastMessage, StringComparison.Ordinal);
        _codeberg.Answer(_codeberg.ExeUrl, () => FakeCodeberg.Bytes(_codeberg.Executable));

        Assert.Equal(Managed, await service.EnsureAvailableAsync());
    }

    // The user's choice

    [Fact]
    public async Task OptingOutStopsUpdatesAtStartupOnly()
    {
        _settings.Current.AutomaticallyUpdateGalleryDl = false;
        Install(Managed, "1.32.9");
        var service = Create();

        Assert.Null(await service.UpdateAtStartupAsync());
        Assert.Equal(Managed, await service.EnsureAvailableAsync());
        Assert.Empty(_codeberg.Requests);
        Assert.Empty(_processes.Requests);

        Assert.True((await service.CheckAndUpdateAsync()).WasUpdated);
    }

    [Fact]
    public async Task ALinkThatNeedsAMissingToolStillInstallsItAfterOptingOut()
    {
        _settings.Current.AutomaticallyUpdateGalleryDl = false;

        Assert.Equal(Managed, await Create().EnsureAvailableAsync());
    }

    [Fact]
    public async Task TheChoiceIsOnByDefaultAndPersistsApartFromYtDlp()
    {
        Assert.True(new AppSettings().AutomaticallyUpdateGalleryDl);
        var saved = new SettingsService(_settings.SettingsDirectory, importLegacySettings: false);
        await saved.LoadAsync();
        saved.Current.AutomaticallyUpdateGalleryDl = false;
        await saved.SaveAsync(saved.Current);

        var loaded = await new SettingsService(_settings.SettingsDirectory, importLegacySettings: false).LoadAsync();

        Assert.False(loaded.AutomaticallyUpdateGalleryDl);
        Assert.True(loaded.AutomaticallyUpdateYtDlp);
    }

    [Fact]
    public async Task SettingsFromBeforeTheChoiceExistedTurnItOn()
    {
        Directory.CreateDirectory(_settings.SettingsDirectory);
        await File.WriteAllTextAsync(Path.Combine(_settings.SettingsDirectory, "settings.json"), """{"HasCompletedOnboarding":true,"AutomaticallyUpdateYtDlp":false}""");

        var loaded = await new SettingsService(_settings.SettingsDirectory, importLegacySettings: false).LoadAsync();

        Assert.True(loaded.AutomaticallyUpdateGalleryDl);
        Assert.False(loaded.AutomaticallyUpdateYtDlp);
    }

    // Other copies

    [Fact]
    public async Task AnotherInstallationIsUsedButNeverChanged()
    {
        Install(External, "1.30.0");
        var before = File.GetLastWriteTimeUtc(External);
        var service = Create();

        Assert.Equal(External, await service.EnsureAvailableAsync());
        Assert.Empty(_codeberg.Requests);
        var result = await service.UpdateAtStartupAsync();

        Assert.True(result!.Snapshot.IsManaged);
        Assert.Equal(Managed, service.Locate());
        Assert.Equal(FakeGalleryDlProcesses.Program("1.30.0"), File.ReadAllBytes(External));
        Assert.Equal(before, File.GetLastWriteTimeUtc(External));
        Assert.Equal([External], Directory.GetFileSystemEntries(ExternalDirectory));
    }

    [Fact]
    public async Task AnotherInstallationStaysTheFallbackWhenInstallingFails()
    {
        Install(External, "1.30.0");
        _codeberg.Publish("1.32.23", reports: "0.0.1");
        var service = Create();

        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        Assert.Equal(External, service.Locate());
        Assert.Equal("1.30.0", service.LastSnapshot!.Version);
        Assert.False(service.LastSnapshot.IsManaged);
    }

    [Fact]
    public async Task EveryDataRootHasItsOwnCopy()
    {
        var publicSettings = new StubSettings(Path.Combine(_root, "RaysLoader"));
        var devSettings = new StubSettings(Path.Combine(_root, "RaysLoaderDev"));
        var publicCopy = Path.Combine(publicSettings.SettingsDirectory, "tools", "gallery-dl.exe");
        Install(publicCopy, "1.0.0");
        var dev = new GalleryDlMaintenanceService(
            _processes, new ToolLocatorService([Path.Combine(devSettings.SettingsDirectory, "tools")], () => null), devSettings, _gate, Releases(), Patience, Patience);

        Assert.Equal(string.Empty, dev.Locate());
        await dev.CheckAndUpdateAsync();

        Assert.Equal(Path.Combine(devSettings.SettingsDirectory, "tools", "gallery-dl.exe"), dev.Locate());
        Assert.Equal(FakeGalleryDlProcesses.Program("1.0.0"), File.ReadAllBytes(publicCopy));
    }

    // Unsafe folders

    [Fact]
    public async Task AManagedFolderThatLeadsElsewhereIsNotUsed()
    {
        var elsewhere = Path.Combine(_root, "elsewhere");
        Install(Path.Combine(elsewhere, "gallery-dl.exe"), "1.0.0");
        Directory.CreateDirectory(_settings.SettingsDirectory);
        CreateJunction(Tools, elsewhere);
        var service = Create();

        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        Assert.Equal(string.Empty, await service.EnsureAvailableAsync());
        Assert.Empty(_codeberg.Requests);
        Assert.Empty(_processes.Requests);
        Assert.Equal(FakeGalleryDlProcesses.Program("1.0.0"), File.ReadAllBytes(Path.Combine(elsewhere, "gallery-dl.exe")));
        Assert.Single(Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task TheFolderCannotBeExchangedWhileAVerifiedCopyWaits()
    {
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var update = Create().CheckAndUpdateAsync();
        await verified.WaitAsync(Patience);

        Assert.True(Record.Exception(() => Directory.Move(Tools, Path.Combine(_root, "moved"))) is IOException or UnauthorizedAccessException);

        _gate.Leave();
        await update.WaitAsync(Patience);
        AssertManaged("1.32.23");
    }

    [Fact]
    public async Task SomethingElseWithTheNameOfTheToolIsLeftAlone()
    {
        Directory.CreateDirectory(Path.Combine(Managed, "content"));

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().CheckAndUpdateAsync());

        Assert.True(Directory.Exists(Path.Combine(Managed, "content")));
        Assert.Empty(_codeberg.Requests);
    }

    // Replacing

    [Fact]
    public async Task ReplacingWaitsForBunkrButTheNetworkDoesNotHoldItUp()
    {
        Install(Managed, "1.32.9");
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var update = Create().CheckAndUpdateAsync();
        await asked.WaitAsync(Patience);

        // An inspection gets its turn during the download.
        await _gate.EnterAsync(CancellationToken.None).WaitAsync(Patience);
        allow.SetResult();
        await verified.WaitAsync(Patience);
        await Task.Delay(50);
        Assert.False(update.IsCompleted);
        AssertManaged("1.32.9");

        _gate.Leave();
        await update.WaitAsync(Patience);
        AssertManaged("1.32.23");
        await _gate.EnterAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task CancellingTheWaitForBunkrKeepsTheOldVersion()
    {
        Install(Managed, "1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var service = Create();
        using var cancellation = new CancellationTokenSource();
        var update = service.CheckAndUpdateAsync(cancellation.Token);
        await verified.WaitAsync(Patience);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update);
        // Although Bunkr is still busy.
        (await service.PauseAsync().WaitAsync(Patience)).Dispose();

        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
        _gate.Leave();
        await _gate.EnterAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task ACopyThatIsInUseElsewhereStaysAndCanBeReplacedLater()
    {
        Install(Managed, "1.32.9");
        var service = Create();
        using (new FileStream(Managed, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
        Assert.True((await service.CheckAndUpdateAsync()).WasUpdated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplacementThatDoesNotRunIsUndone(bool hadPrevious)
    {
        if (hadPrevious) Install(Managed, "1.32.9");
        _processes.Starting = (path, _) => IsNewManagedCopy(path) ? throw new ProcessLaunchException("blocked", new InvalidOperationException()) : Task.CompletedTask;

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().CheckAndUpdateAsync());

        if (hadPrevious)
        {
            AssertManaged("1.32.9");
            AssertOnlyManagedFile();
        }
        else Assert.Empty(Directory.GetFileSystemEntries(Tools));
        await _gate.EnterAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task ClosingDuringTheReplacementWaitsUntilTheOldVersionIsBack()
    {
        Install(Managed, "1.32.9");
        var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _processes.Starting = async (path, token) =>
        {
            if (!IsNewManagedCopy(path)) return;
            replaced.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var service = Create();
        var update = service.CheckAndUpdateAsync();
        await replaced.Task.WaitAsync(Patience);

        await service.ShutDownAsync().WaitAsync(Patience);

        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
        await Assert.ThrowsAsync<GalleryDlException>(() => update);
    }

    [Fact]
    public async Task ARestoreThatFailsKeepsTheRecoveryCopyForTheNextCheck()
    {
        Install(Managed, "1.32.9");
        FileStream? locked = null;
        _processes.Starting = (path, _) =>
        {
            if (!IsNewManagedCopy(path)) return Task.CompletedTask;
            locked ??= new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            throw NotAProgram();
        };
        var service = Create();

        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());
        await locked!.DisposeAsync();

        Assert.Contains("recovery copy", failure.Message, StringComparison.Ordinal);
        Assert.Equal(FakeGalleryDlProcesses.Program("1.32.9"), File.ReadAllBytes(Rollback));
        // Offline, so only the recovery can help.
        _codeberg.Answer(FakeCodeberg.Latest, () => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    /// <summary>Without updates at startup, only the link itself can lead to the repair.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ALinkRepairsAFailedRestoreWithoutTheNetwork(bool isDownload, bool afterRestart)
    {
        var service = await FailToRestoreAsync("1.32.9");
        if (afterRestart) service = Create();
        var asked = _codeberg.Requests.Count;

        Assert.Null(await service.UpdateAtStartupAsync());
        await UseAsync(service, isDownload);

        Assert.Equal(Managed, _processes.Requests.Last().FileName);
        Assert.Equal(asked, _codeberg.Requests.Count);
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Theory]
    [InlineData(false, false, "1.32.9")]
    [InlineData(false, true, "1.32.9")]
    [InlineData(true, false, "1.32.9")]
    [InlineData(true, true, "1.32.9")]
    // There was nothing to go back to.
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    public async Task ALinkUsesAnotherInstallationWhenTheRepairFails(bool isDownload, bool afterRestart, string? previous)
    {
        Install(External, "1.30.0");
        var written = File.GetLastWriteTimeUtc(External);
        var service = await FailToRestoreAsync(previous);
        if (afterRestart) service = Create();
        var asked = _codeberg.Requests.Count;
        // Neither the new version nor the one before starts.
        _processes.Starting = (path, _) => path == External ? Task.CompletedTask : throw new ProcessLaunchException("blocked", new InvalidOperationException());

        await UseAsync(service, isDownload);
        await UseAsync(service, isDownload);

        Assert.Equal([External, External], _processes.Requests.Where(request => request.Arguments.Count > 2).Select(request => request.FileName));
        Assert.Equal(External, service.Locate());
        Assert.Equal(asked, _codeberg.Requests.Count);
        Assert.Equal(FakeGalleryDlProcesses.Program("1.30.0"), File.ReadAllBytes(External));
        Assert.Equal(written, File.GetLastWriteTimeUtc(External));
        Assert.Equal([External], Directory.GetFileSystemEntries(ExternalDirectory));
        Assert.True(File.Exists(Rollback));

        // An update still puts everything right.
        _processes.Starting = (_, _) => Task.CompletedTask;
        await service.CheckAndUpdateAsync();
        Assert.Equal(Managed, service.Locate());
        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task ACopyThatCannotBeRepairedIsReplacedWhenThereIsNoOther()
    {
        var service = await FailToRestoreAsync("1.32.9");
        File.WriteAllText(Rollback, "damaged");
        File.WriteAllText(Managed, "damaged too");
        _processes.Starting = (_, _) => Task.CompletedTask;

        Assert.Equal(Managed, await service.EnsureAvailableAsync());

        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task AFailedUpdateKeepsARecoveryCopyThatDidNotStartThisTime()
    {
        Install(Rollback, "1.32.9");
        File.WriteAllText(Managed, "damaged");
        _processes.Starting = (path, _) => path == Rollback || IsNewManagedCopy(path) ? throw new ProcessLaunchException("blocked", new InvalidOperationException()) : Task.CompletedTask;
        using (new FileStream(Managed, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<GalleryDlException>(() => Create().CheckAndUpdateAsync());

        Assert.Equal(FakeGalleryDlProcesses.Program("1.32.9"), File.ReadAllBytes(Rollback));
        _processes.Starting = (_, _) => Task.CompletedTask;
        Assert.Equal(Managed, await Create().EnsureAvailableAsync());
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task LinksAtTheSameTimeRepairItOnce()
    {
        var service = await FailToRestoreAsync("1.32.9");
        _processes.Requests.Clear();

        var tools = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.EnsureAvailableAsync())).WaitAsync(Patience);

        Assert.All(tools, tool => Assert.Equal(Managed, tool));
        Assert.Single(_processes.Names, name => name == "gallery-dl.rollback.exe");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task ARepairCanBeCancelledAndRepeated()
    {
        var service = await FailToRestoreAsync("1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var trying = WhenRunning("gallery-dl.rollback.exe");
        using var cancellation = new CancellationTokenSource();
        var repair = service.EnsureAvailableAsync(cancellation.Token);
        await trying.WaitAsync(Patience);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair.WaitAsync(Patience));
        _gate.Leave();
        var asked = _codeberg.Requests.Count;

        Assert.Equal(Managed, await service.EnsureAvailableAsync().WaitAsync(Patience));
        Assert.Equal(asked, _codeberg.Requests.Count);
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    // A copy whose version cannot be read

    /// <summary>It ran a moment ago, so a failure right before the replacement says nothing about it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyThatFailsItsLastCheckOnlyIsNotLost(bool timesOut)
    {
        Install(Managed, "1.32.9");
        var checks = 0;
        _processes.Starting = (path, token) =>
        {
            if (path != Managed) return Task.CompletedTask;
            if (IsNewManagedCopy(path)) throw Blocked();
            return ++checks == 2 ? FailToStart(timesOut, token) : Task.CompletedTask;
        };
        var service = Create(probeTimeout: TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync().WaitAsync(Patience));

        Assert.Equal(2, checks);
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
        Assert.Equal(Managed, service.Locate());
        Assert.Equal("1.32.9", (await service.CheckStatusAsync()).Version);
        _processes.Starting = (_, _) => Task.CompletedTask;
        Assert.True((await service.CheckAndUpdateAsync()).WasUpdated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewerVersionThatAppearsDuringTheWaitAndCannotBeCheckedIsKept(bool timesOut)
    {
        Install(Managed, "1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var service = Create(probeTimeout: TimeSpan.FromSeconds(1));
        var update = service.CheckAndUpdateAsync();
        await verified.WaitAsync(Patience);

        Install(Managed, "1.40.0");
        _processes.Starting = (path, token) => path == Managed && !IsNewManagedCopy(path) ? FailToStart(timesOut, token) : Task.CompletedTask;
        _gate.Leave();
        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => update.WaitAsync(Patience));

        Assert.Contains("could not be checked", failure.Message, StringComparison.Ordinal);
        AssertManaged("1.40.0");
        AssertOnlyManagedFile();
        Assert.Equal(Managed, service.Locate());
    }

    /// <summary>One failed run of a file that nobody has seen before is not enough to replace it.</summary>
    [Fact]
    public async Task AnUnknownFileThatAppearsDuringTheWaitIsKeptUntilTheNextUpdate()
    {
        Install(Managed, "1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var verified = WhenRunning("gallery-dl.candidate.exe");
        var service = Create();
        var update = service.CheckAndUpdateAsync();
        await verified.WaitAsync(Patience);

        File.WriteAllText(Managed, "damaged");
        _gate.Leave();
        await Assert.ThrowsAsync<GalleryDlException>(() => update.WaitAsync(Patience));

        Assert.Equal("damaged", File.ReadAllText(Managed));
        AssertOnlyManagedFile();
        Assert.True((await service.CheckAndUpdateAsync()).WasUpdated);
        AssertManaged("1.32.23");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyThatCannotBeCheckedIsNeitherReplacedNorGivenUp(bool timesOut)
    {
        Install(Managed, "1.40.0");
        _processes.Starting = (path, token) => path == Managed ? FailToStart(timesOut, token) : Task.CompletedTask;
        var service = Create(probeTimeout: TimeSpan.FromSeconds(1));

        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync().WaitAsync(Patience));

        Assert.Contains("could not be checked", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, _codeberg.Count(_codeberg.ExeUrl));
        AssertManaged("1.40.0");
        AssertOnlyManagedFile();
        // The next link finds out that it runs again, even without the network.
        _processes.Starting = (_, _) => Task.CompletedTask;
        _codeberg.Answer(FakeCodeberg.Latest, () => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        Assert.Equal(Managed, await service.EnsureAvailableAsync());
        AssertManaged("1.40.0");
    }

    [Theory]
    [InlineData(false, "Unavailable")]
    [InlineData(true, "1.30.0")]
    public async Task AFailedUpdateOfADamagedCopyShowsWhatIsLeftToUse(bool hasOther, string shown)
    {
        if (hasOther) Install(External, "1.30.0");
        Directory.CreateDirectory(Tools);
        File.WriteAllText(Managed, "damaged");
        _codeberg.Answer(FakeCodeberg.Latest, () => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        var service = Create();

        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        Assert.Equal(shown, service.LastSnapshot!.Version);
        Assert.Equal(hasOther ? External : string.Empty, service.Locate());
    }

    /// <summary>The empty marker says that there was no file, and never that there was a bad one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvenADamagedCopyIsPutBackWhenItsReplacementDoesNotRun(bool hasEmptyMarker)
    {
        Directory.CreateDirectory(Tools);
        File.WriteAllText(Managed, "damaged");
        if (hasEmptyMarker) File.WriteAllBytes(Rollback, []);
        _processes.Starting = (path, _) => IsNewManagedCopy(path) ? throw Blocked() : Task.CompletedTask;

        await Assert.ThrowsAsync<GalleryDlException>(() => Create().CheckAndUpdateAsync());

        Assert.Equal("damaged", File.ReadAllText(Managed));
        AssertOnlyManagedFile();
    }

    /// <summary>Windows itself refuses to start these, which is certain and not a passing failure.</summary>
    [Theory]
    [InlineData("damaged")]
    [InlineData("")]
    public async Task ReplacesAFileThatWindowsDoesNotAcceptAsAProgram(string content)
    {
        Directory.CreateDirectory(Tools);
        File.WriteAllText(Managed, content);
        var refusals = 0;
        _processes.Starting = async (path, token) =>
        {
            if (path != Managed || IsNewManagedCopy(path)) return;
            refusals++;
            await new ProcessRunnerService().RunAsync(new ProcessRequest(path, []), _ => ValueTask.CompletedTask, cancellationToken: token);
        };

        Assert.True((await Create().CheckAndUpdateAsync()).WasUpdated);

        Assert.Equal(2, refusals);
        AssertManaged("1.32.23");
        AssertOnlyManagedFile();
    }

    // After an interruption

    [Theory]
    [InlineData(null)]
    [InlineData("damaged")]
    public async Task AnInterruptedReplacementIsRepairedWithoutANetwork(string? managed)
    {
        Install(Rollback, "1.32.9");
        if (managed is not null) File.WriteAllText(Managed, managed);
        _codeberg.Answer(FakeCodeberg.Latest, () => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        var service = Create();

        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());

        Assert.Equal(Managed, service.Locate());
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Fact]
    public async Task CleansUpItsOwnLeftoversOnly()
    {
        Install(Managed, "1.32.23");
        Install(Rollback, "1.32.9");
        foreach (var name in new[] { "gallery-dl.download", "gallery-dl.candidate.exe", "gallery-dl.txt", "yt-dlp.exe", "yt-dlp.rollback.exe" })
            File.WriteAllText(Path.Combine(Tools, name), "content");

        Assert.False((await Create().CheckAndUpdateAsync()).WasUpdated);

        AssertManaged("1.32.23");
        Assert.Equal(
            ["gallery-dl.exe", "gallery-dl.txt", "yt-dlp.exe", "yt-dlp.rollback.exe"],
            Directory.GetFiles(Tools).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheStatusSaysThatAnUpdateIsRunning()
    {
        var (asked, allow) = _codeberg.Hold(FakeCodeberg.Latest);
        var service = Create();
        var update = service.UpdateAtStartupAsync();
        await asked.WaitAsync(Patience);

        Assert.Contains("Checking", service.LastMessage, StringComparison.Ordinal);

        allow.SetResult();
        await update.WaitAsync(Patience);
        Assert.DoesNotContain("Checking", service.LastMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAppsContainerCreatesOneThatSharesTheGate()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProcessRunnerService>(_processes);
        services.AddSingleton<IToolLocatorService>(Locator());
        services.AddSingleton<ISettingsService>(_settings);
        services.AddSingleton<BunkrRequestGate>();
        services.AddSingleton<IGalleryDlMaintenanceService, GalleryDlMaintenanceService>();
        services.AddSingleton<BunkrInspectionService>();
        await using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<BunkrInspectionService>());
        // Nothing starts by itself, and closing is possible right away.
        await provider.GetRequiredService<IGalleryDlMaintenanceService>().ShutDownAsync().WaitAsync(Patience);
        Assert.False(Directory.Exists(Tools));
    }

    // An interrupted replacement whose managed copy cannot be checked, or changes

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task APassingFailureDoesNotBringTheOlderVersionBack(bool timesOut, bool isUpdate)
    {
        Install(Managed, "1.40.0");
        Install(Rollback, "1.32.9");
        var checks = 0;
        _processes.Starting = (path, token) => path == Managed && ++checks == 1 ? FailToStart(timesOut, token) : Task.CompletedTask;
        var service = Create(probeTimeout: TimeSpan.FromSeconds(1));

        if (isUpdate) Assert.False((await service.CheckAndUpdateAsync().WaitAsync(Patience)).WasUpdated);
        else Assert.Equal(Managed, await service.EnsureAvailableAsync().WaitAsync(Patience));

        Assert.Equal(Managed, service.Locate());
        AssertManaged("1.40.0");
        AssertOnlyManagedFile();
        Assert.Equal(0, _codeberg.Count(_codeberg.ExeUrl));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnInterruptedReplacementThatCannotBeCheckedKeepsBothCopies(bool timesOut, bool hasOther)
    {
        Install(Managed, "1.40.0");
        Install(Rollback, "1.32.9");
        if (hasOther) Install(External, "1.30.0");
        _processes.Starting = (path, token) => path == Managed ? FailToStart(timesOut, token) : Task.CompletedTask;
        var service = Create(probeTimeout: TimeSpan.FromSeconds(1));

        Assert.Equal(hasOther ? External : string.Empty, await service.EnsureAvailableAsync().WaitAsync(Patience));
        var failure = await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync().WaitAsync(Patience));

        Assert.Contains("could not be checked", failure.Message, StringComparison.Ordinal);
        Assert.Equal(hasOther ? ("1.30.0", External) : ("Unavailable", Managed), (service.LastSnapshot!.Version, service.LastSnapshot.Path));
        Assert.Empty(_codeberg.Requests);
        AssertManaged("1.40.0");
        AssertRollback("1.32.9");

        // Once it can be checked again, it is still the one that counts.
        _processes.Starting = (_, _) => Task.CompletedTask;
        Assert.False((await service.CheckAndUpdateAsync()).WasUpdated);
        Assert.Equal(Managed, service.Locate());
        AssertManaged("1.40.0");
        AssertOnlyManagedFile();
        if (hasOther) Assert.Equal(FakeGalleryDlProcesses.Program("1.30.0"), File.ReadAllBytes(External));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("damaged")]
    public async Task AWorkingCopyThatAppearsWhileTheRepairWaitsForBunkrIsKept(string? before)
    {
        var (service, repair) = await RepairDuringBunkrAsync(before);

        Install(Managed, "1.40.0");
        _gate.Leave();

        Assert.Equal(Managed, await repair.WaitAsync(Patience));
        Assert.Equal(Managed, service.Locate());
        AssertManaged("1.40.0");
        AssertOnlyManagedFile();
        Assert.Empty(_codeberg.Requests);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("damaged", false)]
    [InlineData("damaged", true)]
    public async Task ACopyThatAppearsWhileTheRepairWaitsAndCannotBeCheckedIsKept(string? before, bool timesOut)
    {
        Install(External, "1.30.0");
        var (service, repair) = await RepairDuringBunkrAsync(before);

        Install(Managed, "1.40.0");
        _processes.Starting = (path, token) => path == Managed ? FailToStart(timesOut, token) : Task.CompletedTask;
        _gate.Leave();

        Assert.Equal(External, await repair.WaitAsync(Patience));
        AssertManaged("1.40.0");
        AssertRollback("1.32.9");
        // Nobody has checked this one yet, so the next link does.
        _processes.Starting = (_, _) => Task.CompletedTask;
        Assert.Equal(Managed, await service.EnsureAvailableAsync());
        AssertManaged("1.40.0");
        AssertOnlyManagedFile();
        Assert.Empty(_codeberg.Requests);
    }

    /// <summary>The same rule as for an update: one failed run of an unknown file is not enough.</summary>
    [Fact]
    public async Task ADamagedCopyThatAppearsWhileTheRepairWaitsIsReplacedByTheNextRepair()
    {
        Install(External, "1.30.0");
        var (service, repair) = await RepairDuringBunkrAsync(null);

        File.WriteAllText(Managed, "damaged");
        _gate.Leave();

        Assert.Equal(External, await repair.WaitAsync(Patience));
        Assert.Equal("damaged", File.ReadAllText(Managed));
        AssertRollback("1.32.9");
        Assert.Equal(Managed, await service.EnsureAvailableAsync());
        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecoveryCopyGetsASecondChanceToo(bool timesOut)
    {
        Install(Rollback, "1.32.9");
        File.WriteAllText(Managed, "damaged");
        var checks = 0;
        _processes.Starting = (path, token) => path == Rollback && ++checks == 1 ? FailToStart(timesOut, token) : Task.CompletedTask;

        Assert.Equal(Managed, await Create(probeTimeout: TimeSpan.FromSeconds(1)).EnsureAvailableAsync().WaitAsync(Patience));

        AssertManaged("1.32.9");
        AssertOnlyManagedFile();
        Assert.Empty(_codeberg.Requests);
    }

    // Stopping

    [Fact]
    public async Task PausingForAnAppUpdateIsQuickAndNotForGood()
    {
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var service = Create();
        var firstUse = service.EnsureAvailableAsync();
        await asked.WaitAsync(Patience);

        var pause = await service.PauseAsync().WaitAsync(Patience);

        // Its caller did not cancel anything, so for that one the tool is just missing.
        Assert.Equal(string.Empty, await firstUse.WaitAsync(Patience));
        Assert.Empty(Directory.GetFileSystemEntries(Tools));
        allow.SetResult();
        pause.Dispose();
        Assert.Equal(Managed, await service.EnsureAvailableAsync());
    }

    [Fact]
    public async Task NothingStartsUntilEveryPauseHasEnded()
    {
        var service = Create();
        var first = await service.PauseAsync();
        var second = await service.PauseAsync();

        await AssertPausedAsync(service);
        first.Dispose();
        // Once more does not count for the other one.
        first.Dispose();
        await AssertPausedAsync(service);
        Assert.False(Directory.Exists(Tools));

        second.Dispose();
        Assert.True((await service.UpdateAtStartupAsync())!.WasUpdated);
        Assert.Equal("1.32.23", (await service.CheckStatusAsync()).Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APauseEndsAStatusCheckAndWaitsForItsProcess(bool forGood)
    {
        Install(Managed, "1.32.9");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isProcessGone = false;
        _processes.Starting = async (_, token) =>
        {
            running.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // A process needs a moment to end.
            await Task.Delay(100, CancellationToken.None);
            Volatile.Write(ref isProcessGone, true);
            token.ThrowIfCancellationRequested();
        };
        var service = Create();
        var check = service.CheckStatusAsync();
        await running.Task.WaitAsync(Patience);

        await (forGood ? service.ShutDownAsync() : service.PauseAsync()).WaitAsync(Patience);

        Assert.True(Volatile.Read(ref isProcessGone));
        await Assert.ThrowsAsync<GalleryDlException>(() => check);
        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckStatusAsync());
    }

    [Fact]
    public async Task APauseEndsARepairAndPreventsAnotherOne()
    {
        Install(External, "1.30.0");
        var service = await FailToRestoreAsync("1.32.9");
        await _gate.EnterAsync(CancellationToken.None);
        var trying = WhenRunning("gallery-dl.rollback.exe");
        var firstUse = service.EnsureAvailableAsync();
        await trying.WaitAsync(Patience);

        using var pause = await service.PauseAsync().WaitAsync(Patience);

        Assert.Equal(External, await firstUse.WaitAsync(Patience));
        _processes.Requests.Clear();
        Assert.Equal(External, await service.EnsureAvailableAsync());
        Assert.Empty(_processes.Requests);
        Assert.Equal(FakeGalleryDlProcesses.Program("1.32.9"), File.ReadAllBytes(Rollback));
    }

    [Fact]
    public async Task APauseThatIsCancelledDuringItsWaitIsOver()
    {
        Install(Managed, "1.32.9");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _processes.Starting = async (_, _) =>
        {
            running.TrySetResult();
            await end.Task;
        };
        var service = Create();
        var check = service.CheckStatusAsync();
        await running.Task.WaitAsync(Patience);
        using var cancellation = new CancellationTokenSource();
        var pause = service.PauseAsync(cancellation.Token);
        Assert.False(pause.IsCompleted);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pause.WaitAsync(Patience));
        end.SetResult();

        await Assert.ThrowsAsync<GalleryDlException>(() => check);
        Assert.Equal("1.32.9", (await service.CheckStatusAsync().WaitAsync(Patience)).Version);
    }

    [Fact]
    public async Task NothingStartsAfterTheAppBeganToClose()
    {
        var service = Create();

        var pause = await service.PauseAsync();

        await service.ShutDownAsync().WaitAsync(Patience);
        // An installation that ends now must not start anything again.
        pause.Dispose();

        await AssertPausedAsync(service);
        Assert.Empty(_codeberg.Requests);
    }

    [Fact]
    public async Task YtDlpDoesNotWaitForIt()
    {
        var ytDlp = Path.Combine(Tools, "yt-dlp.exe");
        Install(ytDlp, "2026.01.01");
        var (asked, _) = _codeberg.Hold(FakeCodeberg.Latest);
        var service = Create();
        var install = service.CheckAndUpdateAsync();
        await asked.WaitAsync(Patience);
        _processes.Other = async (_, print, _) =>
        {
            await print(new ProcessOutputLine("2026.01.01", false, default));
            return new ProcessRunResult(0, false);
        };
        var maintenance = new ToolMaintenanceService(_processes, Locator(), _settings, Tools);

        Assert.False((await maintenance.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Stable).WaitAsync(Patience)).WasUpdated);
        await maintenance.WaitForIdleAsync().WaitAsync(Patience);

        Assert.False(install.IsCompleted);
        await service.ShutDownAsync().WaitAsync(Patience);
        await Assert.ThrowsAsync<GalleryDlException>(() => install);
    }

    // Status

    [Fact]
    public async Task TheStatusNamesWhatIsUsedWithoutTheNetwork()
    {
        var service = Create();

        Assert.False((await service.CheckStatusAsync()).IsInstalled);
        Assert.Contains("not installed", service.LastMessage, StringComparison.Ordinal);

        Install(External, "1.30.0");
        var external = await service.CheckStatusAsync();
        Assert.Equal(("1.30.0", External, false), (external.Version, external.Path, external.IsManaged));

        Install(Managed, "1.32.9");
        var managed = await service.CheckStatusAsync();
        Assert.Equal(("1.32.9", Managed, true), (managed.Version, managed.Path, managed.IsManaged));

        File.WriteAllText(Managed, "damaged");
        Assert.Equal("Unavailable", (await service.CheckStatusAsync()).Version);
        Assert.Contains("does not run", service.LastMessage, StringComparison.Ordinal);
        Assert.Empty(_codeberg.Requests);
    }

    // With the services that use it

    [Fact]
    public async Task AnInspectionDuringTheFirstStartWaitsForTheInstallation()
    {
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var service = Create();
        var startup = service.UpdateAtStartupAsync();
        await asked.WaitAsync(Patience);
        _processes.Other = async (_, print, _) =>
        {
            foreach (var line in BunkrFixtures.Listing(BunkrFixtures.File(1)).Split('\n')) await print(new ProcessOutputLine(line, false, default));
            return new ProcessRunResult(0, false);
        };
        var inspections = new BunkrInspectionService(_processes, service, _settings, _gate);

        var inspection = inspections.InspectAsync(BunkrFixtures.Album);
        Assert.False(inspection.IsCompleted);
        allow.SetResult();

        Assert.Equal(BunkrInspectionProblem.None, (await inspection.WaitAsync(Patience)).Problem);
        await startup.WaitAsync(Patience);
        Assert.Equal(Managed, _processes.Requests.Last().FileName);
        Assert.Equal(1, _codeberg.Count(_codeberg.ExeUrl));
    }

    public enum Ending { Installed, Failed, Stopped }

    /// <summary>Everything that can differ, for the settings page of the public app and the one of DEV.</summary>
    public static TheoryData<bool, bool, bool, Ending> SettingsDuringAnUpdate()
    {
        var data = new TheoryData<bool, bool, bool, Ending>();
        foreach (var isDevelopment in new[] { false, true })
            foreach (var isFirstUse in new[] { false, true })
                foreach (var isOpenBefore in new[] { false, true })
                    foreach (var ending in Enum.GetValues<Ending>()) data.Add(isDevelopment, isFirstUse, isOpenBefore, ending);
        return data;
    }

    [Theory]
    [MemberData(nameof(SettingsDuringAnUpdate))]
    public async Task OpenSettingsShowHowAnAutomaticUpdateEnds(bool isDevelopment, bool isFirstUse, bool isOpenBefore, Ending ending)
    {
        // The first use installs only when there is no other copy.
        if (!isFirstUse) Install(External, "1.30.0");
        var before = isFirstUse ? "gallery-dl: Not installed" : "gallery-dl: 1.30.0";
        if (ending is Ending.Failed) _codeberg.Answer(_codeberg.ExeUrl, () => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var ui = new HeldUi();
        var service = Create();
        var opened = isOpenBefore ? CreateSettings(service, ui, isDevelopment) : null;
        var update = isFirstUse ? (Task)service.EnsureAvailableAsync() : service.UpdateAtStartupAsync();
        await asked.WaitAsync(Patience);
        using var settings = opened ?? CreateSettings(service, ui, isDevelopment);
        ui.RunPending();
        Assert.StartsWith("Checking for the latest", settings.GalleryDlStatus, StringComparison.Ordinal);

        if (ending is Ending.Stopped) (await service.PauseAsync().WaitAsync(Patience)).Dispose();
        else allow.SetResult();
        await update.WaitAsync(Patience).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        ui.RunPending();

        Assert.Equal(ending is Ending.Installed ? "gallery-dl: 1.32.23" : before, settings.GalleryDlVersionText);
        Assert.Contains(ending is Ending.Installed ? Managed : isFirstUse ? "Not installed" : External, settings.GalleryDlSourceText, StringComparison.Ordinal);
        Assert.Contains(ending switch { Ending.Installed => "was installed", Ending.Failed => "could not be", _ => "cancelled" }, settings.GalleryDlStatus, StringComparison.Ordinal);
        Assert.False(settings.IsGalleryDlBusy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAlbumInspectionShowsTheInstalledVersionWithoutACheckOrAnUpdate(bool isManaged)
    {
        _settings.Current.AutomaticallyUpdateGalleryDl = false;
        var (tool, version) = isManaged ? (Managed, "1.32.9") : (External, "1.30.0");
        Install(tool, version);
        var ui = new HeldUi();
        var service = Create();
        Assert.Null(await service.UpdateAtStartupAsync());
        using var settings = CreateSettings(service, ui, isDevelopment: false);
        Assert.Equal("gallery-dl: Not checked", settings.GalleryDlVersionText);

        await UseAsync(service, isDownload: false);
        await service.ObservedRead.WaitAsync(Patience);
        ui.RunPending();

        Assert.Equal($"gallery-dl: {version}", settings.GalleryDlVersionText);
        Assert.Contains(isManaged ? "Managed by Ray's Loader" : "Another installation", settings.GalleryDlSourceText, StringComparison.Ordinal);
        Assert.Empty(_codeberg.Requests);
        // The listing and one version read, both of the copy that is there.
        Assert.All(_processes.Requests, request => Assert.Equal(tool, request.FileName));
        Assert.Single(_processes.Requests, request => request.Arguments.SequenceEqual(["--config-ignore", "--version"]));
        AssertNothingInstalled(isManaged);

        // Once it is known, using it again reads nothing more.
        await UseAsync(service, isDownload: false);
        await service.ObservedRead.WaitAsync(Patience);
        Assert.Single(_processes.Requests, request => request.Arguments.SequenceEqual(["--config-ignore", "--version"]));
    }

    private void AssertNothingInstalled(bool isManaged)
    {
        if (isManaged) AssertOnlyManagedFile();
        else Assert.False(File.Exists(Managed));
    }

    [Fact]
    public async Task AManualCheckDuringAnAutomaticUpdateDoesNotHideHowItEnds()
    {
        Install(External, "1.30.0");
        var (asked, allow) = _codeberg.Hold(_codeberg.ExeUrl);
        var ui = new HeldUi();
        var service = Create();
        var startup = service.UpdateAtStartupAsync();
        await asked.WaitAsync(Patience);
        using var settings = CreateSettings(service, ui, isDevelopment: true);

        await settings.CheckGalleryDlStatusCommand.ExecuteAsync(null).WaitAsync(Patience);
        ui.RunPending();
        Assert.Equal("gallery-dl: 1.30.0", settings.GalleryDlVersionText);
        Assert.Contains("ready", settings.GalleryDlStatus, StringComparison.Ordinal);
        Assert.False(startup.IsCompleted);

        allow.SetResult();
        await startup.WaitAsync(Patience);
        ui.RunPending();
        Assert.Equal("gallery-dl: 1.32.23", settings.GalleryDlVersionText);
        Assert.Contains("was installed", settings.GalleryDlStatus, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        foreach (var junction in _junctions.Where(Directory.Exists)) Directory.Delete(junction);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // Helpers

    private GalleryDlMaintenanceService Create(TimeSpan? probeTimeout = null, BunkrRequestGate? gate = null, TimeSpan? maintenanceWait = null, Action<string>? opening = null) =>
        new(_processes, Locator(), _settings, gate ?? _gate, Releases(), probeTimeout ?? Patience, maintenanceWait ?? Patience) { Opening = opening };

    private SettingsViewModel CreateSettings(GalleryDlMaintenanceService service, IUiDispatcher ui, bool isDevelopment)
    {
        var updates = new GitHubUpdateService(new HttpClient(_codeberg, disposeHandler: false), Path.Combine(_root, "updates"));
        return new(_settings, updates, new ToolMaintenanceService(_processes, Locator(), _settings, Tools), service, TestUpdateInstall.Create(updates), ui, isDevelopment);
    }

    /// <summary>Leaves a new version that does not run, and what was there before as the recovery copy. Updates at startup are off afterwards.</summary>
    private async Task<GalleryDlMaintenanceService> FailToRestoreAsync(string? previous)
    {
        if (previous is not null) Install(Managed, previous);
        FileStream? locked = null;
        var isBlocked = true;
        _processes.Starting = (path, _) =>
        {
            if (!IsNewManagedCopy(path)) return Task.CompletedTask;
            if (isBlocked) locked ??= new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            throw NotAProgram();
        };
        var service = Create();
        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());
        isBlocked = false;
        await locked!.DisposeAsync();
        Assert.Equal(_codeberg.Executable, File.ReadAllBytes(Managed));
        Assert.Equal(previous is null ? [] : FakeGalleryDlProcesses.Program(previous), File.ReadAllBytes(Rollback));
        _settings.Current.AutomaticallyUpdateGalleryDl = false;
        return service;
    }

    /// <summary>Starts a repair with a recovery copy that works, and returns while it waits for its turn at the gate.</summary>
    private async Task<(GalleryDlMaintenanceService Service, Task<string> Repair)> RepairDuringBunkrAsync(string? managed)
    {
        Install(Rollback, "1.32.9");
        if (managed is not null) File.WriteAllText(Managed, managed);
        await _gate.EnterAsync(CancellationToken.None);
        var trying = WhenRunning("gallery-dl.rollback.exe");
        var service = Create(probeTimeout: TimeSpan.FromSeconds(1));
        var repair = service.EnsureAvailableAsync();
        await trying.WaitAsync(Patience);
        return (service, repair);
    }

    /// <summary>Inspects or downloads one invented link, and expects that it works.</summary>
    private async Task UseAsync(GalleryDlMaintenanceService service, bool isDownload)
    {
        if (!isDownload)
        {
            _processes.Other = async (_, print, _) =>
            {
                foreach (var line in BunkrFixtures.Listing(BunkrFixtures.File(1)).Split('\n')) await print(new ProcessOutputLine(line, false, default));
                return new ProcessRunResult(0, false);
            };
            var inspection = await new BunkrInspectionService(_processes, service, _settings, _gate).InspectAsync(BunkrFixtures.Album).WaitAsync(Patience);
            Assert.Equal(BunkrInspectionProblem.None, inspection.Problem);
            return;
        }

        _processes.Other = async (request, print, _) =>
        {
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory!, "original"), "invented media");
            await print(new ProcessOutputLine("rays-saved", false, default));
            return new ProcessRunResult(0, false);
        };
        var output = Path.Combine(_root, "Media");
        Directory.CreateDirectory(output);
        var task = new DownloadTask(BunkrFixtures.BunkrRequest(output));
        await new BunkrDownloadExecutor(_processes, service, _settings, new ImmediateUiDispatcher(), _gate).ExecuteAsync(task, CancellationToken.None).WaitAsync(Patience);
        Assert.Equal(DownloadState.Completed, task.State);
    }

    private async Task AssertPausedAsync(GalleryDlMaintenanceService service)
    {
        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckAndUpdateAsync());
        await Assert.ThrowsAsync<GalleryDlException>(() => service.UpdateAtStartupAsync());
        await Assert.ThrowsAsync<GalleryDlException>(() => service.CheckStatusAsync());
        Assert.Equal(string.Empty, await service.EnsureAvailableAsync());
        Assert.Empty(_processes.Requests);
        // Not even started and cancelled again.
        Assert.Contains("not been checked", service.LastMessage, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var content = new byte[file.Length];
        file.ReadExactly(content);
        return content;
    }

    private ToolLocatorService Locator() => new([Tools, Path.Combine(_root, "app", "tools")], () => ExternalDirectory);

    private GalleryDlReleaseSource Releases() => new(_codeberg, new GalleryDlDownloadLimits(), (_, _) => Task.CompletedTask);

    private static void Install(string path, string version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, FakeGalleryDlProcesses.Program(version));
    }

    private void AssertManaged(string version) => Assert.Equal(FakeGalleryDlProcesses.Program(version), File.ReadAllBytes(Managed));

    private void AssertRollback(string version) => Assert.Equal(FakeGalleryDlProcesses.Program(version), File.ReadAllBytes(Rollback));

    private void AssertOnlyManagedFile() => Assert.Equal([Managed], Directory.GetFileSystemEntries(Tools));

    private static ProcessLaunchException Blocked() => new("blocked", new InvalidOperationException());

    /// <summary>Windows refuses it for good (ERROR_BAD_EXE_FORMAT), other than <see cref="Blocked"/>, which can pass.</summary>
    private static ProcessLaunchException NotAProgram() => new("not a program", new System.ComponentModel.Win32Exception(193));

    private static Task FailToStart(bool timesOut, CancellationToken token) => timesOut ? Task.Delay(Timeout.InfiniteTimeSpan, token) : throw Blocked();

    private bool IsNewManagedCopy(string path)
    {
        return path == Managed && ReadShared(path).SequenceEqual(_codeberg.Executable);
    }

    private Task WhenRunning(string name)
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = _processes.Starting;
        _processes.Starting = (path, token) =>
        {
            if (Path.GetFileName(path) == name) running.TrySetResult();
            return starting(path, token);
        };
        return running.Task;
    }

    private void CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        _junctions.Add(link);
    }

    private sealed class StubSettings(string directory) : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => directory;
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
