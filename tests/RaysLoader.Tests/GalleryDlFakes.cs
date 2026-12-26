using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;

namespace RaysLoader.Tests;

/// <summary>A tool that is there or not, without an installer.</summary>
internal sealed class FakeGalleryDl(Func<string> tool) : IGalleryDlMaintenanceService
{
    public GalleryDlSnapshot? LastSnapshot { get; set; }
    public string LastMessage
    {
        get
        {
            var message = _message;
            var changing = ChangingAfterRead;
            ChangingAfterRead = null;
            changing?.Invoke();
            return message;
        }
        set => _message = value;
    }

    private string _message = "Not checked";
    public event EventHandler? StateChanged;
    public bool IsObserved => StateChanged is not null;

    /// <summary>Runs once, right after somebody read the message, like an update that ends at that moment.</summary>
    public Action? ChangingAfterRead { get; set; }
    public int Ensured { get; private set; }

    /// <summary>What installing does. Without it, nothing gets installed.</summary>
    public Func<CancellationToken, Task>? Install { get; set; }
    public Func<CancellationToken, Task<GalleryDlSnapshot>> Check { get; set; } = _ => throw new NotSupportedException();
    public Func<CancellationToken, Task<GalleryDlMaintenanceResult>> Update { get; set; } = _ => throw new NotSupportedException();
    public int ActivePauses { get; private set; }

    public string Locate() => tool();

    /// <summary>What an update does that somebody else started.</summary>
    public void Publish(GalleryDlSnapshot snapshot, string message)
    {
        LastSnapshot = snapshot;
        LastMessage = message;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string> EnsureAvailableAsync(CancellationToken cancellationToken = default)
    {
        Ensured++;
        if (Locate().Length == 0 && Install is not null) await Install(cancellationToken);
        return Locate();
    }

    public async Task<GalleryDlSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => LastSnapshot = await Check(cancellationToken);

    /// <summary>The tools that inspections reported as used, in order.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Observed { get; } = new();
    public void ObserveUse(string tool) => Observed.Enqueue(tool);

    public async Task<GalleryDlMaintenanceResult> CheckAndUpdateAsync(CancellationToken cancellationToken = default)
    {
        var result = await Update(cancellationToken);
        LastSnapshot = result.Snapshot;
        return result;
    }

    public Task<GalleryDlMaintenanceResult?> UpdateAtStartupAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<IDisposable> PauseAsync(CancellationToken cancellationToken = default)
    {
        ActivePauses++;
        return Task.FromResult<IDisposable>(new Pause(this));
    }

    public Task ShutDownAsync() => PauseAsync();

    private sealed class Pause(FakeGalleryDl owner) : IDisposable
    {
        public void Dispose() => owner.ActivePauses--;
    }
}

/// <summary>Holds every UI update until the test runs it, like a busy UI thread.</summary>
internal sealed class HeldUi : IUiDispatcher
{
    private readonly ConcurrentQueue<Action> _pending = new();
    public bool IsShutDown { get; set; }

    public void Enqueue(Action action)
    {
        if (IsShutDown) throw new UiDispatcherShutdownException();
        _pending.Enqueue(action);
    }

    public void RunPending()
    {
        while (_pending.TryDequeue(out var action)) action();
    }
}

/// <summary>
/// The release pages of an invented Codeberg, without a network. The executable is a text that
/// <see cref="FakeGalleryDlProcesses"/> can "run".
/// </summary>
internal sealed class FakeCodeberg : HttpMessageHandler
{
    public const string Latest = "https://codeberg.org/api/v1/repos/mikf/gallery-dl/releases/latest";
    public const string ExeUuid = "11111111-2222-4333-8444-555555555555";
    public const string SumsUuid = "66666666-7777-4888-8999-aaaaaaaaaaaa";

    private readonly Dictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> _answers = [];

    public FakeCodeberg(string version = "1.32.23") => Publish(version);

    public ConcurrentQueue<string> Requests { get; } = new();
    public string ExeUrl { get; private set; } = string.Empty;
    public string SumsUrl { get; private set; } = string.Empty;
    public byte[] Executable { get; private set; } = [];
    public JsonObject Release { get; private set; } = [];

    public int Count(string url) => Requests.Count(request => request == url);

    /// <param name="reports">What the executable says that it is, when that is not the version of the release.</param>
    public void Publish(string version, string? reports = null)
    {
        Executable = FakeGalleryDlProcesses.Program(reports ?? version);
        ExeUrl = $"https://codeberg.org/mikf/gallery-dl/releases/download/v{version}/gallery-dl.exe";
        SumsUrl = $"https://codeberg.org/mikf/gallery-dl/releases/download/v{version}/SHA256SUMS";
        var sums = $"{new string('0', 64)}  gallery-dl.bin\n{Hash(Executable)}  gallery-dl.exe\n";
        Release = new JsonObject
        {
            ["tag_name"] = $"v{version}",
            ["html_url"] = $"https://codeberg.org/mikf/gallery-dl/releases/tag/v{version}",
            ["draft"] = false,
            ["prerelease"] = false,
            ["assets"] = new JsonArray(
                Asset("gallery-dl.bin", 10, $"https://codeberg.org/mikf/gallery-dl/releases/download/v{version}/gallery-dl.bin", Guid.NewGuid().ToString()),
                Asset("gallery-dl.exe", Executable.Length, ExeUrl, ExeUuid),
                Asset("gallery-dl.exe.sig", 10, ExeUrl + ".sig", Guid.NewGuid().ToString()),
                Asset("SHA256SUMS", sums.Length, SumsUrl, SumsUuid)),
        };
        Answer(Latest, () => Text(Release.ToJsonString()));
        Answer(ExeUrl, () => Bytes(Executable));
        Answer(SumsUrl, () => Text(sums));
    }

