using System.Text.Json;
using System.Text.Json.Nodes;
using RaysLoader.Models;
using RaysLoader.Services;
using static RaysLoader.Tests.BunkrFixtures;

namespace RaysLoader.Tests;

public sealed class BunkrListingParserTests
{
    [Fact]
    public void ReadsEveryFieldOfAFile()
    {
        var result = Read(Listing([File(7)], size: "7.00 KB"));

        var item = Assert.Single(result.Items);
        Assert.Equal(Uuid(7), item.Uuid);
        Assert.Equal(1, item.Position);
        Assert.Equal("fakeslug00007", item.Slug);
        Assert.Equal("1007", item.ProviderId);
        Assert.Equal("https://bunkr.si/f/fakeslug00007", item.Page!.AbsoluteUri);
        Assert.Equal("take-07.mp4", item.DisplayName);
        Assert.Equal("mp4", item.Extension);
        Assert.Equal(BunkrMediaKind.Video, item.Kind);
        Assert.Equal(7168, item.SizeBytes);
        Assert.Equal(new DateTime(2024, 3, 5, 6, 7, 8), item.Date);
        Assert.Equal(DateTimeKind.Unspecified, item.Date!.Value.Kind);
        Assert.Equal($"https://previews.example.test/thumbs/{Uuid(7)}.png", item.Thumbnail!.AbsoluteUri);
        Assert.Equal(BunkrAvailability.Unknown, item.Availability);
        Assert.Equal(BunkrSkipReason.None, item.SkipReason);
        Assert.True(item.IsEligible);
        Assert.Equal(new BunkrAlbum("FakeAlbum", "Invented album", 1, 7168), result.Album);
    }

    [Fact]
    public void KeepsAbsentFieldsUnknown()
    {
        var bare = File(1).Without("id_url", "name", "filename", "size", "date", "thumbnail", "num", "id");

        var item = Assert.Single(Read(Listing(bare)).Items);

        Assert.Equal("fakeslug00001.mp4", item.DisplayName);
        Assert.Equal(string.Empty, item.ProviderId);
        Assert.Null(item.SizeBytes);
        Assert.Null(item.Date);
        Assert.Null(item.Duration);
        Assert.Null(item.MimeType);
        Assert.Null(item.Thumbnail);
        Assert.True(item.IsEligible);
    }

    [Fact]
    public void ReadsOptionalMimeTypeAndDuration()
    {
        var item = Assert.Single(Read(Listing(File(1).With("mime_type", "Video/MP4; codecs=x").With("duration", 134.5))).Items);

        Assert.Equal("video/mp4", item.MimeType);
        Assert.Equal(TimeSpan.FromSeconds(134.5), item.Duration);
    }

    [Theory]
    [InlineData("size", "-5")]
    [InlineData("size", "0")]
    [InlineData("size", "\"many\"")]
    [InlineData("size", "1e40")]
    [InlineData("size", "{}")]
    [InlineData("duration", "-1")]
    [InlineData("duration", "1e300")]
    [InlineData("duration", "\"NaN\"")]
    [InlineData("date", "\"yesterday\"")]
    [InlineData("date", "\"2024-13-45 99:00:00\"")]
    [InlineData("date", "17")]
    [InlineData("mime_type", "\"not a type\"")]
    [InlineData("id_url", "\"../secret\"")]
    public void TreatsUnusableOptionalValuesAsUnknown(string field, string value)
    {
        var item = Assert.Single(Read(Listing(File(1).Without("size", "date", "id_url").With(field, JsonNode.Parse(value)))).Items);

        Assert.True(item is { SizeBytes: null, Duration: null, Date: null, MimeType: null, ProviderId: "" });
        Assert.True(item.IsEligible);
    }

    [Theory]
    [InlineData("mp4", BunkrMediaKind.Video)]
    [InlineData("MOV", BunkrMediaKind.Video)]
    [InlineData("webm", BunkrMediaKind.Video)]
    [InlineData("png", BunkrMediaKind.Image)]
    [InlineData("JPG", BunkrMediaKind.Image)]
    [InlineData("mp3", BunkrMediaKind.Unsupported)]
    [InlineData("zip", BunkrMediaKind.Unsupported)]
    [InlineData("exe", BunkrMediaKind.Unsupported)]
    [InlineData("", BunkrMediaKind.Unsupported)]
    public void ClassifiesByExtensionWithoutAMimeType(string extension, BunkrMediaKind kind)
    {
        var item = Assert.Single(Read(Listing(File(1, extension))).Items);

        Assert.Equal(kind, item.Kind);
        Assert.Equal(kind is BunkrMediaKind.Unsupported ? BunkrSkipReason.UnsupportedType : BunkrSkipReason.None, item.SkipReason);
    }

