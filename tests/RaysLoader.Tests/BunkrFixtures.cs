using System.Text.Json;
using System.Text.Json.Nodes;
using RaysLoader.Models;

namespace RaysLoader.Tests;

/// <summary>Invented listings in the message shape of gallery-dl 1.32.22 --dump-json. No real link, name or ID appears here.</summary>
internal static class BunkrFixtures
{
    public const string SignedQuery = "?ex=1111111111&token=FAKE-SIGNATURE&n=fake";

    public static BunkrSource Album { get; } = Source("https://bunkr.si/a/FakeAlbum");
    public static BunkrSource FilePage { get; } = Source("https://bunkr.si/f/fakeslug00001");

    public static BunkrSource Source(string url) => BunkrSource.Classify(new Uri(url)).Source!;

    public static Guid Uuid(int number) => new($"00000000-0000-4000-8000-{number:D12}");

    /// <summary>The folder of a preview has a UUID of its own.</summary>
    public static Guid PreviewFolder { get; } = Uuid(900);

    public static JsonObject AlbumFields(int? count, string size = "") => new()
    {
        ["album_id"] = "FakeAlbum",
        ["album_name"] = "Invented album",
        ["album_size"] = size,
        ["count"] = count,
        ["category"] = "bunkr",
        ["subcategory"] = "album",
    };

    public static JsonObject File(int number, string extension = "mp4") => new()
    {
        ["slug"] = $"fakeslug{number:D5}",
        ["uuid"] = Uuid(number).ToString(),
        ["id_url"] = (1000 + number).ToString(),
        ["id"] = "",
        ["name"] = $"take-{number:D2}",
        ["filename"] = $"take-{number:D2}",
        ["extension"] = extension,
        ["size"] = 1024 * number,
        ["date"] = "2024-03-05 06:07:08",
        ["thumbnail"] = $"https://previews.example.test/thumbs/{Uuid(number)}.png",
        ["num"] = number,
    };

    /// <summary>As the site lists a file whose preview does not name its UUID.</summary>
    public static JsonObject FileWithoutUuid(int number, string extension = "mp4") => File(number, extension).With("uuid", "");

    /// <summary>A request for the first invented file, on <see cref="FilePage"/>.</summary>
    public static DownloadRequest BunkrRequest(string outputDirectory) => new()
    {
        Url = FilePage.Page.AbsoluteUri,
        OutputDirectory = outputDirectory,
        Provider = DownloadProvider.Bunkr,
        BunkrFile = new BunkrOriginalFile { Page = FilePage.Page, Uuid = Uuid(1), Name = "take-01.mp4", Kind = BunkrMediaKind.Video },
    };

    public static JsonObject With(this JsonObject file, string field, JsonNode? value)
    {
        file[field] = value;
        return file;
    }

    public static JsonObject Without(this JsonObject file, params string[] fields)
    {
        foreach (var field in fields) file.Remove(field);
        return file;
    }

    public static JsonArray FileMessage(JsonObject file, string? link = null)
    {
        link ??= $"https://media.example.test/storage/{file["uuid"]}.bin{SignedQuery}";
        return new JsonArray(3, link, file.With("file", link));
    }

    public static JsonArray Error(string name, string message) =>
        new(-1, new JsonObject { ["error"] = name, ["message"] = message });

    /// <summary>An album whose count matches its files, unless another count is given.</summary>
    public static string Listing(IEnumerable<JsonObject> files, int? count = null, string size = "")
    {
        var entries = files.ToArray();
        return Dump([new JsonArray(2, AlbumFields(count ?? entries.Length, size)), .. entries.Select(file => FileMessage(file))]);
    }

    public static string Listing(params JsonObject[] files) => Listing(files, count: null);

    public static string Dump(params JsonNode[] messages) =>
        new JsonArray(messages).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}
