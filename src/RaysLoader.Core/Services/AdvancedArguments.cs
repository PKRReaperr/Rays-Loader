using RaysLoader.Models;
using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <summary>
/// The user's advanced yt-dlp arguments, read the way yt-dlp reads them, so that Ray's
/// Loader can combine the few options it also sets itself with its own. Arguments from
/// Settings come first and a download's own arguments after them, so the download wins.
/// </summary>
internal sealed class AdvancedArguments
{
    public const string Proxy = "--proxy";
    public const string Paths = "--paths";
    public const string Output = "--output";
    private const string EndOfOptions = "--";

    /// <summary>
    /// Options that change how fast and how persistently yt-dlp downloads, but not what it
    /// downloads or where that goes. Each of them takes a value.
    /// </summary>
    public static readonly string[] Transfer =
    [
        "--limit-rate", "--throttled-rate", "--concurrent-fragments", "--buffer-size", "--http-chunk-size",
        "--retries", "--file-access-retries", "--fragment-retries", "--extractor-retries", "--retry-sleep",
        "--socket-timeout", "--sleep-requests", "--sleep-interval", "--max-sleep-interval",
    ];

    // One-letter options that take a value: the rest of the argument, or the next one.
    private const string ShortOptionsWithValue = "tINrRaPoOfSup2";

    // These take a value that is itself a list of arguments, so it can look like an option.
    private static readonly HashSet<string> OptionsWithArgumentsAsValue = new(StringComparer.Ordinal)
    {
        "--postprocessor-args", "--ppa", "--downloader-args", "--external-downloader-args",
        "--exec", "--exec-before-download", "--alias", "--netrc-cmd", "--print",
    };

    private readonly List<Item> _items = [];

    /// <summary>The arguments after "--", which yt-dlp reads as links even when they look like options.</summary>
    public IReadOnlyList<string> Trailing { get; private set; } = [];

    /// <summary>-k (--keep-video) is in effect. As in yt-dlp, the last one that sets or clears it wins.</summary>
    public bool KeepsStreams { get; private set; }

    /// <summary>Every value given for a named option above, in order.</summary>
    public IEnumerable<string> Values(string option) => _items.Where(item => item.Option == option).Select(item => item.Value);

    /// <summary>All arguments before "--" except the given options.</summary>
    public IEnumerable<string> Without(params string[] options) =>
        _items.Where(item => item.Option is null || !options.Contains(item.Option)).SelectMany(item => item.Tokens);

    /// <param name="settings">Supplies the default arguments.</param>
    /// <param name="request">Supplies the download's own arguments.</param>
    /// <param name="ignoreUnreadable">For previews, which use little of this. The download reports the mistake.</param>
    /// <exception cref="FormatException">The arguments have an unmatched quote or lack a value.</exception>
    public static AdvancedArguments Read(AppSettings? settings, DownloadRequest? request, bool ignoreUnreadable = false)
    {
        var tokens = new List<string>();
        foreach (var value in new[] { settings?.AdditionalArguments, request?.AdditionalArguments })
        {
            try { tokens.AddRange(ArgumentTokenizer.Tokenize(value ?? string.Empty)); }
            catch (FormatException) when (ignoreUnreadable) { }
        }

        var result = new AdvancedArguments();
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token == EndOfOptions)
            {
                result.Trailing = tokens[index..];
                break;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var separator = token.IndexOf('=');
                var name = separator < 0 ? token : token[..separator];
                var option = Recognize(name);
                if (option is null)
                {
                    result.AddOther(token);
                    if (IsShortened(name, "--keep-video", "--keep-v")) result.KeepsStreams = true;
                    else if (IsShortened(name, "--no-keep-video", "--no-keep-v")) result.KeepsStreams = false;
                    if (separator < 0 && OptionsWithArgumentsAsValue.Contains(name) && index + 1 < tokens.Count) result.AddOther(tokens[++index]);
                }
                else if (separator >= 0) result.Add(option, token[(separator + 1)..]);
                else if (index + 1 < tokens.Count) result.Add(option, tokens[++index]);
                else if (!ignoreUnreadable) throw new FormatException($"The advanced argument {name} needs a value.");
                continue;
            }

            // One-letter options can be joined, and the last one can have its value attached: -xP folder, -Pfolder.
            var letter = token.Length > 1 && token[0] == '-' ? token.AsSpan(1).IndexOfAny(ShortOptionsWithValue) + 1 : 0;
            if (token.StartsWith('-') && (letter == 0 ? token : token[..letter]).Contains('k')) result.KeepsStreams = true;
            if (letter == 0)
            {
                result.AddOther(token);
                continue;
            }
            var hasNext = index + 1 < tokens.Count;
            var attached = letter + 1 < token.Length;
            if (letter == 1 && token[letter] is 'r' or 'R' or 'N' && (attached || hasNext))
            {
                var option = token[letter] switch { 'r' => "--limit-rate", 'R' => "--retries", _ => "--concurrent-fragments" };
                result.Add(option, attached ? token[2..] : tokens[++index]);
                continue;
            }
            if (token[letter] is not ('P' or 'o'))
            {
                result.AddOther(token);
                if (!attached && hasNext) result.AddOther(tokens[++index]);
                continue;
            }
            if (letter > 1) result.AddOther(token[..letter]);
            if (attached || hasNext) result.Add(token[letter] == 'P' ? Paths : Output, attached ? token[(letter + 1)..] : tokens[++index]);
            else if (!ignoreUnreadable) throw new FormatException($"The advanced argument -{token[letter]} needs a value.");
        }
        return result;
    }

    /// <summary>yt-dlp also accepts a long option that is shortened as far as it stays unambiguous.</summary>
    private static string? Recognize(string name) => name switch
    {
        "--prox" or Proxy => Proxy,
        "--pat" or "--path" or Paths => Paths,
        Output => Output,
        _ => Transfer.Contains(name) ? name : null,
    };

    private static bool IsShortened(string name, string option, string shortest) =>
        name.StartsWith(shortest, StringComparison.Ordinal) && option.StartsWith(name, StringComparison.Ordinal);

    private void AddOther(string token) => _items.Add(new Item(null, string.Empty, [token]));

    private void Add(string option, string value) => _items.Add(new Item(option, value, [option, value]));

    private sealed record Item(string? Option, string Value, string[] Tokens);
}
