using System.Net;
using System.Text;

namespace RaysLoader.Services;

public enum ReleaseNoteBlockKind
{
    Paragraph,
    Heading,
    ListItem,
    Code,
    Rule,
}

/// <summary>A piece of text with one format. A line feed in the text is a line break.</summary>
public sealed record ReleaseNoteSpan(string Text, bool Bold = false, bool Italic = false, bool Code = false, Uri? Link = null);

/// <param name="Level">1 to 6 for a heading, and the depth from 0 for a list item.</param>
/// <param name="Marker">What stands before a list item, such as a bullet or "2.".</param>
public sealed record ReleaseNoteBlock(ReleaseNoteBlockKind Kind, IReadOnlyList<ReleaseNoteSpan> Spans, int Level = 0, string Marker = "");

/// <summary>
/// The text of a GitHub release as blocks that the app draws itself. It understands the part of
/// Markdown that release notes use. The text is untrusted, so HTML is dropped, images are
/// replaced by their description, only https addresses become links, and the size is limited.
/// </summary>
public sealed class ReleaseNotes
{
    public const int MaximumCharacters = 32_000;
    public const int MaximumBlocks = 300;
    public const int MaximumBlockCharacters = 4_000;
    private const int MaximumNesting = 4;
    private const int MaximumListLevel = 3;

    private ReleaseNotes(IReadOnlyList<ReleaseNoteBlock> blocks, bool isTruncated)
    {
        Blocks = blocks;
        IsTruncated = isTruncated;
    }

    public IReadOnlyList<ReleaseNoteBlock> Blocks { get; }

    /// <summary>The release has more text than the app shows.</summary>
    public bool IsTruncated { get; }
    public bool IsEmpty => Blocks.Count == 0;

