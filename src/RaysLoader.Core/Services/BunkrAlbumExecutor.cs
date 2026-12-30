using RaysLoader.Models;
using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <summary>
/// Reads the file list of one Bunkr album for the queue, which then puts the files in the place of
/// the album. It saves nothing itself, and what the tool prints is never shown or logged.
/// </summary>
public sealed class BunkrAlbumExecutor(IBunkrInspectionService inspections, IUiDispatcher dispatcher) : IDownloadExecutor
{
    public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => ExecuteAsync(task, dispatcher, cancellationToken);

    public async Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken)
    {
        if (task.Request is not { Provider: DownloadProvider.BunkrAlbum, BunkrFile: null } ||
            !Uri.TryCreate(task.Url, UriKind.Absolute, out var url) || BunkrSource.Classify(url).Source is not { Kind: BunkrSourceKind.Album } source)
        {
            throw new BunkrDownloadException("This download does not describe one Bunkr album. Remove it and add the album again.");
        }

        var directory = ResolveDirectory(task.OutputDirectory);
        // The listing of an earlier attempt was not enough, or there would be no other attempt.
        var isRetry = task.StartedAt is not null;
        task.AppendLog("Reading the file list of a Bunkr album with gallery-dl.");
        updates.Enqueue(() =>
        {
            task.StatusText = "Reading album";
            task.IsProgressIndeterminate = true;
            task.CurrentOperation = "Reading the file list. A large album takes minutes.";
            task.StartedAt = DateTimeOffset.UtcNow;
            task.State = DownloadState.Analyzing;
        });

        BunkrInspectionResult result;
        try
        {
            result = await inspections.InspectAsync(source, isRetry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Dropped, because its text can contain a path or the link.
            result = BunkrInspectionResult.Failed(source, BunkrInspectionProblem.ToolError);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (result.Album?.Title is { Length: > 0 } title) updates.Enqueue(() => task.Title = title);
        if (result.Status is BunkrListingStatus.Failed or BunkrListingStatus.Empty) throw new BunkrDownloadException(result.Message + result.RetryAfterText);

        var files = result.Items.OrderBy(item => item.Position).Select(BunkrOriginalFile.TryCreate).OfType<BunkrOriginalFile>().ToArray();
        // Audio, archives and other types are never downloaded, so leaving them out is not a failure.
        // A video or image that cannot be identified or has no original still is one.
        var skipped = result.Items.Count(item => item.Kind is BunkrMediaKind.Unsupported);
        var problems = new List<string>();
        if (result.Status is BunkrListingStatus.Partial) problems.Add($"{result.Message}{result.MissingText}{result.RetryAfterText} Retry reads the album again and adds only what is new.");
        if (result.Items.Count - files.Length - skipped is > 0 and var left)
            problems.Add($"{left} {(left == 1 ? "file was" : "files were")} left out, because {(left == 1 ? "it is" : "they are")} not an available video or image that can be identified.");
        if (files.Length == 0 && skipped > 0)
            problems.Add($"This album has no video or image to download. {skipped} {(skipped == 1 ? "file was" : "files were")} skipped, because only videos and images are downloaded.");
        else if (skipped > 0 && problems.Count > 0)
            problems.Add($"{skipped} {(skipped == 1 ? "file was" : "files were")} also skipped, because {(skipped == 1 ? "it is not a video or image" : "they are not videos or images")}.");

        task.AppendLog($"The album lists {files.Length} {(files.Length == 1 ? "file" : "files")} that can be downloaded.");
        if (skipped > 0) task.AppendLog($"{skipped} {(skipped == 1 ? "file is" : "files are")} not a video or image and {(skipped == 1 ? "was" : "were")} skipped.");
        task.Listing = new BunkrAlbumFiles(files.Select(file => DownloadRequest.ForBunkrFile(file, directory) with
        {
            SubfolderByTitle = task.Request.SubfolderByTitle,
            SubfolderTitle = task.Request.SubfolderByTitle ? result.FolderTitle : string.Empty,
        }).ToArray(), string.Join(' ', problems), skipped);
    }

    private static string ResolveDirectory(string directory)
    {
        try
        {
            return AppPaths.ResolveOutputDirectory(directory);
        }
        catch (FormatException)
        {
            // Dropped, because its text contains the path.
            throw new BunkrDownloadException("The output folder is not valid. Remove this album and add it again with another folder.");
        }
    }
}
