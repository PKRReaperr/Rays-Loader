namespace RaysLoader.Services;

public sealed record UrlInputClassification(IReadOnlyList<Uri> Valid, int InvalidCount, string? FirstInvalidLine);

public static class UrlInputParser
{
    /// <summary>Parses one URL per line, throwing on the first line that is not an HTTP or HTTPS URL.</summary>
    public static IReadOnlyList<Uri> Parse(string input)
    {
        var result = Classify(input);
        if (result.FirstInvalidLine is { } invalid)
        {
            throw new FormatException($"'{invalid}' is not a valid HTTP or HTTPS URL.");
        }

        if (result.Valid.Count == 0)
        {
            throw new FormatException("Enter at least one media URL.");
        }

        return result.Valid;
    }

    /// <summary>Splits input into distinct valid URLs and a count of invalid lines, without throwing.</summary>
    public static UrlInputClassification Classify(string input)
    {
        var valid = new List<Uri>();
        // AbsoluteUri already lowercases the scheme and host. Paths and queries stay
        // case-sensitive because many sites use case-sensitive media IDs.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var invalidCount = 0;
        string? firstInvalid = null;
        foreach (var line in input.Split(new[] { '\r', '\n' },StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(line, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                invalidCount++;
                firstInvalid ??= line;
                continue;
            }

            if (seen.Add(uri.AbsoluteUri))
            {
                valid.Add(uri);
            }
        }

        return new UrlInputClassification(valid, invalidCount, firstInvalid);
    }
}