    public static ReleaseNotes Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return new ReleaseNotes([], false);
        var truncated = markdown.Length > MaximumCharacters;
        if (truncated) markdown = markdown[..MaximumCharacters];
        return new BlockReader(truncated).Read(RemoveComments(markdown.ReplaceLineEndings("\n")));
    }

    private static string RemoveComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var position = 0;
        while (true)
        {
            var start = text.IndexOf("<!--", position, StringComparison.Ordinal);
            if (start < 0) return result.Append(text, position, text.Length - position).ToString();
            result.Append(text, position, start - position);
            var end = text.IndexOf("-->", start + 4, StringComparison.Ordinal);
            if (end < 0) return result.ToString();
            position = end + 3;
        }
    }

    private sealed class BlockReader(bool truncated)
    {
        private readonly List<ReleaseNoteBlock> _blocks = [];
        private readonly StringBuilder _text = new();
        private ReleaseNoteBlockKind _kind = ReleaseNoteBlockKind.Paragraph;
        private int _level;
        private string _marker = string.Empty;
        private bool _truncated = truncated;

        public ReleaseNotes Read(string markdown)
        {
            string? fence = null;
            foreach (var line in markdown.Split('\n'))
            {
                if (_blocks.Count >= MaximumBlocks)
                {
                    _truncated = true;
                    _text.Clear();
                    break;
                }

                var content = line.Trim();
                if (fence is not null)
                {
                    if (content.StartsWith(fence, StringComparison.Ordinal) && content.Trim(fence[0]).Length == 0)
                    {
                        fence = null;
                        Flush();
                    }
                    else AppendLine(line.TrimEnd());
                    continue;
                }

                if (content.StartsWith("```", StringComparison.Ordinal) || content.StartsWith("~~~", StringComparison.Ordinal))
                {
                    Flush();
                    fence = content[..3];
                    _kind = ReleaseNoteBlockKind.Code;
                    continue;
                }

                while (content.StartsWith('>')) content = content[1..].TrimStart();
                if (content.Length == 0) Flush();
                else if (IsRule(content))
                {
                    Flush();
                    _blocks.Add(new ReleaseNoteBlock(ReleaseNoteBlockKind.Rule, []));
                }
                else if (TryReadHeading(content, out var level, out var heading))
                {
                    Flush();
                    (_kind, _level) = (ReleaseNoteBlockKind.Heading, level);
                    AppendLine(heading);
                    Flush();
                }
                else if (TryReadListItem(content, out var marker, out var item))
                {
                    Flush();
                    (_kind, _level, _marker) = (ReleaseNoteBlockKind.ListItem, ListLevel(line), marker);
                    AppendLine(item);
                }
                else AppendLine(content);
            }

            Flush();
            return new ReleaseNotes(_blocks, _truncated);
        }

        private void AppendLine(string line)
        {
            if (_text.Length > 0) _text.Append('\n');
            _text.Append(line);
        }

        private void Flush()
        {
            if (_text.Length > MaximumBlockCharacters)
            {
                _text.Length = MaximumBlockCharacters;
                _truncated = true;
            }

            if (_text.Length > 0)
            {
                var text = _text.ToString();
                IReadOnlyList<ReleaseNoteSpan> spans = _kind is not ReleaseNoteBlockKind.Code
                    ? InlineReader.Read(text)
                    : [new ReleaseNoteSpan(Clean(text), Code: true)];
                if (spans.Any(span => !string.IsNullOrWhiteSpace(span.Text)))
                    _blocks.Add(new ReleaseNoteBlock(_kind, spans, _level, _marker));
            }

            _text.Clear();
            (_kind, _level, _marker) = (ReleaseNoteBlockKind.Paragraph, 0, string.Empty);
        }

        private static bool IsRule(string content)
        {
            if (content[0] is not ('-' or '*' or '_')) return false;
            var marks = content.Replace(" ", string.Empty);
            return marks.Length >= 3 && marks.All(character => character == content[0]);
        }

        private static bool TryReadHeading(string content, out int level, out string heading)
        {
            level = 0;
            while (level < content.Length && content[level] == '#') level++;
            var isHeading = level is >= 1 and <= 6 && level < content.Length && char.IsWhiteSpace(content[level]);
            heading = isHeading ? content[level..].Trim() : string.Empty;
            // "## Title ##" closes the heading. "C#" does not.
            var end = heading.TrimEnd('#');
            if (end.Length < heading.Length && end.EndsWith(' ')) heading = end.TrimEnd();
            return isHeading;
        }

        private static bool TryReadListItem(string content, out string marker, out string item)
        {
            marker = item = string.Empty;
            var length = 0;
            if (content[0] is '-' or '*' or '+')
            {
                marker = "•";
                length = 1;
            }
            else
            {
                while (length < content.Length && length < 9 && char.IsAsciiDigit(content[length])) length++;
                if (length == 0 || length == content.Length || content[length] is not ('.' or ')')) return false;
                marker = $"{content[..length]}.";
                length++;
            }

            if (length >= content.Length || !char.IsWhiteSpace(content[length])) return false;
            item = content[length..].Trim();
            return item.Length > 0;
        }

        private static int ListLevel(string line)
        {
            var indent = 0;
            foreach (var character in line)
            {
                if (character == ' ') indent++;
                else if (character == '\t') indent += 4;
                else break;
            }
            return Math.Min(indent / 2, MaximumListLevel);
        }
    }

    /// <summary>Reads emphasis, code and links. Every search ends with the block, which has a limited size.</summary>
    private sealed class InlineReader
    {
        private readonly List<ReleaseNoteSpan> _spans = [];
        private readonly StringBuilder _pending = new();

        public static IReadOnlyList<ReleaseNoteSpan> Read(string text)
        {
            var reader = new InlineReader();
            reader.Read(text, new ReleaseNoteSpan(string.Empty), 0);
            return reader._spans;
        }

        private void Read(string text, ReleaseNoteSpan format, int depth)
        {
            var position = 0;
            while (position < text.Length)
            {
                var length = depth < MaximumNesting ? ReadMarkup(text, position, format, depth) : 0;
                if (length == 0)
                {
                    _pending.Append(text[position]);
                    length = 1;
                }
                position += length;
            }
            Emit(format);
        }

        /// <summary>Returns how many characters were used, or 0 when the text at the position is not markup.</summary>
        private int ReadMarkup(string text, int position, ReleaseNoteSpan format, int depth)
        {
            var current = text[position];
            switch (current)
            {
                case '\\' when position + 1 < text.Length && char.IsAsciiLetterOrDigit(text[position + 1]) is false && text[position + 1] is > ' ' and < '\x7f':
                    _pending.Append(text[position + 1]);
                    return 2;
                case '`':
                    return ReadCode(text, position, format);
                case '!' when position + 1 < text.Length && text[position + 1] == '[' && TryReadLink(text, position + 1, out var description, out _, out var imageLength):
                    // Never fetched. Its description says what it showed.
                    Nested(description, format, format, depth);
                    return imageLength + 1;
                case '[' when TryReadLink(text, position, out var label, out var target, out var linkLength):
                    Nested(label, format, format with { Link = format.Link ?? target }, depth);
                    return linkLength;
                case '<':
                    return ReadTag(text, position, format);
                case 'h' when format.Link is null && (position == 0 || !char.IsLetterOrDigit(text[position - 1])):
                    return ReadAddress(text, position, format);
                case '*' or '_' or '~':
                    return ReadEmphasis(text, position, format, depth);
                default:
                    return 0;
            }
        }

        private void Nested(string text, ReleaseNoteSpan outer, ReleaseNoteSpan inner, int depth)
        {
            Emit(outer);
            Read(text, inner, depth + 1);
        }

        private int ReadCode(string text, int position, ReleaseNoteSpan format)
        {
            var ticks = CountRun(text, position);
            var mark = new string('`', ticks);
            var end = text.IndexOf(mark, position + ticks, StringComparison.Ordinal);
            if (end < 0)
            {
                _pending.Append(mark);
                return ticks;
            }

            Emit(format);
            Add(Clean(text[(position + ticks)..end].Trim()), format with { Code = true });
            return end + ticks - position;
        }

        private int ReadEmphasis(string text, int position, ReleaseNoteSpan format, int depth)
        {
            var run = CountRun(text, position);
            var mark = text[position];
            var after = position + run;
            var opens = after < text.Length && !char.IsWhiteSpace(text[after]) && run <= 3 && (mark != '~' || run == 2) &&
                // A name such as yt_dlp is not emphasis.
                (mark != '_' || position == 0 || !char.IsLetterOrDigit(text[position - 1]));
            var end = opens ? FindClosing(text, after, mark, run) : -1;
            if (end < 0)
            {
                _pending.Append(text, position, run);
                return run;
            }

            Nested(text[after..end], format, mark == '~' ? format : format with
            {
                Bold = format.Bold || run >= 2,
                Italic = format.Italic || run is 1 or 3,
            }, depth);
            return end + run - position;
        }

        private static int FindClosing(string text, int start, char mark, int run)
        {
            for (var index = start; index < text.Length; index++)
            {
                if (text[index] == '\\')
                {
                    index++;
                    continue;
                }
                if (text[index] == '`')
                {
                    // A mark inside code does not close anything.
                    var ticks = CountRun(text, index);
                    var end = text.IndexOf(new string('`', ticks), index + ticks, StringComparison.Ordinal);
                    index = end < 0 ? index + ticks - 1 : end + ticks - 1;
                    continue;
                }
                if (text[index] != mark) continue;
                var length = CountRun(text, index);
                var next = index + length;
                if (length == run && index > start && !char.IsWhiteSpace(text[index - 1]) &&
                    (mark != '_' || next == text.Length || !char.IsLetterOrDigit(text[next]))) return index;
                index = next - 1;
            }
            return -1;
        }

        /// <summary>Drops a tag and keeps the text around it. An address in angle brackets is a link.</summary>
        private int ReadTag(string text, int position, ReleaseNoteSpan format)
        {
            if (position + 1 >= text.Length || !(char.IsAsciiLetter(text[position + 1]) || text[position + 1] is '/' or '!' or '?')) return 0;
            var end = text.IndexOf('>', position + 1);
            if (end < 0) return 0;
            var content = text[(position + 1)..end];
            if (TryCreateLink(content, out var link))
            {
                Emit(format);
                Add(Clean(content), format with { Link = format.Link ?? link });
            }
            else if (content.StartsWith("br", StringComparison.OrdinalIgnoreCase) && content[2..].Trim(' ', '/').Length == 0) _pending.Append('\n');
            return end + 1 - position;
        }

        private int ReadAddress(string text, int position, ReleaseNoteSpan format)
        {
            if (string.CompareOrdinal(text, position, "https://", 0, 8) != 0) return 0;
            var end = position;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('<' or '>' or '"' or '`' or '[' or ']' or '*')) end++;
            var address = text[position..end].TrimEnd('.', ',', ';', ':', '!', '?', '\'', '_', '~');
            if (address.EndsWith(')') && !address.Contains('(')) address = address.TrimEnd(')');
            if (!TryCreateLink(address, out var link)) return 0;
            Emit(format);
            Add(Clean(address), format with { Link = link });
            return address.Length;
        }

        private static bool TryReadLink(string text, int position, out string label, out Uri? target, out int length)
        {
            (label, target, length) = (string.Empty, null, 0);
            var labelEnd = FindPair(text, position, '[', ']');
            if (labelEnd < 0 || labelEnd + 1 >= text.Length || text[labelEnd + 1] != '(') return false;
            var targetEnd = FindPair(text, labelEnd + 1, '(', ')');
            if (targetEnd < 0) return false;
            label = text[(position + 1)..labelEnd];
            // A title can follow the address.
            var address = text[(labelEnd + 2)..targetEnd].Trim().Split([' ', '\n', '\t'], 2)[0].Trim('<', '>');
            if (TryCreateLink(address, out var link)) target = link;
            length = targetEnd + 1 - position;
            return true;
        }

        private static int FindPair(string text, int position, char open, char close)
        {
            var depth = 0;
            for (var index = position; index < text.Length; index++)
            {
                if (text[index] == '\\') index++;
                else if (text[index] == open) depth++;
                else if (text[index] == close && --depth == 0) return index;
            }
            return -1;
        }

        private static int CountRun(string text, int position)
        {
            var end = position;
            while (end < text.Length && text[end] == text[position]) end++;
            return end - position;
        }

        private void Emit(ReleaseNoteSpan format)
        {
            if (_pending.Length == 0) return;
            var text = Clean(WebUtility.HtmlDecode(_pending.ToString()));
            _pending.Clear();
            Add(text, format);
        }

        private void Add(string text, ReleaseNoteSpan format)
        {
            if (text.Length > 0) _spans.Add(format with { Text = text });
        }
    }

    /// <summary>Only a plain https address opens from the app, never a file, a script or another program.</summary>
    private static bool TryCreateLink(string address, out Uri? link)
    {
        link = null;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host.Length == 0 || uri.UserInfo.Length > 0) return false;
        link = uri;
        return true;
    }

    /// <summary>Removes control characters and the ones that change the direction of the text around them.</summary>
    private static string Clean(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\t') result.Append("    ");
            else if (character == '\n') result.Append(character);
            else if (char.IsSurrogate(character))
            {
                // Half of a pair can be left at the end of a text that was cut off.
                if (index + 1 < text.Length && char.IsSurrogatePair(character, text[index + 1])) result.Append(character).Append(text[++index]);
            }
            else if (char.IsControl(character) || character is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\uFEFF') continue;
            else result.Append(character);
        }
        return result.ToString();
    }
}