    [Theory]
    [InlineData("image/png", "mp4", BunkrMediaKind.Image)]
    [InlineData("video/mp4", "bin", BunkrMediaKind.Video)]
    [InlineData("audio/mpeg", "mp4", BunkrMediaKind.Unsupported)]
    [InlineData("application/zip", "mp4", BunkrMediaKind.Unsupported)]
    [InlineData("application/octet-stream", "mp4", BunkrMediaKind.Video)]
    [InlineData("binary/octet-stream", "png", BunkrMediaKind.Image)]
    [InlineData("garbage", "mp4", BunkrMediaKind.Video)]
    public void PrefersASpecificMimeTypeOverTheExtension(string mimeType, string extension, BunkrMediaKind kind) =>
        Assert.Equal(kind, Assert.Single(Read(Listing(File(1, extension).With("mime_type", mimeType))).Items).Kind);

    [Fact]
    public void FindsTheExtensionInTheNameWhenTheFieldIsMissing()
    {
        var item = Assert.Single(Read(Listing(File(1).Without("extension").With("name", "holiday.clip.WEBM"))).Items);

        Assert.Equal("webm", item.Extension);
        Assert.Equal("holiday.clip.WEBM", item.DisplayName);
        Assert.Equal(BunkrMediaKind.Video, item.Kind);
    }

