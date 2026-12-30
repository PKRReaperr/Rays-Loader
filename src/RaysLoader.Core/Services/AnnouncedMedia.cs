using System.Text.Json;

namespace RaysLoader.Services;

/// <summary>
/// The files of one video, as yt-dlp names them just before it downloads the media and after
/// it has written the sidecars. Asked for with --print, so it is there in quiet mode too.
/// </summary>
/// <param name="File">The media file. A merge or conversion can still give it another extension.</param>
/// <param name="Streams">The files that are merged into it.</param>
/// <param name="Sidecars">The thumbnails and subtitles that were written.</param>
internal sealed record AnnouncedMedia(string File, IReadOnlyList<string> Streams, IReadOnlyList<string> Sidecars)
{
    public const string Prefix = "rays-media:";

    /// <summary>Only names: the full format information contains links that can be private.</summary>
    public const string Template = "before_dl:" + Prefix
        + """{"file":%(filename)j,"formats":%(requested_formats.:.{format_id,ext})j,"thumbnails":%(thumbnails.:.filepath)j,"subtitles":%(requested_subtitles.:.filepath)j}""";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Returns null for a line that cannot be read. Its files are then treated like any other unknown file.</summary>
    public static AnnouncedMedia? Parse(string json)
    {
        try
        {
            var line = JsonSerializer.Deserialize<Line>(json, Options);
            if (string.IsNullOrWhiteSpace(line?.File)) return null;
            return new AnnouncedMedia(
                line.File,
                [.. (line.Formats ?? []).OfType<Format>().Select(format => Path.ChangeExtension(line.File, $"f{format.Id}.{format.Ext}"))],
                [.. (line.Thumbnails ?? []).Concat(line.Subtitles ?? []).OfType<string>()]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// yt-dlp named this file itself. It can also be one of an earlier attempt that this one
    /// continues with.
    /// </summary>
    public bool Names(string file) => IsSame(file, File) || Streams.Any(stream => IsSame(file, stream));

    /// <summary>This has the name of the media with another extension, as a merge or conversion can give it.</summary>
    public bool CanBecome(string file) => IsSame(Path.ChangeExtension(file, null), Path.ChangeExtension(File, null));

    private static bool IsSame(string file, string other) => file.Equals(other, StringComparison.OrdinalIgnoreCase);

    private sealed record Line(string? File, Format?[]? Formats, string?[]? Thumbnails, string?[]? Subtitles);

    private sealed record Format([property: System.Text.Json.Serialization.JsonPropertyName("format_id")] string? Id, string? Ext);
}
