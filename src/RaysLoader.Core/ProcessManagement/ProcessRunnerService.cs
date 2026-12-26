using System.Diagnostics;

namespace RaysLoader.ProcessManagement;

public sealed record ProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? Environment = null)
{
    /// <summary>
    /// Null reads lines of any length. Otherwise a longer line is cut to this many characters and
    /// reported as soon as it passes the limit, and the rest of it is read without being kept.
    /// </summary>
    public int? MaximumLineLength { get; init; }
}

public sealed record ProcessOutputLine(string Text, bool IsError, DateTimeOffset Timestamp)
{
    public bool IsTruncated { get; init; }
}

public sealed record ProcessRunResult(int ExitCode, bool WasCancelled);

public interface IProcessRunnerService
{
    Task<ProcessRunResult> RunAsync(
        ProcessRequest request,
        Func<ProcessOutputLine, ValueTask> onOutput,
        Action<int>? onStarted = null,
        CancellationToken cancellationToken = default);
}

public sealed class ProcessRunnerService : IProcessRunnerService
{
    public async Task<ProcessRunResult> RunAsync(
        ProcessRequest request,
        Func<ProcessOutputLine, ValueTask> onOutput,
        Action<int>? onStarted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onOutput);

        using var process = new Process
        {
            StartInfo = CreateStartInfo(request),
            EnableRaisingEvents = true,
        };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Could not start '{request.FileName}'.");
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new ProcessLaunchException($"Ray's Loader could not start '{request.FileName}'.", exception);
        }

        // yt-dlp starts FFmpeg after this point, so its children inherit the job.
        ChildProcessJob.TryAssign(process);
        onStarted?.Invoke(process.Id);
        // Keep draining redirected pipes while cancellation tears down the process.
        // Cancelling these readers first can lose the final diagnostic lines or
        // surface a reader cancellation instead of the intended process result.
        var stdoutTask = ReadStreamAsync(process.StandardOutput, false, request.MaximumLineLength, onOutput, CancellationToken.None);
        var stderrTask = ReadStreamAsync(process.StandardError, true, request.MaximumLineLength, onOutput, CancellationToken.None);
        var cancelled = false;

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            TryKillProcessTree(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return new ProcessRunResult(process.ExitCode, cancelled);
    }

    private static ProcessStartInfo CreateStartInfo(ProcessRequest request)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (request.Environment is not null)
        {
            foreach (var item in request.Environment)
            {
                startInfo.Environment[item.Key] = item.Value;
            }
        }

        return startInfo;
    }

    private static async Task ReadStreamAsync(
        StreamReader reader,
        bool isError,
        int? maximumLineLength,
        Func<ProcessOutputLine, ValueTask> onOutput,
        CancellationToken cancellationToken)
    {
        if (maximumLineLength is { } maximum)
        {
            await ReadLimitedLinesAsync(reader, isError, maximum, onOutput, cancellationToken).ConfigureAwait(false);
            return;
        }

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            await onOutput(new ProcessOutputLine(line, isError, DateTimeOffset.Now)).ConfigureAwait(false);
        }
    }

    /// <summary>Splits lines as <see cref="StreamReader.ReadLineAsync()"/> does, but never holds more than the limit.</summary>
    private static async Task ReadLimitedLinesAsync(
        StreamReader reader,
        bool isError,
        int maximum,
        Func<ProcessOutputLine, ValueTask> onOutput,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var line = new System.Text.StringBuilder();
        var truncated = false;
        var afterCarriageReturn = false;

        ValueTask ReportAsync() =>
            onOutput(new ProcessOutputLine(line.ToString(), isError, DateTimeOffset.Now) { IsTruncated = truncated });

        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            for (var index = 0; index < count; index++)
            {
                var character = buffer[index];
                var completesLineEnding = afterCarriageReturn && character == '\n';
                afterCarriageReturn = character == '\r';
                if (completesLineEnding) continue;

                if (character is '\r' or '\n')
                {
                    // A truncated line was already reported when it passed the limit.
                    if (!truncated) await ReportAsync().ConfigureAwait(false);
                    line.Clear();
                    truncated = false;
                }
                else if (line.Length < maximum)
                {
                    line.Append(character);
                }
                else if (!truncated)
                {
                    truncated = true;
                    await ReportAsync().ConfigureAwait(false);
                }
            }
        }

        if (line.Length > 0 && !truncated) await ReportAsync().ConfigureAwait(false);
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process exited between the checks.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The process is already inaccessible; WaitForExit will settle the final state.
        }
    }
}

public sealed class ProcessLaunchException(string message, Exception innerException) : Exception(message, innerException);
