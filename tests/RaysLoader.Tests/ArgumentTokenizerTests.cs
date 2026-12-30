using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class ArgumentTokenizerTests
{
    [Theory]
    [InlineData("--proxy \"\"", new[] { "--proxy", "" })]
    [InlineData("--proxy=\"\"", new[] { "--proxy=" })]
    [InlineData("\"\" --no-mtime \"\"", new[] { "", "--no-mtime", "" })]
    [InlineData("--referer \"\" --retries 3", new[] { "--referer", "", "--retries", "3" })]
    public void AnEmptyQuotedArgumentIsKept(string value, string[] expected) =>
        Assert.Equal(expected, ArgumentTokenizer.Tokenize(value));

    // These worked before empty arguments were kept, and must stay the same.
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("   ", new string[0])]
    [InlineData("  --no-mtime   --retries\t3  ", new[] { "--no-mtime", "--retries", "3" })]
    [InlineData("-P C:\\Media\\Clips", new[] { "-P", "C:\\Media\\Clips" })]
    [InlineData("-P C:\\Media\\", new[] { "-P", "C:\\Media\\" })]
    [InlineData("-P \"C:\\\\Media Files\\\\Clips\"", new[] { "-P", "C:\\Media Files\\Clips" })]
    [InlineData("--user-agent \"My \\\"quoted\\\" Agent\"", new[] { "--user-agent", "My \"quoted\" Agent" })]
    [InlineData("--user-agent=\"My Agent\"/1.0", new[] { "--user-agent=My Agent/1.0" })]
    [InlineData("\" \"", new[] { " " })]
    public void PathsEscapesAndQuotesAreReadAsBefore(string value, string[] expected) =>
        Assert.Equal(expected, ArgumentTokenizer.Tokenize(value));

    [Fact]
    public void AnUnmatchedQuoteIsStillRejected() =>
        Assert.Throws<FormatException>(() => ArgumentTokenizer.Tokenize("--user-agent \"unfinished"));
}
