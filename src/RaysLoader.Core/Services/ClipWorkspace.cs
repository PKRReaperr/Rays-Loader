using System.Text.RegularExpressions;

namespace RaysLoader.Services;

/// <summary>
/// A private folder inside the clip's final folder that holds one clip's files until they are
/// finished. Only one download ever uses it, so everything in it belongs to that
/// download: identical clips never share a file, and cleanup never has to guess.
/// All attempts that use it write the same files. A retry that would write different ones
/// gets a new folder, so a finished clip can never pick up what another attempt left.
/// It sits on the same volume as the final folder, so a finished clip is renamed
/// into place instead of copied.
/// </summary>
internal sealed partial class ClipWorkspace
{
    public const string FolderPrefix = ".rays-clip-";
    private const int MaxFileNameLength = 255;
    private const int DeleteAttempts = 5;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    // yt-dlp names these after the media file. Unlike other files it leaves beside a
    // full source, they are useful with the clip, so they take the clip's name.
    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".vtt", ".ass", ".ssa", ".lrc", ".ttml", ".srv1", ".srv2", ".srv3", ".json3",
        ".jpg", ".jpeg", ".png", ".webp", ".json", ".description",
    };

    // Like sidecars, yt-dlp writes these because the user asked for them, not because temporary files are kept.
    private static readonly HashSet<string> OtherRequestedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".url", ".webloc", ".desktop", ".xml" };

    private readonly SemaphoreSlim _deletion = new(1, 1);
    private readonly ClipOutputPlan _plan;
    private readonly HashSet<string> _trimFiles = new(StringComparer.OrdinalIgnoreCase);
    // What earlier attempts left here, with the time each file was written. yt-dlp writing
    // one again makes it a file of the current attempt.
    private readonly Dictionary<string, DateTime> _earlierFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _completeSources = new(StringComparer.OrdinalIgnoreCase);
    // The media files each attempt wrote or continued with: the source, and what it was made from.
    private readonly List<HashSet<string>> _attempts = [];
    // Of those, the ones yt-dlp only needs until the source is made from them.
    private readonly HashSet<string> _intermediates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reported = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sidecars = new(StringComparer.OrdinalIgnoreCase);
    // What yt-dlp said the current attempt is going to write.
    private readonly List<AnnouncedMedia> _announced = [];
    private string? _source;
    private bool _hasKeptMedia;
    private volatile bool _isInUse;

    private ClipWorkspace(ClipOutputPlan plan, string root)
    {
        _plan = plan;
        Root = root;
    }

    public string Root { get; }

    /// <summary>
    /// A run is working here. Its process can release a file and still need it later, so
    /// that a file can be deleted never means that the run is finished with it.
    /// </summary>
    public bool IsInUse => _isInUse;

    /// <summary>The latest attempt was asked to keep complete sources, also when their clip is never finished.</summary>
    public bool KeepsSource { get; private set; }

    public bool IsEmpty => !Directory.Exists(Root) || !Directory.EnumerateFileSystemEntries(Root).Any();

    /// <summary>Picks a folder name that is not in use. The folder is created by <see cref="Prepare"/>.</summary>
    public static ClipWorkspace Create(ClipOutputPlan plan)
    {
        string root;
        // Kept short because the media title already uses most of the path length Windows allows.
        do root = Path.Combine(plan.Directory, FolderPrefix + Guid.NewGuid().ToString("N")[..8]);
        while (Path.Exists(root));
        return new ClipWorkspace(plan, root);
    }

    public bool CanContinueWith(ClipOutputPlan plan) => plan.ProducesTheSameFilesAs(_plan);

    /// <summary>Gives everything in the folder to a run, until <see cref="EndUse"/>.</summary>
    public void BeginUse() => _isInUse = true;

    /// <summary>Creates the folder, and remembers what is in it already.</summary>
    public void Prepare(bool keepSource)
    {
        Directory.CreateDirectory(Root);
        _earlierFiles.Clear();
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) _earlierFiles[file] = File.GetLastWriteTimeUtc(file);
        _hasKeptMedia |= KeepsSource;
        KeepsSource = keepSource;
        _attempts.Add(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        _announced.Clear();
    }

    /// <summary>yt-dlp is about to download this media. Only files that are then found in the folder count.</summary>
    public void MediaAnnounced(AnnouncedMedia media)
    {
        _announced.Add(media);
        _sidecars.UnionWith(media.Sidecars);
    }

    /// <summary>yt-dlp mentioned a media file in a message. It does not in quiet mode, so nothing depends on this alone.</summary>
    public void MediaNamed(string path) => _attempts[^1].Add(Path.GetFullPath(path, Root));

    /// <summary>
    /// yt-dlp finished this media file. It can report several, so it is only certain which one
    /// is the source once yt-dlp has ended well. A file outside the folder is not this clip's.
    /// </summary>
    public void MediaReported(string path)
    {
        var file = Path.GetFullPath(path, Root);
        if (!Contains(file)) return;
        MediaNamed(file);
        _reported.Add(file);
    }

    /// <summary>
    /// yt-dlp has ended, however it did. What it announced is compared with what is in the
    /// folder, so that this also knows the media of an attempt that was stopped at any moment.
    /// </summary>
    public void ProcessEnded()
    {
        var media = _attempts[^1];
        foreach (var file in Directory.Exists(Root) ? Directory.GetFiles(Root, "*", SearchOption.AllDirectories) : [])
        {
            if (UnfinishedFileRegex().IsMatch(Path.GetFileName(file)) || IsRequested(file)) continue;
            if (_announced.Any(announced => announced.Names(file))) _intermediates.Add(file);
            else if (IsUnchanged(file) || !_announced.Any(announced => announced.CanBecome(file))) continue;
            media.Add(file);
        }
        // A merge that was announced but never finished must not make its streams part of a later source.
        media.RemoveWhere(file => !File.Exists(file));
    }

    /// <summary>The source has been downloaded completely, so it is worth keeping when the user asked for that.</summary>
    public void SourceCompleted(string source)
    {
        _source = source;
        _completeSources.Add(source);
        MediaNamed(source);
    }

    /// <summary>The run and its processes have ended.</summary>
    public void EndUse() => _isInUse = false;

    /// <summary>
    /// Picks the file for one FFmpeg run to write. A source can have any name, so this is a
    /// new one that nothing here uses. It is remembered, because it is never a finished
    /// file: a clip is only complete once it has been published.
    /// </summary>
    public string NewTrimFile(string extension)
    {
        string file;
        do file = Path.Combine(Root, Guid.NewGuid().ToString("N")[..8] + extension);
        while (Path.Exists(file));
        _trimFiles.Add(file);
        return file;
    }

    public bool Contains(string path) =>
        Path.GetFullPath(path).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Moves a finished clip to where its download belongs, under the first free name.</summary>
    public string PublishClip(string clip, string download, string fileName) =>
        MoveToFreeName(clip, _plan.FinalDirectoryFor(Root, download), fileName);

    /// <summary>
    /// Moves everything else that finished (subtitles, thumbnails, preserved media) beside
    /// the clip and names it after the clip. Unfinished files, and sources that are not
    /// kept, stay behind for deletion.
    /// </summary>
    /// <param name="clip">The published clip.</param>
    /// <param name="downloadStem">The start of the names yt-dlp gave this download's files.</param>
    /// <returns>The number of files that were moved.</returns>
    public int PublishRemaining(string? clip, string downloadStem)
    {
        var published = 0;
        // The same template can give another name later, for example after a title changed.
        var hasNewName = _source is not null && !_earlierFiles.Keys.Any(file => IsNamedAfter(file, _source));
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).ToArray())
        {
            var name = Path.GetFileName(file);
            if (UnfinishedFileRegex().IsMatch(name) || _trimFiles.Contains(file)) continue;
            // Of every attempt: a retry can get another container, and so a second source under the same name.
            if (!KeepsSource && (_completeSources.Contains(file) || IsLeftover(file))) continue;
            if (IsUnchanged(file) && (hasNewName || (_hasKeptMedia && !KeepsSource && !IsRequested(file)))) continue;
            if (clip is not null && name.StartsWith(downloadStem + ".", StringComparison.Ordinal))
            {
                var rest = name[downloadStem.Length..];
                if (rest.StartsWith(YtDlpArgumentBuilder.FullSourceMarker + ".", StringComparison.Ordinal) && SidecarExtensions.Contains(Path.GetExtension(name)))
                    rest = rest[YtDlpArgumentBuilder.FullSourceMarker.Length..];
                name = Path.GetFileNameWithoutExtension(clip) + rest;
            }
            MoveToFreeName(file, _plan.FinalDirectoryFor(Root, file), name);
            published++;
        }
        return published;
    }

    private static bool IsNamedAfter(string file, string source) =>
        Path.GetFileName(file).StartsWith(Path.GetFileNameWithoutExtension(source) + ".", StringComparison.Ordinal);

    /// <summary>An earlier attempt left this file, and the current one has not written it again.</summary>
    private bool IsUnchanged(string file) => _earlierFiles.TryGetValue(file, out var written) && File.GetLastWriteTimeUtc(file) == written;

    /// <summary>
    /// Media that a stopped attempt left: either only attempts for another source used it, or
    /// the source was made from it and yt-dlp did not get to delete it. A file that no
    /// attempt is known to have used is never a leftover, because it could be anything.
    /// </summary>
    private bool IsLeftover(string file)
    {
        var attempts = _attempts.Where(attempt => attempt.Contains(file)).ToArray();
        if (_source is null || attempts.Length == 0 || IsRequested(file)) return false;
        return !attempts.Any(attempt => attempt.Contains(_source)) || (!_plan.KeepsStreams && _intermediates.Contains(file) && !_reported.Contains(file));
    }

    /// <summary>The user asked for this file itself. Other media is only here because temporary files are kept.</summary>
    private bool IsRequested(string file) => _sidecars.Contains(file) ||
        SidecarExtensions.Contains(Path.GetExtension(file)) || OtherRequestedExtensions.Contains(Path.GetExtension(file));

    /// <summary>
    /// Deletes the folder, after moving out the complete sources that are to be kept. Windows can
    /// hold a file briefly after its process ends, so a locked file is retried for about a
    /// second. Returns false when something is still in use; calling it again tries again.
    /// </summary>
    /// <param name="keepSource">Replaces <see cref="KeepsSource"/> when the setting has changed since the last run here.</param>
    public async Task<bool> DeleteAsync(bool? keepSource = null)
    {
        await _deletion.WaitAsync().ConfigureAwait(false);
        try
        {
            KeepsSource = keepSource ?? KeepsSource;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    foreach (var source in _completeSources.Union(_reported, StringComparer.OrdinalIgnoreCase).Where(source => KeepsSource && File.Exists(source)))
                        MoveToFreeName(source, _plan.FinalDirectoryFor(Root, source), Path.GetFileName(source));
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (attempt == DeleteAttempts) return false;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt)).ConfigureAwait(false);
            }
        }
        finally
        {
            _deletion.Release();
        }
    }

    /// <summary>
    /// Moves a file into a folder without ever replacing one that is there: "Name.mp4",
    /// then "Name (1).mp4", "Name (2).mp4", and so on. The move itself claims the name,
    /// so clips that finish at the same moment cannot take the same one.
    /// </summary>
    internal static string MoveToFreeName(string file, string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        for (var number = 0; ; number++)
        {
            var candidate = Path.Combine(directory, NumberedName(fileName, number));
            try
            {
                File.Move(file, candidate, overwrite: false);
                return candidate;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && IsNameTaken(exception, candidate))
            {
            }
        }
    }

    /// <summary>Adds the number before the extension, shortening the name when Windows would reject its length.</summary>
    internal static string NumberedName(string fileName, int number)
    {
        var extension = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var suffix = number == 0 ? string.Empty : $" ({number})";
        var room = Math.Max(1, MaxFileNameLength - suffix.Length - extension.Length);
        if (stem.Length > room)
        {
            // Never leave half of a surrogate pair, such as part of an emoji, at the end.
            if (char.IsHighSurrogate(stem[room - 1]) && room > 1) room--;
            stem = stem[..room].TrimEnd(' ', '.');
        }
        return stem + suffix + extension;
    }

    private static bool IsNameTaken(Exception exception, string path) =>
        (exception.HResult & 0xFFFF) is ErrorFileExists or ErrorAlreadyExists || Path.Exists(path);

    [GeneratedRegex(@"\.(part|ytdl)$|\.part-Frag\d+|\.temp\.[^.]+$", RegexOptions.IgnoreCase)]
    private static partial Regex UnfinishedFileRegex();
}
