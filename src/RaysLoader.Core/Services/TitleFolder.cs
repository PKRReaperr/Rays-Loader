using System.Text.RegularExpressions;
using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>
/// The optional folder, named after what is downloaded, inside the output folder of a request. Titles
/// are untrusted: whatever one contains, the folder is one plain name directly in the output folder.
/// Requests keep the output folder and the title apart, so a retry never adds a second folder.
/// </summary>
internal sealed class TitleFolder
{
    private const string Fallback = "Untitled";
    // Leaves room for the file name, which often repeats the title, within the path length that yt-dlp can use.
    private const int MaximumLength = 80;
    private const string Field = "rays_folder";
    // yt-dlp never sets this one, so a template always uses the text that is given in place of it.
    private const string MissingField = "rays_none";
    private const string ChapterTemplate = "%(title)s - %(section_number)03d %(section_title)s [%(id)s].%(ext)s";

    // yt-dlp applies the same rules to titles that only it knows, so they have to mean the same in Python.
    private static readonly Rule[] Characters =
    [
        new(@"[\s\x00-\x1f\x7f-\x9f]+", " "),
        // Invisible, or reordering the text around them.
        new(@"[\u00ad\u061c\u200b-\u200f\u2028-\u202e\u2060-\u206f\ufeff]+", ""),
        new(@"[<>:""/\\|?*]", "_"),
    ];

    private static readonly Rule Length = new($@"(?<=\A.{{{MaximumLength}}}).+", "");

    private static readonly Rule[] Ends =
    [
        // Windows drops dots and spaces at the end. This also leaves nothing of "." and "..".
        new(@"\A\s+|[\s.]+\Z", ""),
        new(@"\A\Z", Fallback),
        // Windows opens a device for these names, whatever follows the first dot.
        new(@"\A(?=(?i:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9\u00b9\u00b2\u00b3])\s*(?:\.|\Z))", "_"),
    ];

    private readonly string _template;
    private readonly bool _isKnown;

    private TitleFolder(string template, bool isKnown, IReadOnlyList<string> metadataArguments)
    {
        _template = template;
        _isKnown = isKnown;
        MetadataArguments = metadataArguments;
    }

    /// <summary>What yt-dlp needs to find the title itself. After the user's arguments, so that those cannot make the name unsafe.</summary>
    public IReadOnlyList<string> MetadataArguments { get; }

    /// <summary>Turns a title into one plain Windows folder name.</summary>
    public static string CreateName(string? title)
    {
        var name = Characters.Aggregate(title ?? string.Empty, Apply);
        return Ends.Aggregate(BunkrListingParser.Shorten(name, MaximumLength), Apply);
    }

    /// <summary>The name of the folder of a request whose title is known, or null when it has none.</summary>
    public static string? NameOf(DownloadRequest request) => request.SubfolderByTitle ? CreateName(request.SubfolderTitle) : null;

    /// <summary>
    /// The folder for yt-dlp, or null without one. An -o in the advanced arguments that names the media, or a
    /// full path as the file name template, decides everything about the path, so neither gets another folder.
    /// A -P only replaces the output folder, and the title folder is then in that one.
    /// </summary>
    public static TitleFolder? For(DownloadRequest request, AdvancedArguments advanced)
    {
        if (!request.SubfolderByTitle || ClipOutputPlan.NamesMedia(advanced)) return null;
        if (!request.Trim.Enabled && (Path.IsPathRooted(request.FilenameTemplate) || request.FilenameTemplate.StartsWith('~'))) return null;

        string? home;
        try
        {
            home = ClipOutputPlan.HomeFolder(request, advanced);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // yt-dlp cannot use it either, and says so.
            home = null;
        }

        if (request.SubfolderTitle.Length > 0)
        {
            var name = CreateName(request.SubfolderTitle);
            return new TitleFolder(Escape(home is null ? name : FindFree(home, name)), isKnown: true, []);
        }

        // The title of the playlist, or its ID without one, and otherwise the title of the video.
        var arguments = new List<string> { "--parse-metadata", $@"%(playlist,title|{Fallback})s:(?P<{Field}>[\s\S]+)" };
        // Shorter names first, because the name that one is changed to can be the next one.
        var links = home is null ? [] : FindLinks(home).OrderBy(name => name.Length).Select(name => new Rule($@"(?i)\A{Regex.Escape(name)}\Z", name + "_"));
        foreach (var rule in Characters.Append(Length).Concat(Ends).Concat(links)) arguments.AddRange(["--replace-in-metadata", Field, rule.Pattern, rule.Replacement]);
        return new TitleFolder($"%({Field}|{Fallback})s", isKnown: false, arguments);
    }

