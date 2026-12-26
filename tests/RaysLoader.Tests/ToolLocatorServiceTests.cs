using RaysLoader.Services;
using RaysLoader.Settings;
using System.Diagnostics;

namespace RaysLoader.Tests;

public sealed class ToolLocatorServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> junctions = [];

    [Fact]
    public void ExplicitDataRootUsesItsOwnManagedTools()
    {
        var devSettings = Path.Combine(root, "RaysLoaderDev");
        var toolsDirectory = Path.Combine(devSettings, "tools");
        var ytDlp = CreateExecutable(toolsDirectory, "yt-dlp.exe");
        var ffmpeg = CreateExecutable(toolsDirectory, "ffmpeg.exe");
        var ffprobe = CreateExecutable(toolsDirectory, "ffprobe.exe");

        var tools = new ToolLocatorService(devSettings).Locate(new AppSettings());

        Assert.Equal(ytDlp, tools.YtDlp, ignoreCase: true);
        Assert.Equal(ffmpeg, tools.Ffmpeg, ignoreCase: true);
        Assert.Equal(ffprobe, tools.Ffprobe, ignoreCase: true);
    }

    [Fact]
    public void AcceptsExplicitTrustedExecutable()
    {
        var configured = CreateExecutable(Path.Combine(root, "configured"), "renamed.exe");
        var service = CreateLocator(pathValue: string.Empty);

        var tools = service.Locate(new AppSettings { YtDlpPath = configured });

        Assert.Equal(configured, tools.YtDlp, ignoreCase: true);
    }

    [Fact]
    public void MissingConfiguredExecutableFallsBackToTrustedManagedCandidate()
    {
        var managed = Path.Combine(root, "managed");
        var expected = CreateExecutable(managed, "yt-dlp.exe");
        var service = CreateLocator(string.Empty, managed, Path.Combine(root, "bundled"), Path.Combine(root, "legacy"));

        var tools = service.Locate(new AppSettings { YtDlpPath = Path.Combine(root, "missing.exe") });

        Assert.Equal(expected, tools.YtDlp, ignoreCase: true);
    }

    [Fact]
    public void FindsExecutableInTrustedPathEntry()
    {
        var pathDirectory = Path.Combine(root, "path tools");
        var expected = CreateExecutable(pathDirectory, "yt-dlp.exe");
        var service = CreateLocator(pathDirectory);

        var tools = service.Locate(new AppSettings());

        Assert.Equal(expected, tools.YtDlp, ignoreCase: true);
    }

    [Fact]
    public void FindsJavaScriptRuntimeInTrustedPathEntry()
    {
        var pathDirectory = Path.Combine(root, "node runtime");
        var expected = CreateExecutable(pathDirectory, "node.exe");
        var managed = Path.Combine(root, "managed");
        var service = CreateLocator(pathDirectory, managed, Path.Combine(root, "bundled"), Path.Combine(root, "legacy"));

        var tools = service.Locate(new AppSettings());

        Assert.Equal($"node:{expected}", tools.JavaScriptRuntime, ignoreCase: true);
    }

    [Fact]
    public void FindsGalleryDlInATrustedDirectoryOnly()
    {
        var pathDirectory = Path.Combine(root, "gallery tools");
        var expected = CreateExecutable(pathDirectory, "gallery-dl.exe");
        var link = Path.Combine(root, "gallery-link");
        CreateJunction(link, pathDirectory);

        Assert.Equal(expected, CreateLocator(pathDirectory).Locate(new AppSettings()).GalleryDl, ignoreCase: true);
        Assert.Equal(string.Empty, CreateLocator(link).Locate(new AppSettings()).GalleryDl);
    }

    [Fact]
    public void NamesTheGalleryDlThatWouldBeNext()
    {
        var managed = CreateExecutable(Path.Combine(root, "managed"), "gallery-dl.exe");
        var external = CreateExecutable(Path.Combine(root, "external"), "gallery-dl.exe");
        // The same folder can be on PATH too, which does not make it another copy.
        var path = $"{Path.GetDirectoryName(managed)}{Path.PathSeparator}{Path.GetDirectoryName(external)}";

        var both = new ToolLocatorService([Path.GetDirectoryName(managed)!], () => path).Locate(new AppSettings());
        Assert.Equal((managed, external), (both.GalleryDl, both.GalleryDlFallback));

        var one = new ToolLocatorService([Path.GetDirectoryName(managed)!], () => null).Locate(new AppSettings());
        Assert.Equal((managed, string.Empty), (one.GalleryDl, one.GalleryDlFallback));
    }

    [Fact]
    public void RejectsConfiguredExecutableInsideReparsePointDirectory()
    {
        var target = Path.Combine(root, "target");
        var executable = CreateExecutable(target, "yt-dlp.exe");
        var link = Path.Combine(root, "linked");
        CreateJunction(link, target);
        var trustedFallback = CreateExecutable(Path.Combine(root, "managed"), "yt-dlp.exe");
        var service = CreateLocator(string.Empty, Path.GetDirectoryName(trustedFallback)!, Path.Combine(root, "bundled"), Path.Combine(root, "legacy"));

        var tools = service.Locate(new AppSettings { YtDlpPath = Path.Combine(link, Path.GetFileName(executable)) });

        Assert.Equal(trustedFallback, tools.YtDlp, ignoreCase: true);
        Assert.Single(tools.TrustWarnings);
        Assert.Contains("reparse point", tools.TrustWarnings[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsReparsePointPathEntry()
    {
        var target = Path.Combine(root, "path-target");
        _ = CreateExecutable(target, "yt-dlp.exe");
        var link = Path.Combine(root, "path-link");
        CreateJunction(link, target);
        var managed = Path.Combine(root, "managed");
        var service = CreateLocator(link, managed, Path.Combine(root, "bundled"), Path.Combine(root, "legacy"));

        var tools = service.Locate(new AppSettings());

        Assert.Equal(Path.Combine(managed, "yt-dlp.exe"), tools.YtDlp, ignoreCase: true);
    }

    public void Dispose()
    {
        foreach (var junction in junctions.Where(Directory.Exists)) Directory.Delete(junction);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private ToolLocatorService CreateLocator(string pathValue, params string[] directories)
    {
        if (directories.Length == 0)
            directories = [Path.Combine(root, "managed"), Path.Combine(root, "bundled"), Path.Combine(root, "legacy")];
        return new ToolLocatorService(directories, () => pathValue);
    }

    private static string CreateExecutable(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
        return Path.GetFullPath(path);
    }

    private void CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(link);
        startInfo.ArgumentList.Add(target);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start mklink.");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Could not create test junction: {process.StandardError.ReadToEnd()}");
        junctions.Add(link);
    }
}
