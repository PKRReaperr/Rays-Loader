using System.Text.RegularExpressions;
using RaysLoader.Models;
using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <summary>
/// Where a clip's files belong. yt-dlp keeps or replaces a file that already has the name
/// it wants, so a clip is never downloaded straight into the user's folder. This reads the
/// folder and file name yt-dlp would have used, including -P and -o in the advanced
/// arguments, and points yt-dlp at the clip's own <see cref="ClipWorkspace"/> instead.
/// Finished files are then moved to where the user wanted them, under a free name.
/// </summary>
internal sealed partial class ClipOutputPlan
{
    private const string PartFolderPrefix = ".rays-";
    private readonly string _template;
    // Kinds of files, such as subtitles, that have a folder or a name of their own.
    private readonly IReadOnlyList<Part> _parts;
    // The advanced arguments that can change which files yt-dlp writes, and what is in them.
    private readonly IReadOnlyList<string> _selection;

    private ClipOutputPlan(string directory, string template, bool hasCustomTemplate, IReadOnlyList<Part> parts, IReadOnlyList<string> selection, bool keepsStreams)
    {
        Directory = directory;
        _template = template;
        HasCustomTemplate = hasCustomTemplate;
        _parts = parts;
        _selection = selection;
        KeepsStreams = keepsStreams;
    }

    /// <summary>The folder the clip belongs in. File names can still add folders of their own to it.</summary>
    public string Directory { get; }

    /// <summary>The file name comes from the advanced arguments, so it need not contain the media id or the clip range.</summary>
    public bool HasCustomTemplate { get; }

    /// <summary>The advanced arguments ask yt-dlp to keep the files that the media is made from.</summary>
    public bool KeepsStreams { get; }

    /// <exception cref="FormatException">The advanced arguments ask for an output that a clip cannot have.</exception>
    public static ClipOutputPlan Create(DownloadRequest request, AppSettings settings)
    {
        var arguments = AdvancedArguments.Read(settings, request);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var templates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in arguments.Values(AdvancedArguments.Paths)) Assign(paths, PathTypeRegex().Match(value), value, "home");
        foreach (var value in arguments.Values(AdvancedArguments.Output)) Assign(templates, OutputTypeRegex().Match(value), value, "default");

        var custom = templates.TryGetValue("default", out var template);
        var titleFolder = TitleFolder.For(request, arguments);
        template ??= titleFolder?.Prefix(YtDlpArgumentBuilder.ClipTemplate(request.Trim)) ?? YtDlpArgumentBuilder.ClipTemplate(request.Trim);
        if (titleFolder is not null) templates.TryAdd("chapter", titleFolder.PrefixedChapterTemplate);
        if (template.Trim() is "" or "-") throw new FormatException("A clip needs a file name. Remove or correct -o (--output) in the advanced arguments.");
        try
        {
            var home = HomeFolder(request, arguments);
            var (directory, name) = Split(home, template);
            var parts = paths.Keys.Concat(templates.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                // The clip's own folder also replaces a "temp" folder, which other downloads could share.
                .Where(type => type.ToLowerInvariant() is not ("home" or "temp" or "default"))
                .Select(type =>
                {
                    var folder = paths.TryGetValue(type, out var path) ? Path.Combine(home, Expand(path)) : home;
                    var own = templates.GetValueOrDefault(type);
                    // Without its own template a file is named, and foldered, like the media.
                    var (partDirectory, partName) = Split(folder, own ?? (type.Equals("chapter", StringComparison.OrdinalIgnoreCase) ? string.Empty : template));
                    return new Part(type.ToLowerInvariant(), partDirectory, own is null ? null : partName);
                })
                .ToArray();
            string[] selection = [.. arguments.Without([AdvancedArguments.Paths, AdvancedArguments.Output, AdvancedArguments.Proxy, .. AdvancedArguments.Transfer]), .. arguments.Trailing];
            return new ClipOutputPlan(directory, name, custom, parts, selection, arguments.KeepsStreams);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FormatException($"The output folder for this clip is not valid. Check -P and -o in the advanced arguments. {exception.Message}", exception);
        }
    }

    /// <summary>The advanced arguments contain an -o for the media itself, and not only for other files such as subtitles.</summary>
    internal static bool NamesMedia(AdvancedArguments arguments) => arguments.Values(AdvancedArguments.Output).Any(value => !OutputTypeRegex().IsMatch(value));

