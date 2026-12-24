using RaysLoader.Models;

namespace RaysLoader.Tests;

public sealed class DownloadLogTests
{
    private const int MaximumCharacters = 256 * 1024;

    [Fact]
    public void LinesKeepTheirOrderTimestampAndLevel()
    {
        var task = CreateTask();
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        task.AppendLog("[info] first", timestamp: time);
        task.AppendLog("WARNING: second", isError: true, time.AddSeconds(1));
        task.AppendLog("  ERROR: third", isError: true, time.AddSeconds(2));

        Assert.Equal(
            new[] { "[03:04:05] INFO  [info] first", "[03:04:06] WARN  WARNING: second", "[03:04:07] ERROR    ERROR: third" },
            Lines(task.LogText));
    }

    [Fact]
    public void AHighVolumeLogStaysBoundedAndKeepsItsFinalLines()
    {
        var task = CreateTask();

        for (var line = 0; line < 50_000; line++) task.AppendLog($"[download] line {line}");
        task.AppendLog("the very last message");

        Assert.True(task.LogText.Length <= MaximumCharacters);
        Assert.StartsWith("[Log truncated to protect memory]", task.LogText);
        var lines = Lines(task.LogText);
        Assert.EndsWith("the very last message", lines[^1]);
        // Everything that is kept is complete and in order.
        var numbers = lines[2..^1].Select(line => int.Parse(line[(line.LastIndexOf(' ') + 1)..])).ToArray();
        Assert.Equal(Enumerable.Range(numbers[0], numbers.Length), numbers);
        Assert.Equal(49_999, numbers[^1]);
    }

    [Fact]
    public void AppendingDoesNotRebuildTheWholeLog()
    {
        var task = CreateTask();
        while (task.LogText.Length < MaximumCharacters / 2) task.AppendLog(new string('x', 1000));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var line = 0; line < 1000; line++) task.AppendLog("[download]  42.0% of 100.00MiB at 5.00MiB/s ETA 00:10");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // One rebuild of this log is over 256 KB, so rebuilding per line would need over 256 MB.
        Assert.True(allocated < 2 * 1024 * 1024, $"Allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void AViewerReadsTheLogOnlyWhenItChanged()
    {
        var task = CreateTask();
        task.AppendLog("one");
        long revision = -1;

        Assert.True(task.TryReadLog(ref revision, out var text));
        Assert.EndsWith("one", Lines(text)[^1]);
        Assert.False(task.TryReadLog(ref revision, out _));

        task.AppendLog("two");
        task.AppendLog("three");
        Assert.True(task.TryReadLog(ref revision, out text));
        Assert.EndsWith("three", Lines(text)[^1]);
        Assert.False(task.TryReadLog(ref revision, out _));
    }

    [Fact]
    public void ReopeningAViewerShowsTheWholeLogEachTime()
    {
        var task = CreateTask();
        for (var opened = 1; opened <= 20; opened++)
        {
            task.AppendLog($"message {opened}");
            long revision = -1;
            Assert.True(task.TryReadLog(ref revision, out var text));
            Assert.Equal(opened, Lines(text).Length);
        }
    }

    [Fact]
    public async Task LinesFromSeveralThreadsAreNeverLostOrMixed()
    {
        var task = CreateTask();
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() => { while (!stop.IsCancellationRequested) _ = task.LogText.Length; });

        await Task.WhenAll(Enumerable.Range(0, 4).Select(writer => Task.Run(() =>
        {
            for (var line = 0; line < 500; line++) task.AppendLog($"writer {writer} line {line}");
        })));
        stop.Cancel();
        await reader;

        var lines = Lines(task.LogText);
        Assert.Equal(2000, lines.Length);
        Assert.All(lines, line => Assert.Matches(@"^\[\d\d:\d\d:\d\d\] INFO  writer \d line \d+$", line));
    }

    private static DownloadTask CreateTask() => new(new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" });

    private static string[] Lines(string text) => text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
}
