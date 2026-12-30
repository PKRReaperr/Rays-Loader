using RaysLoader.Services;
using static RaysLoader.Services.OwnedDirectory;
using File = System.IO.File;

namespace RaysLoader.Tests;

public sealed class OwnedDirectoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "RaysLoaderTests", Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public OwnedDirectoryTests()
    {
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "owned");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AnExistingFolderIsNeverTakenOver()
    {
        Directory.CreateDirectory(_path);

        var failure = Assert.Throws<IOException>(() => CreateNew(_path));

        Assert.DoesNotContain(_root, failure.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(_path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderCannotBeReplacedWhileItIsPinned(bool forDeletion)
    {
        using var folder = CreateNew(_path);

        Assert.Equal(PinResult.Pinned, folder.TryPin(forDeletion, out var pin));
        using (pin)
        {
            Assert.ThrowsAny<IOException>(() => Directory.Move(_path, _path + "-moved"));
            Assert.ThrowsAny<IOException>(() => Directory.Delete(_path));
            File.WriteAllText(Path.Combine(_path, "file"), "still usable");
        }

        Directory.Move(_path, _path + "-moved");
        Assert.Equal(PinResult.Missing, folder.TryPin(forDeletion, out _));
        Directory.CreateDirectory(_path);
        Assert.Equal(PinResult.Replaced, folder.TryPin(forDeletion, out _));
        Directory.Delete(_path);
        Directory.Move(_path + "-moved", _path);
        Assert.Equal(PinResult.Pinned, folder.TryPin(forDeletion, out pin));
        pin!.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderThatIsReplacedAsSoonAsItExistsIsStillRecognized(bool forDeletion)
    {
        using var folder = CreateNew(_path, path =>
        {
            Directory.Move(path, path + "-moved");
            Directory.CreateDirectory(path);
        });

        Assert.Equal(PinResult.Replaced, folder.TryPin(forDeletion, out var pin));
        Assert.Null(pin);
        Directory.Delete(_path);
        Directory.Move(_path + "-moved", _path);
        Assert.Equal(PinResult.Pinned, folder.TryPin(forDeletion, out pin));
        pin!.Dispose();
    }

    [Fact]
    public void AnOccupiedFolderCannotBeEmptiedUntilItIsReleased()
    {
        using var folder = CreateNew(_path);
        folder.TryPin(forDeletion: false, out var pin);
        using (pin)
        {
            pin!.Occupy("occupant");
            var file = Assert.Single(Directory.GetFileSystemEntries(_path));

            Assert.Equal(Path.Combine(_path, "occupant"), file);
            Assert.ThrowsAny<IOException>(() => File.Delete(file));
            Assert.ThrowsAny<IOException>(() => File.Move(file, file + "-moved"));
            Assert.ThrowsAny<IOException>(() => Directory.Delete(_path, recursive: true));
        }

        Assert.Empty(Directory.GetFileSystemEntries(_path));
    }

    [Fact]
    public void AFolderThatBecameALinkIsNotOccupiedAndOnlyTheLinkIsDeleted()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "file"), "keep");
        using var folder = CreateNew(_path);
        folder.TryPin(forDeletion: true, out var pin);
        using (pin)
        {
            Assert.Equal(0, BunkrDownloadExecutorTests.TurnIntoJunction(_path, elsewhere));

            Assert.Throws<IOException>(() => pin!.Occupy("occupant"));
            pin!.DeleteFolder();
        }
        folder.Dispose();

        Assert.False(Directory.Exists(_path));
        Assert.Equal("file", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(elsewhere))));
    }

    [Fact]
    public void OnlyAnEmptyFolderIsDeleted()
    {
        using var folder = CreateNew(_path);
        var file = Path.Combine(_path, "file");
        File.WriteAllText(file, "added meanwhile");

        folder.TryPin(forDeletion: true, out var pin);
        using (pin)
        {
            Assert.Throws<IOException>(pin!.DeleteFolder);
            Assert.True(File.Exists(file));
            File.Delete(file);
            pin.DeleteFolder();
        }
        folder.Dispose();

        Assert.False(Directory.Exists(_path));
    }
}
