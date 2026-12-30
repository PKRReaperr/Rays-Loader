using System.Text.RegularExpressions;

namespace RaysLoader.Services;

/// <summary>
/// Hides proxy credentials in text that Ray's Loader shows, logs, or puts in an error.
/// yt-dlp repeats the proxy address in some errors and in its verbose output.
/// </summary>
internal sealed partial class CredentialRedactor
{
    private const string Mask = "***";
    // Masking a very short password on its own would also mask ordinary text.
    private const int MinimumPasswordLength = 4;
    private readonly string[] _secrets;

    public CredentialRedactor(params string?[] proxies) => _secrets = proxies
        .SelectMany(FindSecrets)
        .Distinct(StringComparer.Ordinal)
        .OrderByDescending(secret => secret.Length)
        .ToArray();

    public string Redact(string text)
    {
        foreach (var secret in _secrets) text = text.Replace(secret, Mask, StringComparison.Ordinal);
        return text.Contains('@') ? UrlUserInfoRegex().Replace(text, Mask) : text;
    }

    private static IEnumerable<string> FindSecrets(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) yield break;
        var start = proxy.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0 ? scheme + 3 : 0;
        var end = proxy.LastIndexOf('@');
        if (end <= start) yield break;

        var userInfo = proxy[start..end].Trim();
        yield return userInfo;
        var separator = userInfo.IndexOf(':');
        var password = separator < 0 ? string.Empty : userInfo[(separator + 1)..];
        if (password.Length < MinimumPasswordLength) yield break;
        yield return password;
        // yt-dlp may print the password with its percent escapes decoded.
        if (Uri.UnescapeDataString(password) is { Length: >= MinimumPasswordLength } decoded) yield return decoded;
    }

    [GeneratedRegex(@"(?<=://)[^\s/?#'""@]+(?=@)")]
    private static partial Regex UrlUserInfoRegex();
}
