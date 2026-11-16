using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class ReleaseVersionTests
{
    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("0.0.0", 0, 0, 0)]
    public void ParsesStableThreeComponentTags(string tag, int major, int minor, int patch)
    {
        var version = ReleaseVersion.ParseTag(tag);

        Assert.Equal(new ReleaseVersion(major, minor, patch), version);
        Assert.Equal($"RaysLoader-Setup-{major}.{minor}.{patch}.exe", version.InstallerFileName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3-beta")]
    [InlineData("V1.2.3")]
    [InlineData("release-1.2.3")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    public void RejectsNonStableOrAmbiguousTags(string tag)
    {
        Assert.Throws<InvalidDataException>(() => ReleaseVersion.ParseTag(tag));
        Assert.False(ReleaseVersion.TryParseTag(tag, out _));
    }

    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("2026.1116.1830", 2026, 1116, 1830)]
    [InlineData("2026.105.0", 2026, 105, 0)]
    public void TryParseAcceptsStableAndBuildVersions(string tag, int major, int minor, int patch)
    {
        Assert.True(ReleaseVersion.TryParseTag(tag, out var version));
        Assert.Equal(new ReleaseVersion(major, minor, patch), version);
    }

    [Fact]
    public void BuildVersionsOrderByDateThenTime()
    {
        Assert.True(ReleaseVersion.ParseTag("2026.1116.1830") > ReleaseVersion.ParseTag("2026.1116.900"));
        Assert.True(ReleaseVersion.ParseTag("2026.1117.0") > ReleaseVersion.ParseTag("2026.1116.2359"));
        Assert.True(ReleaseVersion.ParseTag("2027.101.0") > ReleaseVersion.ParseTag("2026.1231.2359"));
    }

    [Fact]
    public void AssemblyVersionUsesSameThreeComponentRepresentation() =>
        Assert.Equal(new ReleaseVersion(1, 2, 3), ReleaseVersion.FromAssemblyVersion(new Version(1, 2, 3, 0)));

    [Fact]
    public void RejectsFourComponentAssemblyVersion() =>
        Assert.Throws<InvalidDataException>(() => ReleaseVersion.FromAssemblyVersion(new Version(1, 2, 3, 4)));
}