    /// <summary>The folder that every file goes to: the last -P without a type in the advanced arguments, or else the one of the request.</summary>
    internal static string HomeFolder(DownloadRequest request, AdvancedArguments arguments)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in arguments.Values(AdvancedArguments.Paths)) Assign(paths, PathTypeRegex().Match(value), value, "home");
        return Path.GetFullPath(Expand(paths.GetValueOrDefault("home", request.OutputDirectory)));
    }

    /// <summary>
    /// Whether a retry with this plan can continue with the files of an attempt that used the
    /// other one. yt-dlp recognizes earlier files by name alone, so they are only certain to
    /// be the right ones when every option that affects them is the same. The rest of a
    /// download never changes between attempts: only the default arguments and settings can.
    /// </summary>
    public bool ProducesTheSameFilesAs(ClipOutputPlan other) =>
        Directory.Equals(other.Directory, StringComparison.OrdinalIgnoreCase) && _template == other._template
        && _parts.SequenceEqual(other._parts) && _selection.SequenceEqual(other._selection);

    /// <summary>
    /// The options that make yt-dlp write everything into the given folder. They come after
    /// the user's arguments, because the last value of an option is the one yt-dlp uses.
    /// </summary>
    public IReadOnlyList<string> BuildArguments(string workspace)
    {
        var arguments = new List<string> { "-P", workspace, "-P", "temp:" + workspace, "-o", _template };
        foreach (var part in _parts)
        {
            arguments.AddRange(["-P", $"{part.Type}:{PartFolder(workspace, part)}"]);
            if (part.Template is not null) arguments.AddRange(["-o", $"{part.Type}:{part.Template}"]);
        }
        return arguments;
    }

    /// <summary>The folder in which a file from the workspace belongs.</summary>
    public string FinalDirectoryFor(string workspace, string file)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        foreach (var part in _parts)
        {
            var folder = PartFolder(workspace, part);
            if ((directory + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(Path.GetRelativePath(folder, directory), part.Directory);
        }
        return Path.GetFullPath(Path.GetRelativePath(workspace, directory), Directory);
    }

    private static string PartFolder(string workspace, Part part) => Path.Combine(workspace, PartFolderPrefix + part.Type);

    private static void Assign(Dictionary<string, string> values, Match typed, string value, string defaultType)
    {
        if (!typed.Success)
        {
            values[defaultType] = value.Trim();
            return;
        }
        foreach (var type in typed.Groups["types"].Value.Split(',')) values[type] = typed.Groups["value"].Value.Trim();
    }

    /// <summary>
    /// Separates the folders that are the same for every file from the part that yt-dlp
    /// fills in. The first part is where the clip belongs; the second is safe to use
    /// inside the workspace.
    /// </summary>
    private static (string Directory, string Name) Split(string folder, string template)
    {
        var segments = Expand(template).Replace('/', '\\').Split('\\');
        var fixedCount = segments.TakeWhile((segment, index) => index < segments.Length - 1 && !segment.Contains('%')).Count();
        var rest = segments[fixedCount..];
        // Either would lead out of the workspace once yt-dlp has filled in the name.
        if (rest.Contains("..") || DriveRegex().IsMatch(rest[0]))
            throw new FormatException("This output template cannot be used for a clip, because it leaves its own folder. Change -o (--output) in the advanced arguments, or use -P (--paths) to choose the folder.");
        var directory = fixedCount == 0 ? folder : Path.Combine(folder, string.Join('\\', segments[..fixedCount]) + "\\");
        return (Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), string.Join('\\', rest));
    }

    /// <summary>yt-dlp expands a leading "~" and %VARIABLES% in folders and templates.</summary>
    private static string Expand(string value)
    {
        if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
            value = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + value[1..];
        return VariableRegex().Replace(value, match => Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? match.Value);
    }

    private sealed record Part(string Type, string Directory, string? Template);

    private const string FileTypes = "chapter|subtitle|thumbnail|description|annotation|infojson|link|pl_video|pl_thumbnail|pl_description|pl_infojson";

    [GeneratedRegex($"^(?<types>(?:home|temp|{FileTypes})(?:,(?:home|temp|{FileTypes}))*):(?<value>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PathTypeRegex();

    [GeneratedRegex($"^(?<types>(?:{FileTypes})(?:,(?:{FileTypes}))*):(?<value>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OutputTypeRegex();

    [GeneratedRegex(@"%(\w+)%")]
    private static partial Regex VariableRegex();

    [GeneratedRegex("^[A-Za-z]:")]
    private static partial Regex DriveRegex();
}
