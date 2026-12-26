using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>Gives every download to the backend that its request names, and to no other.</summary>
public sealed class DownloadExecutorRouter(IDownloadExecutor ytDlp, IDownloadExecutor bunkr, IDownloadExecutor bunkrAlbums) : IDownloadExecutor
{
    public async Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) =>
        await FindOwner(task).ExecuteAsync(task, cancellationToken).ConfigureAwait(false);

    public async Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken) =>
        await FindOwner(task).ExecuteAsync(task, updates, cancellationToken).ConfigureAwait(false);

    // A request that nobody runs has left no files either.
    public Task DiscardAsync(DownloadTask task) => TryFindOwner(task)?.DiscardAsync(task) ?? Task.CompletedTask;

    public async Task<IReadOnlyList<string>> DiscardAllAsync()
    {
        // Both are asked, also when one of them fails.
        var left = await Task.WhenAll(DiscardAllAsync(ytDlp), DiscardAllAsync(bunkr)).ConfigureAwait(false);
        return [.. left[0], .. left[1]];
    }

    private static async Task<IReadOnlyList<string>> DiscardAllAsync(IDownloadExecutor executor) =>
        await executor.DiscardAllAsync().ConfigureAwait(false);

    private IDownloadExecutor FindOwner(DownloadTask task) =>
        TryFindOwner(task) ?? throw new NotSupportedException("This download does not say correctly which tool it needs. Remove it and add it again.");

    private IDownloadExecutor? TryFindOwner(DownloadTask task) => task.Request switch
    {
        // Bunkr details without their provider are a mistake that yt-dlp must not be asked to guess about.
        { Provider: DownloadProvider.YtDlp, BunkrFile: null } => ytDlp,
        { Provider: DownloadProvider.Bunkr } => bunkr,
        // It keeps no files, so it is not asked to discard any above.
        { Provider: DownloadProvider.BunkrAlbum, BunkrFile: null } => bunkrAlbums,
        _ => null,
    };
}