    /// <summary>Puts a file name template in the folder.</summary>
    public string Prefix(string template) => $"{_template}/{template}";

    /// <summary>Separate chapters have a name of their own in yt-dlp, which would leave them outside.</summary>
    public string PrefixedChapterTemplate => Prefix(ChapterTemplate);

    /// <summary>The -o options for a download that is not a clip.</summary>
    public IReadOnlyList<string> BuildOutputOptions(string template)
    {
        List<string> options = ["-o", Prefix(template), "-o", "chapter:" + PrefixedChapterTemplate];
        // yt-dlp writes the files about a playlist itself before it applies any rule to a title. Without
        // a title that was checked here, they stay in the output folder, where nothing can lead out of it.
        if (!_isKnown) options.AddRange(["-o", "pl_video,pl_thumbnail,pl_description,pl_infojson:" + template]);
        return options;
    }

    /// <summary>
    /// Creates the folder of a request in an existing folder, if it is not there yet, and keeps it from being
    /// moved or turned into a link until the result is disposed.
    /// </summary>
    /// <exception cref="IOException">The folder cannot be used.</exception>
    public static Held Open(string directory, DownloadRequest request)
    {
        var path = Path.Combine(directory, FindFree(directory, CreateName(request.SubfolderTitle)));
        Directory.CreateDirectory(path);
        var pin = OwnedDirectory.PinExisting(path);
        try
        {
            pin.Occupy(".rays-guard-" + Guid.NewGuid().ToString("N")[..12]);
            // In this order, because nobody can make it a link any more, but somebody may just have.
            if (IsLink(new DirectoryInfo(path))) throw new IOException("The folder was replaced by a link.");
            return new Held(path, pin);
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    /// <summary>A link could lead anywhere, and a title must not choose where files go, so the folder gets another name.</summary>
    private static string FindFree(string directory, string name)
    {
        while (Path.Combine(directory, name) is var path && (File.Exists(path) || IsLink(new DirectoryInfo(path)))) name += "_";
        return name;
    }

    private static IReadOnlyList<string> FindLinks(string directory) => !Directory.Exists(directory) ? [] :
        new DirectoryInfo(directory)
            .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true })
            .Where(entry => entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(entry))
            .Select(entry => entry.Name).ToArray();

    // Not every reparse point: OneDrive marks ordinary files and folders as one too.
    private static bool IsLink(FileSystemInfo entry) => entry.LinkTarget is not null;

    /// <summary>
    /// yt-dlp expands variables and "~" in a template before it fills in the fields. The text that
    /// stands in for a missing field is not touched.
    /// </summary>
    private static string Escape(string name) =>
        string.Concat(name.Select(character => character is '%' or '$' or '~' or '\'' ? $"%({MissingField}|{character})s" : character.ToString()));

    private static string Apply(string text, Rule rule) => Regex.Replace(text, rule.Pattern, rule.Replacement, RegexOptions.CultureInvariant);

    /// <summary>A replacement without groups, which .NET and Python write differently.</summary>
    private sealed record Rule(string Pattern, string Replacement);

    public sealed class Held(string path, IDisposable pin) : IDisposable
    {
        public string Path { get; } = path;
        public void Dispose() => pin.Dispose();
    }
}