    public JsonObject AssetOf(string name) => Release["assets"]!.AsArray().Select(asset => asset!.AsObject()).First(asset => (string?)asset["name"] == name);

    public static JsonObject Asset(string name, long size, string url, string uuid) =>
        new() { ["name"] = name, ["size"] = size, ["uuid"] = uuid, ["browser_download_url"] = url };

    public void Answer(string url, Func<HttpResponseMessage> answer) => _answers[url] = _ => Task.FromResult(answer());
    public void Answer(string url, Func<CancellationToken, Task<HttpResponseMessage>> answer) => _answers[url] = answer;
    public void AnswerSums(string text) => Answer(SumsUrl, () => Text(text));
    public void Redirect(string from, string to) => Answer(from, () => new HttpResponseMessage(HttpStatusCode.SeeOther) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } });

    /// <summary>Holds an answer back until the result is completed or the request is cancelled.</summary>
    public (Task Asked, TaskCompletionSource Allow) Hold(string url)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = _answers[url];
        Answer(url, async token =>
        {
            asked.TrySetResult();
            await allow.Task.WaitAsync(token);
            return await answer(token);
        });
        return (asked.Task, allow);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var url = request.RequestUri!.AbsoluteUri;
        Requests.Enqueue(url);
        return _answers.TryGetValue(url, out var answer) ? answer(cancellationToken) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
    public static HttpResponseMessage Text(string text) => Bytes(Encoding.UTF8.GetBytes(text));
    public static HttpResponseMessage Bytes(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    /// <summary>Does not announce how long it is.</summary>
    public static HttpResponseMessage Streamed(Stream stream)
    {
        var content = new StreamContent(stream);
        // Otherwise it is read from the stream.
        content.Headers.ContentLength = null;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}

/// <summary>A response without an end, so that only a limit can stop it.</summary>
internal sealed class EndlessStream : Stream
{
    // A failing test must end too.
    private const long Maximum = 64 * 1024 * 1024;

    public long Delivered { get; private set; }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        Delivered += count;
        if (Delivered > Maximum) throw new InvalidOperationException("Nothing stopped the response.");
        buffer.AsSpan(offset, count).Fill((byte)' ');
        return count;
    }
}

/// <summary>Delivers a little and then nothing until it is cancelled.</summary>
internal sealed class StalledStream(byte[] beginning) : MemoryStream(beginning)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = Read(buffer.Span);
        if (read == 0) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return read;
    }
}

/// <summary>Runs the invented executables. What one of them answers depends on the bytes on the disk, as it would for real ones.</summary>
internal sealed class FakeGalleryDlProcesses : IProcessRunnerService
{
    private const string Prefix = "MZ gallery-dl ";

    public ConcurrentQueue<ProcessRequest> Requests { get; } = new();
    public IEnumerable<string> Names => Requests.Select(request => Path.GetFileName(request.FileName));

    /// <summary>Runs before the answer.</summary>
    public Func<string, CancellationToken, Task> Starting { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>What is not a question for the version, such as an inspection.</summary>
    public Func<ProcessRequest, Func<ProcessOutputLine, ValueTask>, CancellationToken, Task<ProcessRunResult>>? Other { get; set; }

    public static byte[] Program(string version) => Encoding.UTF8.GetBytes(Prefix + version);

    public async Task<ProcessRunResult> RunAsync(
        ProcessRequest request, Func<ProcessOutputLine, ValueTask> onOutput, Action<int>? onStarted = null, CancellationToken cancellationToken = default)
    {
        Requests.Enqueue(request);
        if (!request.Arguments.SequenceEqual(["--config-ignore", "--version"]))
            return Other is null ? throw new InvalidOperationException("An unexpected process was started.") : await Other(request, onOutput, cancellationToken);

        try
        {
            await Starting(request.FileName, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return new ProcessRunResult(-1, true);
        }

        string content;
        // The real one opens itself too, and like most programs it does not expect that somebody can move it.
        using (var reader = new StreamReader(new FileStream(request.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) content = reader.ReadToEnd();
        if (!content.StartsWith(Prefix, StringComparison.Ordinal)) return new ProcessRunResult(1, false);
        await onOutput(new ProcessOutputLine("[noise]", true, default));
        await onOutput(new ProcessOutputLine(content[Prefix.Length..], false, default));
        return new ProcessRunResult(0, false);
    }
}