    [Fact]
    public void KeepsSourceOrderAndDropsLaterDuplicates()
    {
        var result = Read(Listing(
            File(3),
            File(1, "png"),
            File(3).With("name", "copy").With("slug", "anotherslug1").With("uuid", Uuid(3).ToString().ToUpperInvariant()),
            File(2)));

        Assert.Equal([Uuid(3), Uuid(1), Uuid(2)], result.Items.Select(item => item.Uuid!.Value));
        Assert.Equal([1, 2, 4], result.Items.Select(item => item.Position));
        Assert.Equal("take-03.mp4", result.Items[0].DisplayName);
        Assert.Equal(1, result.DuplicateCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-uuid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void NeverInventsAnIdentity(string? uuid)
    {
        // Two such files have the same empty ID, but nothing says that they are the same file.
        var result = Read(Listing(File(1).With("uuid", uuid).Without("id_url"), File(2).With("uuid", uuid).Without("id_url"), File(3)));

        Assert.Equal(3, result.Items.Count);
        Assert.Equal(0, result.DuplicateCount);
        Assert.All(result.Items.Take(2), item =>
        {
            Assert.Null(item.Uuid);
            Assert.False(item.IsEligible);
            Assert.Equal(BunkrSkipReason.MissingIdentity, item.SkipReason);
        });
        Assert.Equal([Uuid(3)], result.EligibleItems.Select(item => item.Uuid!.Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("placeholder")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void TheProviderIdAndPageIdentifyAFileWithoutAUuid(string? uuid)
    {
        // The same name twice says nothing.
        var result = Read(Listing(File(1).With("uuid", uuid), File(2).With("uuid", uuid).With("name", "take-01")));

        Assert.Equal(["1001", "1002"], result.EligibleItems.Select(item => item.ProviderId));
        Assert.Equal(["https://bunkr.si/f/fakeslug00001", "https://bunkr.si/f/fakeslug00002"], result.Items.Select(item => item.Page!.AbsoluteUri));
        Assert.Equal(0, result.DuplicateCount);
        Assert.All(result.Items, item => Assert.True(item is { Uuid: null, Thumbnail: null }));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("1001")]
    [InlineData("\"0\"")]
    [InlineData("\"01001\"")]
    [InlineData("\"-1001\"")]
    [InlineData("\" 1001\"")]
    [InlineData("\"1001\\n\"")]
    [InlineData("\"100000000000000000000\"")]
    [InlineData("\"\\u0661\\u0660\"")]
    [InlineData("\"FakeAlbum\"")]
    [InlineData("\"1001' or '1'=='1\"")]
    [InlineData("[\"1001\"]")]
    public void AnUnusableProviderIdIdentifiesNothing(string value)
    {
        // Other IDs in the entry do not name the file.
        var file = FileWithoutUuid(1).With("id_url", JsonNode.Parse(value)).With("id", "1001").With("album_id", "1001").With("num", 1001);

        var item = Assert.Single(Read(Listing(file)).Items);

        Assert.Equal(string.Empty, item.ProviderId);
        Assert.Equal(BunkrSkipReason.MissingIdentity, item.SkipReason);
    }

    [Fact]
    public void AProviderIdWithoutAPageIsNotEnough() =>
        Assert.Equal(BunkrSkipReason.MissingPage, Assert.Single(Read(Listing(FileWithoutUuid(1).With("slug", "one/two"))).Items).SkipReason);

    [Fact]
    public void ARepeatedFileWithoutAUuidIsListedOnce()
    {
        var result = Read(Listing(FileWithoutUuid(1), FileWithoutUuid(2), FileWithoutUuid(1).With("name", "copy")));

        Assert.Equal(["take-01.mp4", "take-02.mp4"], result.EligibleItems.Select(item => item.DisplayName));
        Assert.Equal(1, result.DuplicateCount);
    }

    [Theory]
    [InlineData("slug", "anotherslug1")]
    [InlineData("slug", "FAKESLUG00001")]
    [InlineData("id_url", "1009")]
    public void ContradictingEntriesWithoutAUuidAreAllRefused(string field, string value)
    {
        var result = Read(Listing(FileWithoutUuid(1), FileWithoutUuid(1).With(field, value), FileWithoutUuid(1), FileWithoutUuid(2)));

        Assert.Equal(["1002"], result.EligibleItems.Select(item => item.ProviderId));
        Assert.Equal(4, result.Items.Count);
        Assert.All(result.Items.Take(3), item => Assert.Equal(BunkrSkipReason.AmbiguousIdentity, item.SkipReason));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEntryWithAUuidIsPreferredToTheSameFileWithoutOne(bool isFirst)
    {
        var result = Read(isFirst ? Listing(File(1), FileWithoutUuid(1)) : Listing(FileWithoutUuid(1), File(1)));

        var item = Assert.Single(result.Items);
        Assert.Equal(Uuid(1), item.Uuid);
        Assert.True(item.IsEligible);
        Assert.Equal(1, result.DuplicateCount);
    }

    [Theory]
    [InlineData("slug", "anotherslug1")]
    [InlineData("id_url", "1009")]
    [InlineData("id_url", "")]
    [InlineData("uuid", "00000000-0000-4000-8000-000000000009")]
    public void AContradictionNeverCostsAFileWithAUuid(string field, string value)
    {
        // One entry with a UUID disagrees with the one without, or two of them claim the same file.
        var result = Read(field == "uuid"
            ? Listing(File(1), File(1).With(field, value), FileWithoutUuid(1))
            : Listing(File(1).With(field, value), FileWithoutUuid(1)));

        Assert.All(result.EligibleItems, item => Assert.NotNull(item.Uuid));
        Assert.Equal(field == "uuid" ? 2 : 1, result.EligibleItems.Count());
        Assert.Equal(BunkrSkipReason.AmbiguousIdentity, result.Items[^1].SkipReason);
    }

    [Fact]
    public void AnEntryThatSaysNothingContradictsNothing()
    {
        var result = Read(Listing(FileWithoutUuid(1).Without("id_url"), FileWithoutUuid(1).Without("slug"), FileWithoutUuid(1)));

        Assert.Equal([BunkrSkipReason.MissingIdentity, BunkrSkipReason.MissingPage, BunkrSkipReason.None], result.Items.Select(item => item.SkipReason));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../../a/Other")]
    [InlineData("one/two")]
    public void SkipsAFileWithoutAUsablePage(string? slug)
    {
        var item = Assert.Single(Read(Listing(File(1).With("slug", slug))).Items);

        Assert.Null(item.Page);
        Assert.Equal(string.Empty, item.Slug);
        Assert.Equal(BunkrSkipReason.MissingPage, item.SkipReason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://media.example.test/maint.mp4")]
    [InlineData("https://media.example.test/x/maintenance-vid.mp4?token=FAKE")]
    public void MarksAFileWithoutAnOriginalAsUnavailable(string link)
    {
        var item = Assert.Single(Read(Dump(new JsonArray(2, AlbumFields(1)), FileMessage(File(1), link))).Items);

        Assert.Equal(BunkrAvailability.Unavailable, item.Availability);
        Assert.Equal(BunkrSkipReason.Unavailable, item.SkipReason);
    }

    [Theory]
    [InlineData("http://previews.example.test/thumbs/{0}.png")]
    [InlineData("https://user:word@previews.example.test/thumbs/{0}.png")]
    [InlineData("https://previews.example.test:8443/thumbs/{0}.png")]
    [InlineData("https://previews.example.test/thumbs/{0}.png?token=FAKE")]
    [InlineData("https://previews.example.test/thumbs/another-file.png")]
    [InlineData("https://127.0.0.1/thumbs/{0}.png")]
    [InlineData("file:///C:/thumbs/{0}.png")]
    [InlineData("thumbs/{0}.png")]
    public void DropsAThumbnailThatIsUnsafeOrBelongsToAnotherFile(string thumbnail)
    {
        var item = Assert.Single(Read(Listing(File(1).With("thumbnail", string.Format(thumbnail, Uuid(1))))).Items);

        Assert.Null(item.Thumbnail);
        Assert.True(item.IsEligible);
    }

    [Fact]
    public void MakesNamesSafeToShow()
    {
        var names = Read(Listing(
                File(1).With("name", "..\\..//evil\u202Egnp\r\n\u0000<b>:clip "),
                File(2).With("name", new string('n', 5000)),
                File(3).With("name", "\u200B\u0007 ")))
            .Items.Select(item => item.DisplayName).ToArray();

        Assert.Equal(".._..__evilgnp_b__clip.mp4", names[0]);
        Assert.Equal(200, names[1].Length);
        Assert.EndsWith("n.mp4", names[1], StringComparison.Ordinal);
        Assert.Equal("fakeslug00003.mp4", names[2]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \u200B\u202E ")]
    public void MakesASlugSafeToShowInPlaceOfAName(string? name)
    {
        const string Slug = "clip\u202Egnp\u2066:one*";

        var item = Assert.Single(Read(Listing(File(1).With("name", name).With("slug", Slug))).Items);

        Assert.Equal("clipgnp_one_.mp4", item.DisplayName);
        // The page needs the slug exactly as it was listed.
        Assert.Equal(Slug, item.Slug);
        Assert.Equal("https://bunkr.si/f/clip%E2%80%AEgnp%E2%81%A6%3Aone%2A", item.Page!.AbsoluteUri);
        Assert.True(item.IsEligible);
    }

    [Fact]
    public void MakesTheSlugOfASingleFileSafeToShow()
    {
        var source = Source("https://bunkr.si/v/clip%E2%80%AEgnp%3Aone%2A");

        var item = Assert.Single(Read(Listing(File(1).Without("name", "slug")), source: source).Items);

        Assert.Equal("clipgnp_one_.mp4", item.DisplayName);
        Assert.Equal(source.Page, item.Page);
    }

    [Fact]
    public void AnUnpairedSurrogateDoesNotSpoilTheListing()
    {
        var json = Listing(File(1), File(2)).Replace("\"take-01\"", "\"\\ud800\"", StringComparison.Ordinal);

        var result = Read(json);

        Assert.Equal(["fakeslug00001.mp4", "take-02.mp4"], result.Items.Select(item => item.DisplayName));
    }

    [Fact]
    public void AMatchingCountAndSizeStillLeavesAnAlbumUncertain()
    {
        var result = Read(Listing([File(1), File(2)], size: "3.00 KB"));

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.Equal(BunkrListingIssues.None, result.Issues);
        Assert.Equal(BunkrInspectionProblem.None, result.Problem);
        Assert.Contains("may not be complete", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACountAboveTheListedFilesIsAKnownPartialListing()
    {
        var result = Read(Listing([File(1), File(2)], count: 5));

        Assert.Equal(BunkrListingStatus.Partial, result.Status);
        Assert.Equal(BunkrListingIssues.FewerFilesThanCounted, result.Issues);
        Assert.Equal(3, result.MissingCount);
        Assert.Equal(2, result.Items.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void ACountBelowTheListedFilesIsReportedButProvesNothing(int count)
    {
        var result = Read(Listing([File(1), File(2)], count));

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.Equal(BunkrListingIssues.MoreFilesThanCounted, result.Issues);
        Assert.Null(result.MissingCount);
    }

    [Theory]
    [InlineData("9.00 MB", BunkrListingStatus.Partial, BunkrListingIssues.SmallerThanAlbumSize)]
    [InlineData("3.01 KB", BunkrListingStatus.Uncertain, BunkrListingIssues.None)]
    [InlineData("1.00 KB", BunkrListingStatus.Uncertain, BunkrListingIssues.None)]
    [InlineData("unreadable", BunkrListingStatus.Uncertain, BunkrListingIssues.None)]
    public void ComparesFileSizesWithTheAlbumSize(string size, BunkrListingStatus status, BunkrListingIssues issues)
    {
        var result = Read(Listing([File(1), File(2)], size: size));

        Assert.Equal(status, result.Status);
        Assert.Equal(issues, result.Issues);
    }

    [Fact]
    public void DoesNotCompareSizesWhenOneIsUnknown() =>
        Assert.Equal(BunkrListingStatus.Uncertain, Read(Listing([File(1), File(2).Without("size")], size: "9.00 MB")).Status);

    [Fact]
    public void AnAlbumWithoutACountIsUncertain()
    {
        var result = Read(Dump(FileMessage(File(1))));

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.Null(result.Album!.ReportedCount);
        Assert.Equal("FakeAlbum", result.Album.Id);
    }

    [Fact]
    public void ToolErrorsMakeAListingPartial()
    {
        var result = Read(Listing(File(1)), errors: ["[bunkr][error] KeyError: 'https://media.example.test/secret'"]);

        Assert.Equal(BunkrListingStatus.Partial, result.Status);
        Assert.Equal(BunkrListingIssues.ToolErrors, result.Issues);
        Assert.Equal(BunkrInspectionProblem.ToolError, result.Problem);
    }

    [Fact]
    public void ToolWarningsDoNot() =>
        Assert.Equal(BunkrListingStatus.Uncertain, Read(Listing(File(1)), errors: ["[bunkr][warning] slow server"]).Status);

    [Fact]
    public void AnErrorEntryAfterFilesMakesAListingPartial()
    {
        var result = Read(Dump(
            new JsonArray(2, AlbumFields(1)),
            FileMessage(File(1)),
            Error("HttpError", "'429 Too Many Requests' for 'https://bunkr.si/a/FakeAlbum'")));

        Assert.Equal(BunkrListingStatus.Partial, result.Status);
        Assert.Equal(BunkrInspectionProblem.RateLimited, result.Problem);
        Assert.Single(result.Items);
    }

    [Theory]
    [InlineData("[6, \"https://example.test/child\", {}]")]
    [InlineData("[3]")]
    [InlineData("[3, \"https://media.example.test/x\", 5]")]
    [InlineData("[\"3\", 1, 2]")]
    [InlineData("[]")]
    [InlineData("17")]
    public void AnUnreadableEntryMakesAListingPartial(string entry)
    {
        var result = Read(Dump(new JsonArray(2, AlbumFields(1)), FileMessage(File(1)), JsonNode.Parse(entry)!));

        Assert.Equal(BunkrListingStatus.Partial, result.Status);
        Assert.True(result.Issues.HasFlag(BunkrListingIssues.UnreadableEntries));
        Assert.Single(result.Items);
    }

    [Fact]
    public void ANonzeroExitWithFilesIsPartial()
    {
        var result = Read(Listing(File(1)), exitCode: 4);

        Assert.Equal(BunkrListingStatus.Partial, result.Status);
        Assert.True(result.Issues.HasFlag(BunkrListingIssues.ToolErrors));
    }

    [Fact]
    public void AnAlbumThatReportsNoFilesIsEmpty()
    {
        var result = Read(Listing());

        Assert.Equal(BunkrListingStatus.Empty, result.Status);
        Assert.Equal(BunkrInspectionProblem.None, result.Problem);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void ListingNothingIsOnlyEmptyWhenTheAlbumSaysSo()
    {
        AssertFailed(BunkrInspectionProblem.NothingListed, Read("[]"));
        AssertFailed(BunkrInspectionProblem.NothingListed, Read(Listing([], count: 4)));
        AssertFailed(BunkrInspectionProblem.NothingListed, Read(Listing([], size: "2.00 GB")));
        AssertFailed(BunkrInspectionProblem.NothingListed, Read(Dump(new JsonArray(2, AlbumFields(null)))));
        AssertFailed(BunkrInspectionProblem.ToolError, Read(Listing(), exitCode: 1));
        AssertFailed(BunkrInspectionProblem.ToolError, Read(Listing(), errors: ["[bunkr][error] KeyError: x"]));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("\"0\"")]
    public void AnExplicitZeroCountIsEmpty(string count)
    {
        var result = Read(Dump(new JsonArray(2, AlbumFields(null).With("count", JsonNode.Parse(count)))));

        Assert.Equal(BunkrListingStatus.Empty, result.Status);
        Assert.Equal(0, result.Album!.ReportedCount);
    }

    [Theory]
    [InlineData("0.5")]
    [InlineData("\"0.5\"")]
    [InlineData("1.5")]
    [InlineData("\"1.5\"")]
    // Too small for a decimal, which would round it to zero.
    [InlineData("1e-40")]
    [InlineData("\"0.0000000000000000000000000000000000000001\"")]
    [InlineData("-1")]
    [InlineData("\"-1\"")]
    [InlineData("2147483648")]
    [InlineData("\"2147483648\"")]
    public void ACountThatIsNotAWholeNumberInRangeIsUnknown(string count)
    {
        var album = new JsonArray(2, AlbumFields(null).With("count", JsonNode.Parse(count)));

        AssertFailed(BunkrInspectionProblem.NothingListed, Read(Dump(album.DeepClone())));

        var listed = Read(Dump(album, FileMessage(File(1)), FileMessage(File(2))));
        Assert.Equal(BunkrListingStatus.Uncertain, listed.Status);
        Assert.Equal(BunkrListingIssues.None, listed.Issues);
        Assert.Null(listed.Album!.ReportedCount);
        Assert.Null(listed.MissingCount);
        Assert.Equal(2, listed.Items.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public void RejectsOutputThatIsNotAListing(string json) =>
        AssertFailed(BunkrInspectionProblem.MalformedOutput, Read(json));

    [Fact]
    public void RejectsTruncatedOutput()
    {
        var json = Listing(File(1), File(2));

        AssertFailed(BunkrInspectionProblem.MalformedOutput, Read(json[..(json.Length / 2)]));
        AssertFailed(BunkrInspectionProblem.MalformedOutput, Read(string.Concat(Enumerable.Repeat("[", 5000))));
    }

    [Fact]
    public void AToolErrorExplainsMissingOutput() =>
        AssertFailed(BunkrInspectionProblem.NotFound, Read("", ["[bunkr][error] HttpError: '404 Not Found' for 'https://bunkr.si/a/FakeAlbum'"], exitCode: 4));

    [Fact]
    public void AStrayMessageDoesNotHideWhyTheOutputWasRejected()
    {
        AssertFailed(BunkrInspectionProblem.MalformedOutput, Read("not json", ["a notice in no known form"]));
        AssertFailed(BunkrInspectionProblem.ToolError, Read("not json", exitCode: 1));
    }

    [Theory]
    [InlineData("HttpError", "'429 Too Many Requests' for 'https://bunkr.si/a/404'", BunkrInspectionProblem.RateLimited)]
    [InlineData("HttpError", "'403 Forbidden' for 'https://bunkr.si/a/FakeAlbum'", BunkrInspectionProblem.AccessDenied)]
    [InlineData("ChallengeError", "Cloudflare challenge", BunkrInspectionProblem.AccessDenied)]
    [InlineData("AbortExtraction", "All Bunkr domains require solving a CF challenge", BunkrInspectionProblem.AccessDenied)]
    [InlineData("HttpError", "'410 Gone' for 'https://bunkr.si/a/FakeAlbum'", BunkrInspectionProblem.NotFound)]
    [InlineData("AbortExtraction", "Album deleted", BunkrInspectionProblem.NotFound)]
    [InlineData("HttpError", "'503 Service Unavailable' for 'https://bunkr.si/a/FakeAlbum'", BunkrInspectionProblem.Network)]
    [InlineData("HttpError", "HTTPSConnectionPool(host='bunkr.si', port=443): Read timed out.", BunkrInspectionProblem.Network)]
    [InlineData("KeyError", "'files'", BunkrInspectionProblem.ToolError)]
    public void ClassifiesFailures(string error, string message, BunkrInspectionProblem problem)
    {
        AssertFailed(problem, Read(Dump(Error(error, message))));
        AssertFailed(problem, Read("[]", [$"[bunkr][error] {error}: {message}"], exitCode: 1));
    }

    /// <summary>gallery-dl says "Album deleted" for any 400 of the API that it asks about each file, which proves nothing.</summary>
    [Theory]
    [InlineData("'400 Bad Request' for 'https://dl.example.test/api/_001_v2'", BunkrInspectionProblem.ServiceError)]
    [InlineData("'404 Not Found' for 'https://dl.example.test/api/_001_v2'", BunkrInspectionProblem.ServiceError)]
    [InlineData("'410 Gone' for 'https://dl.example.test/api/_001_v2?x=1'", BunkrInspectionProblem.ServiceError)]
    [InlineData("'404 Not Found' for 'https://sign.example.test/sign?path=FAKE-PATH'", BunkrInspectionProblem.ServiceError)]
    // What is left of a 403 from the signing service, because gallery-dl then asks a domain that has none.
    [InlineData("'404 Not Found' for 'https://bunkr.si/sign?path=%2FFAKE-PATH.mp4'", BunkrInspectionProblem.ServiceError)]
    [InlineData("'404 Not Found' for 'https://bunkr.si/api/_001_v2'", BunkrInspectionProblem.ServiceError)]
    [InlineData("'403 Forbidden' for 'https://sign.example.test/sign?path=FAKE-PATH'", BunkrInspectionProblem.AccessDenied)]
    [InlineData("'429 Too Many Requests' for 'https://dl.example.test/api/_001_v2'", BunkrInspectionProblem.RateLimited)]
    [InlineData("'403 Forbidden' for 'https://dl.example.test/api/_001_v2'", BunkrInspectionProblem.AccessDenied)]
    [InlineData("'503 Service Unavailable' for 'https://dl.example.test/api/_001_v2'", BunkrInspectionProblem.Network)]
    public void AFailedApiRequestDoesNotMeanThatTheAlbumIsGone(string message, BunkrInspectionProblem problem)
    {
        var request = $"[bunkr][error] HttpError: {message}";
        const string Deleted = "[bunkr][error] AbortExtraction: Album deleted";

        BunkrInspectionResult[] results =
        [
            Read("[]", [request], exitCode: 4),
            Read("[]", [request, Deleted], exitCode: 1),
            Read("[]", [Deleted, request], exitCode: 1),
            Read(Dump(Error("AbortExtraction", "Album deleted")), [request]),
            Read(Dump(Error("HttpError", message), Error("AbortExtraction", "Album deleted"))),
        ];

        foreach (var result in results)
        {
            AssertFailed(problem, result);
            Assert.DoesNotContain("no longer exists", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("example.test", result + result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("FAKE-", result + result.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("https://bunkr.si/a/FakeAlbum")]
    [InlineData("https://bunkr.si/a/api")]
    [InlineData("https://bunkr.si/f/sign")]
    [InlineData("https://bunkr.si/f/fakeslug00001?next=/sign?path=x")]
    [InlineData("https://bunkr.si/f/fakeslug00001?next=/api/x")]
    public void AMissingPageStillMeansThatItIsGone(string page)
    {
        const string Api = "[bunkr][error] HttpError: '400 Bad Request' for 'https://dl.example.test/api/_001_v2'";
        var missing = $"[bunkr][error] HttpError: '404 Not Found' for '{page}'";

        AssertFailed(BunkrInspectionProblem.NotFound, Read("[]", [missing], exitCode: 4));
        AssertFailed(BunkrInspectionProblem.NotFound, Read("[]", [Api, missing], exitCode: 4));
        AssertFailed(BunkrInspectionProblem.NotFound, Read("[]", [missing, Api], exitCode: 4));
    }

    [Fact]
    public void AFailedApiRequestKeepsTheFilesThatWereListed()
    {
        var result = Read(Listing([File(1)], count: 2), ["[bunkr][error] HttpError: '400 Bad Request' for 'https://dl.example.test/api/_001_v2'"]);

        Assert.Equal((BunkrListingStatus.Partial, BunkrInspectionProblem.ServiceError), (result.Status, result.Problem));
        Assert.Single(result.Items);
    }

    [Fact]
    public void ReadsAnExposedRetryAfter()
    {
        const string Limited = "[bunkr][error] HttpError: '429 Too Many Requests' for 'https://bunkr.si/a/FakeAlbum'";

        Assert.Null(Read("[]", [Limited]).RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(42), Read("[]", [Limited, "[bunkr][info] Retry-After: 42"]).RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(42), Read(Dump(Error("HttpError", "'429 Too Many Requests' (retry-after=42)"))).RetryAfter);
        Assert.Null(Read("[]", [Limited, "[bunkr][info] Retry-After: 99999999999999999999"]).RetryAfter);
    }

    [Fact]
    public void ASingleFilePageWithItsFileIsComplete()
    {
        var result = Read(Listing([File(1).Without("size", "date")], count: -1), source: FilePage);

        Assert.Equal(BunkrListingStatus.Complete, result.Status);
        Assert.Equal(FilePage.Page, Assert.Single(result.Items).Page);
    }

    [Fact]
    public void ASingleFilePageWithoutAUuidOrSizeIsUsable()
    {
        var result = Read(Listing([FileWithoutUuid(1).Without("size", "thumbnail")], count: -1), source: FilePage);

        Assert.Equal(BunkrListingStatus.Complete, result.Status);
        var item = Assert.Single(result.EligibleItems);
        Assert.True(item is { Uuid: null, ProviderId: "1001", SizeBytes: null });
        Assert.Equal(FilePage.Page, item.Page);
    }

    [Fact]
    public void ASingleFileKeepsThePageThatResolvedIt()
    {
        var source = Source("https://bunkr.cr/v/fakeslug00001");

        Assert.Equal("https://bunkr.cr/v/fakeslug00001", Assert.Single(Read(Listing(File(1)), source: source).Items).Page!.AbsoluteUri);
    }

    [Fact]
    public void ASingleFilePageMustGiveThatFile()
    {
        AssertFailed(BunkrInspectionProblem.UnexpectedContent, Read(Listing(File(1), File(2)), source: FilePage));
        AssertFailed(BunkrInspectionProblem.UnexpectedContent, Read(Listing(File(2)), source: FilePage));
        AssertFailed(BunkrInspectionProblem.NothingListed, Read(Listing(), source: FilePage));
    }

    /// <summary>The provider ID alone would then stand for a file that the link does not name.</summary>
    [Theory]
    [InlineData("fakeslug00002")]
    [InlineData("FAKESLUG00001")]
    [InlineData("fakeslug00001%20")]
    [InlineData("fakeslug0000%2531")]
    public void ASingleFileWithoutAUuidMustNameThePageOfTheLink(string slug)
    {
        AssertFailed(BunkrInspectionProblem.UnexpectedContent, Read(Listing(FileWithoutUuid(1).With("slug", slug)), source: FilePage));
        AssertFailed(BunkrInspectionProblem.UnexpectedContent, Read(Listing(FileWithoutUuid(1), FileWithoutUuid(1).With("slug", slug)), source: FilePage));
    }

    [Fact]
    public void ToolErrorsLeaveASingleFileUncertain()
    {
        var result = Read(Listing(File(1)), ["[bunkr][error] KeyError: x"], source: FilePage);

        Assert.Equal(BunkrListingStatus.Uncertain, result.Status);
        Assert.DoesNotContain("listing", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsNoSignedLinksOrToolText()
    {
        var json = Dump(
            new JsonArray(2, AlbumFields(3)),
            FileMessage(File(1).With("_http_headers", new JsonObject { ["Referer"] = "https://header.example.test/FAKE-HEADER" })),
            Error("HttpError", "'429 Too Many Requests' for 'https://media.example.test/x?token=FAKE-SIGNATURE'"));

        var result = Read(json, ["[bunkr][error] boom https://media.example.test/x?token=FAKE-SIGNATURE"]);

        var everything = JsonSerializer.Serialize(result) + result + string.Concat(result.Items) + result.Message;
        Assert.DoesNotContain("FAKE-", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("media.example.test", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("FakeAlbum", result.ToString() + result.Items[0] + result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("take-01", result.ToString() + result.Items[0] + result.Message, StringComparison.Ordinal);
    }

    private static void AssertFailed(BunkrInspectionProblem problem, BunkrInspectionResult result)
    {
        Assert.Equal(BunkrListingStatus.Failed, result.Status);
        Assert.Equal(problem, result.Problem);
        Assert.Empty(result.Items);
        Assert.NotEmpty(result.Message);
    }

    private static BunkrInspectionResult Read(
        string json,
        IEnumerable<string>? errors = null,
        int exitCode = 0,
        BunkrSource? source = null)
    {
        var diagnostics = new GalleryDlDiagnostics();
        foreach (var line in errors ?? []) diagnostics.Observe(line);
        return BunkrListingParser.Read(source ?? Album, json, diagnostics, exitCode);
    }
}
