using RaysLoader.ProcessManagement;

namespace RaysLoader.Tests;

public sealed class ProcessRunnerServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LinesHaveNoLimitByDefault()
    {
        if (!OperatingSystem.IsWindows()) return;
        var text = new string('x', 200_000);

        var lines = await PrintAsync(text + "\r\nend", maximumLineLength: null);

        Assert.Equal([text, "end"], lines.Select(line => line.Text));
        Assert.DoesNotContain(lines, line => line.IsTruncated);
    }

    [Fact]
    public async Task CutsAnOversizedLineAndKeepsReading()
    {
        if (!OperatingSystem.IsWindows()) return;

        var lines = await PrintAsync("start\r\n" + new string('x', 200_000) + "\r\nend\r\n", maximumLineLength: 10);

        Assert.Equal(["start", "xxxxxxxxxx", "end"], lines.Select(line => line.Text));
        Assert.Equal([false, true, false], lines.Select(line => line.IsTruncated));
    }

    [Fact]
    public async Task SplitsLimitedLinesLikeTheDefaultReader()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The long first line puts the line ending across the reader's buffer boundary.
        var text = new string('a', 4095) + "\r\n\r\nexactly10!\nb\rc\n\nlast";

        var expected = await PrintAsync(text, maximumLineLength: null);
        var actual = await PrintAsync(text, maximumLineLength: 5000);

        Assert.Equal(expected.Select(line => line.Text), actual.Select(line => line.Text));
        Assert.DoesNotContain(await PrintAsync("exactly10!\n", maximumLineLength: 10), line => line.IsTruncated);
    }

    [Fact]
    public async Task ReportsAnEndlessLineBeforeItEnds()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Prints dots without a line ending, then would wait far longer than this test may run.
        var request = new ProcessRequest(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["/d", "/c", "(for /l %i in (1,1,50) do @<nul set /p=..........) & ping -n 60 127.0.0.1 >nul"])
        {
            MaximumLineLength = 100,
        };

        var result = await new ProcessRunnerService().RunAsync(
            request,
            line =>
            {
                if (line.IsTruncated) cancellation.Cancel();
                return ValueTask.CompletedTask;
            },
            cancellationToken: cancellation.Token);

        Assert.True(result.WasCancelled);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(25), "The oversized line was not reported until the process ended.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<List<ProcessOutputLine>> PrintAsync(string text, int? maximumLineLength)
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "output.txt"), text);
        var lines = new List<ProcessOutputLine>();
        var result = await new ProcessRunnerService().RunAsync(
            new ProcessRequest(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "type", "output.txt"], _root)
            {
                MaximumLineLength = maximumLineLength,
            },
            line =>
            {
                lines.Add(line);
                return ValueTask.CompletedTask;
            });
        Assert.Equal(0, result.ExitCode);
        return lines;
    }
}
