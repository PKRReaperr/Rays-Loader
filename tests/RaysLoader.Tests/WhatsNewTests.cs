using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

public sealed class WhatsNewTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("""{"HasCompletedOnboarding":true,"DefaultContainer":"mkv"}""")]
    // Written before there was a setup.
    [InlineData("""{"DefaultContainer":"mkv"}""")]
    public async Task ShowsOnceAfterAnUpdateAndNotAtTheNextLaunch(string earlierSettings)
    {
        WriteSettings(earlierSettings);
        var service = new SettingsService(_directory, importLegacySettings: false);
        await service.LoadAsync();
        Assert.True(IsDue(service.Current));

        using (var autoSave = new SettingsAutoSaveService(service))
        {
            WhatsNew.MarkSeen(service.Current);
            Assert.True(await autoSave.FlushAsync());
        }

        var next = await LaunchAsync();
        Assert.False(IsDue(next));
        Assert.Equal("mkv", next.DefaultContainer);
    }

    [Fact]
    public async Task ShowsAgainWhenItWasNotSeen()
    {
        WriteSettings("""{"HasCompletedOnboarding":true}""");
        await LaunchAsync();
        Assert.True(IsDue(await LaunchAsync()));
    }

    [Fact]
    public async Task ACleanInstallNeverShowsIt()
    {
        var service = new SettingsService(_directory, importLegacySettings: false);
        await service.LoadAsync();
        Assert.False(IsDue(service.Current));

        service.Current.HasCompletedOnboarding = true;
        await service.SaveAsync(service.Current);

        Assert.False(IsDue(service.Current));
        Assert.False(IsDue(await LaunchAsync()));
    }

    [Fact]
    public async Task SettingsThatCouldNotBeReadStartAsNew()
    {
        WriteSettings("{ broken");
        var settings = await LaunchAsync();
        settings.HasCompletedOnboarding = true;
        Assert.False(IsDue(settings));
    }

    [Fact]
    public async Task AResetDoesNotBringItBack()
    {
        WriteSettings("""{"HasCompletedOnboarding":true}""");
        var service = new SettingsService(_directory, importLegacySettings: false);
        await service.LoadAsync();
        WhatsNew.MarkSeen(service.Current);

        await service.ResetAsync();

        Assert.False(IsDue(service.Current));
        Assert.False(IsDue(await LaunchAsync()));
    }

    [Fact]
    public void WaitsForNobodyWhoStillHasToSetUpTheApp() => Assert.False(IsDue(new AppSettings()));

    [Fact]
    public void DevAndTestNeverShowIt() =>
        Assert.False(WhatsNew.IsDue(new AppSettings { HasCompletedOnboarding = true }, WhatsNew.Version, isPublicEdition: false));

    [Theory]
    [InlineData(1, 4, 1)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    public void OtherVersionsHaveOnlyTheirReleaseNotes(int major, int minor, int patch) =>
        Assert.False(WhatsNew.IsDue(new AppSettings { HasCompletedOnboarding = true }, new ReleaseVersion(major, minor, patch), isPublicEdition: true));

    [Fact]
    public void TheHighlightsAreCompleteAndNeedNoNetwork()
    {
        var notes = WhatsNew.Highlights;

        Assert.False(notes.IsTruncated);
        Assert.Equal(4, notes.Blocks.Count(block => block.Kind is ReleaseNoteBlockKind.Heading));
        Assert.All(notes.Blocks, block => Assert.True(block.Kind is ReleaseNoteBlockKind.Heading or ReleaseNoteBlockKind.ListItem));
        Assert.All(notes.Blocks.SelectMany(block => block.Spans), span =>
        {
            Assert.Null(span.Link);
            Assert.DoesNotContain("**", span.Text, StringComparison.Ordinal);
        });
    }

    private static bool IsDue(AppSettings settings) => WhatsNew.IsDue(settings, WhatsNew.Version, isPublicEdition: true);

    /// <summary>Reads the settings as a new process does.</summary>
    private Task<AppSettings> LaunchAsync() => new SettingsService(_directory, importLegacySettings: false).LoadAsync();

    private void WriteSettings(string json)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "settings.json"), json);
    }
}
