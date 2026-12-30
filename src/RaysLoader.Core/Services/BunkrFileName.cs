using System.Text;
using System.Text.RegularExpressions;
using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>Turns a name from the site into one plain Windows file name. The name is untrusted.</summary>
internal static partial class BunkrFileName
{
    // Leaves room for the number that a second file with the same name gets.
    private const int MaximumStemLength = 200;

    /// <summary>
    /// Returns null when the extension is not one of the given kind. Windows decides by the
    /// extension how to open a file, so a "video" must not turn out to be a program.
    /// </summary>
    public static string? Create(string name, BunkrMediaKind kind)
    {
        var clean = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (!BunkrListingParser.IsHidden(rune)) clean.Append(rune);
        }

        var text = clean.ToString().Trim();
        var dot = text.LastIndexOf('.');
        if (dot < 0 || BunkrListingParser.ClassifyExtension(text[(dot + 1)..].ToLowerInvariant()) != kind) return null;

        var stem = string.Concat(text[..dot].Select(character => BunkrListingParser.UnsafeNameCharacters.Contains(character) ? '_' : character));
        stem = BunkrListingParser.Shorten(stem.Trim(), MaximumStemLength).TrimEnd(' ', '.');
        if (stem.Length == 0) stem = "Bunkr file";
        else if (DeviceNameRegex().IsMatch(stem)) stem = "_" + stem;
        return stem + text[dot..];
    }

    // Windows opens a device for these names, whatever follows the first dot.
    [GeneratedRegex(@"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3]) *(?:\.|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DeviceNameRegex();
}
