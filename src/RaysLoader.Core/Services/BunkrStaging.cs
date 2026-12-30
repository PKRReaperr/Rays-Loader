using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>Lets tests interfere at the moments when another program could.</summary>
internal sealed record BunkrStagingProbe
{
    /// <summary>The folder at this path has just been created.</summary>
    public Action<string>? FolderCreated { get; init; }

    /// <summary>The checked file at this path could not get a name, and the next one is about to be tried.</summary>
    public Action<string>? NameTaken { get; init; }

    /// <summary>The folder at this path is held, and what is in it is about to be listed and deleted.</summary>
    public Action<string>? Emptying { get; init; }
}

/// <summary>
/// A new folder inside the output folder for one attempt to download one file, so everything in
/// it belongs to that attempt. It sits on the same volume as the finished file, which is renamed
/// into place instead of copied. If something else takes its place, that is neither used nor deleted.
/// </summary>
internal sealed class BunkrStaging
{
    public const string FolderPrefix = ".rays-bunkr-";

    /// <summary>What gallery-dl calls the finished file. The name from the site never reaches it.</summary>
    public const string OriginalName = "original";

    private const string GuardName = ".rays-guard";
    private const int DeleteAttempts = 5;

    private readonly OwnedDirectory _folder;
    private readonly BunkrStagingProbe? _probe;
    private readonly SemaphoreSlim _deletion = new(1, 1);
    private OwnedDirectory.Pin? _pin;
    private DeleteResult? _deleted;
    private volatile bool _isInUse = true;

    private BunkrStaging(Guid owner, OwnedDirectory folder, BunkrStagingProbe? probe)
    {
        Owner = owner;
        _folder = folder;
        _probe = probe;
    }

    /// <summary>The download that this attempt belongs to.</summary>
    public Guid Owner { get; }

    public string Root => _folder.Path;

    /// <summary>The attempt is still running, so its files must be left alone.</summary>
    public bool IsInUse => _isInUse;

    /// <summary>
    /// Has to come before the tool starts. Until <see cref="EndUse"/>, the folder can then not be
    /// moved, replaced or turned into a link, so what the tool writes to it stays in it.
    /// </summary>
    public void BeginUse()
    {
        _pin = Hold();
        _pin.Occupy(GuardName);
        // In this order, because nobody can make it a link any more, but somebody may already have.
        if (IsLink(new DirectoryInfo(Root)) || Contents().Length > 0)
            throw new BunkrDownloadException("Something else changed the temporary folder of this download, so it was not started.");
    }

    /// <summary>Lets go of the folder, so that it can be deleted.</summary>
    public void EndUse()
    {
        _pin?.Dispose();
        _isInUse = false;
    }

    public static BunkrStaging Create(Guid owner, string directory, BunkrStagingProbe? probe = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FolderPrefix + Guid.NewGuid().ToString("N")[..12]);
        return new BunkrStaging(owner, OwnedDirectory.CreateNew(path, probe?.FolderCreated), probe);
    }

    /// <summary>
    /// Moves the finished file to the first free name, if it is all that the tool left and has the
    /// expected size. Neither the folder nor the file can be changed or replaced between these
    /// checks and the move, however many names have to be tried.
    /// </summary>
    public string Publish(long? expectedSize, string directory, string name)
    {
        // Still held since the start, but a link further up in its path can lead somewhere else by now.
        using var pin = Hold();
        using var original = OpenOriginal(expectedSize);
        for (var number = 0; ; number++)
        {
            // The move itself claims the name, so downloads that finish together cannot take the same one.
            var candidate = Path.Combine(directory, ClipWorkspace.NumberedName(name, number));
            if (original.TryMoveTo(candidate)) return candidate;
            _probe?.NameTaken?.Invoke(Path.Combine(Root, OriginalName));
        }
    }

    private OwnedDirectory.Pin Hold() => _folder.TryPin(forDeletion: false, out var pin) is OwnedDirectory.PinResult.Pinned
        ? pin!
        : throw new BunkrDownloadException("The temporary folder of this download was moved or replaced, so nothing was saved.");

    /// <summary>Everything in the folder that the app did not put there itself.</summary>
    private FileSystemInfo[] Contents() => new DirectoryInfo(Root).GetFileSystemInfos().Where(entry => entry.Name != GuardName).ToArray();

    /// <summary>
    /// Deletes the folder. Windows can hold a file briefly after its process ends, so a locked one
    /// is retried for about a second, and calling this again tries again.
    /// </summary>
    public async Task<DeleteResult> DeleteAsync()
    {
        await _deletion.WaitAsync().ConfigureAwait(false);
        try
        {
            for (var attempt = 1; _deleted is null; attempt++)
            {
                try
                {
                    _deleted = Delete();
                    _folder.Dispose();
                    break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (attempt == DeleteAttempts) return DeleteResult.InUse;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt)).ConfigureAwait(false);
            }
            return _deleted.Value;
        }
        finally
        {
            _deletion.Release();
        }
    }

    private DeleteResult Delete()
    {
        var result = _folder.TryPin(forDeletion: true, out var pin);
        // Wherever the folder went, somebody else decided that.
        if (result is not OwnedDirectory.PinResult.Pinned) return result is OwnedDirectory.PinResult.Missing ? DeleteResult.Deleted : DeleteResult.Replaced;
        using (pin) DeleteHeld(pin!, Root);
        return DeleteResult.Deleted;
    }

    /// <summary>Deletes a folder with everything in it. This removes a link itself, and never what it points to.</summary>
    private void DeleteHeld(OwnedDirectory.Pin pin, string path)
    {
        if (!IsLink(new DirectoryInfo(path)))
        {
            // Fails if the folder has just become a link, and prevents that from here on. A new name,
            // because the guard of the transfer can take a moment to disappear.
            var guard = Guid.NewGuid().ToString("N");
            pin.Occupy(guard);
            _probe?.Emptying?.Invoke(path);
            foreach (var entry in new DirectoryInfo(path).GetFileSystemInfos().Where(entry => entry.Name != guard))
            {
                if (entry is DirectoryInfo)
                {
                    using var child = OwnedDirectory.PinForDeletion(entry.FullName);
                    DeleteHeld(child, entry.FullName);
                }
                else entry.Delete();
            }
        }
        pin.DeleteFolder();
    }

    private HeldFile OpenOriginal(long? expectedSize)
    {
        if (Contents() is not [{ Name: OriginalName } entry]) throw Incomplete();

        // From here on only the open file counts, and not what the folder said about it.
        var file = HeldFile.Open(entry.FullName);
        try
        {
            if (!file.IsRegularFile || file.Length == 0) throw Incomplete();
            if (expectedSize is { } size && file.Length != size)
                throw new BunkrDownloadException("The downloaded file does not have the expected size, so it was not saved.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }

        static BunkrDownloadException Incomplete() => new("gallery-dl did not leave exactly one complete file, so nothing was saved.");
    }

    // Not every reparse point: OneDrive marks ordinary files in its folders as one too.
    private static bool IsLink(FileSystemInfo entry) => entry.LinkTarget is not null;

    public enum DeleteResult
    {
        /// <summary>Nothing is left at the path.</summary>
        Deleted,
        /// <summary>Something is still using it.</summary>
        InUse,
        /// <summary>Something else is at the path now, and was left alone.</summary>
        Replaced,
    }
}
