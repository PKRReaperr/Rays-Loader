namespace RaysLoader.Services;

/// <summary>Tells which links belong to the same website, so that one site does not get every request at once.</summary>
internal static class MediaSite
{
    /// <summary>
    /// How many analyses one site gets at the same time, and how many of its downloads run before
    /// those of other sites go first.
    /// </summary>
    public const int PreferredConcurrency = 2;

    /// <summary>The site without its subdomain. It does not know every public suffix: joining two sites only makes them take turns.</summary>
    public static string KeyOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (uri.HostNameType is not UriHostNameType.Dns) return host;
        if (host is "youtu.be" or "youtube-nocookie.com" or "www.youtube-nocookie.com") return "youtube.com";
        var labels = host.Split('.');
        // Such as example.co.uk and example.com.au.
        var count = labels.Length > 2 && labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        return labels.Length <= count ? host : string.Join('.', labels[^count..]);
    }
}
