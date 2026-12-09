using System.Text;

namespace Whispernet.Client.Linux.Gui.Feed;

public enum MdTableAlign
{
    Left = 0,
    Center = 1,
    Right = 2
}

public abstract record MdInline
{
    public sealed record Text(string Value) : MdInline;
    public sealed record Bold(string Value) : MdInline;
    public sealed record Italic(string Value) : MdInline;
    public sealed record Strikethrough(string Value) : MdInline;
    public sealed record Code(string Value) : MdInline;
    public sealed record Link(string Label, string Url) : MdInline;
    public sealed record Math(string Latex) : MdInline;
}

public sealed record MdListItem(bool? IsChecked, IReadOnlyList<MdInline> Inlines);

public abstract record MdBlock
{
    public sealed record Heading(int Level, IReadOnlyList<MdInline> Inlines) : MdBlock;
    public sealed record Paragraph(IReadOnlyList<MdInline> Inlines) : MdBlock;
    public sealed record CodeBlock(string? Language, string Code) : MdBlock;
    public sealed record MathBlock(string Latex) : MdBlock;
    public sealed record Blockquote(IReadOnlyList<MdBlock> Children) : MdBlock;
    public sealed record ListBlock(bool Ordered, IReadOnlyList<MdListItem> Items) : MdBlock;
    public sealed record TableBlock(
        IReadOnlyList<MdTableAlign> Alignments,
        IReadOnlyList<IReadOnlyList<MdInline>> Headers,
        IReadOnlyList<IReadOnlyList<IReadOnlyList<MdInline>>> Rows) : MdBlock;
    public sealed record HorizontalRule : MdBlock;
}

/// <summary>
/// GitHub Flavored Markdown (GFM) + inline/display LaTeX ($...$ / $$...$$) parser.
/// </summary>
public static class FeedMarkdownParser
{
    public static IReadOnlyList<MdBlock> Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return Array.Empty<MdBlock>();
        }

        string normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        var blocks = new List<MdBlock>();
        int i = 0;

        while (i < lines.Length)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                i++;
                continue;
            }

            // 1. Fenced code block ```lang
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                string? lang = trimmed.Length > 3 ? trimmed[3..].Trim() : null;
                if (string.IsNullOrWhiteSpace(lang)) lang = null;
                var codeSb = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    if (codeSb.Length > 0) codeSb.Append('\n');
                    codeSb.Append(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;
                blocks.Add(new MdBlock.CodeBlock(lang, codeSb.ToString()));
                continue;
            }

            // 2. Display math block $$...$$
            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                if (trimmed.Length > 4 && trimmed.EndsWith("$$", StringComparison.Ordinal))
                {
                    blocks.Add(new MdBlock.MathBlock(trimmed[2..^2].Trim()));
                    i++;
                    continue;
                }

                var mathSb = new StringBuilder();
                string firstRest = trimmed[2..].Trim();
                if (!string.IsNullOrEmpty(firstRest)) mathSb.Append(firstRest);
                i++;
                while (i < lines.Length)
                {
                    string cur = lines[i].Trim();
                    if (cur.EndsWith("$$", StringComparison.Ordinal))
                    {
                        string before = cur[..^2].Trim();
                        if (!string.IsNullOrEmpty(before))
                        {
                            if (mathSb.Length > 0) mathSb.Append('\n');
                            mathSb.Append(before);
                        }
                        i++;
                        break;
                    }
                    if (mathSb.Length > 0) mathSb.Append('\n');
                    mathSb.Append(lines[i]);
                    i++;
                }
                blocks.Add(new MdBlock.MathBlock(mathSb.ToString().Trim()));
                continue;
            }

            // 3. Horizontal rule
            if (IsHorizontalRule(trimmed))
            {
                blocks.Add(new MdBlock.HorizontalRule());
                i++;
                continue;
            }

            // 4. Heading #..######
            if (TryParseHeading(trimmed, out int level, out string headingText))
            {
                blocks.Add(new MdBlock.Heading(level, ParseInlines(headingText)));
                i++;
                continue;
            }

            // 5. Blockquote > ...
            if (trimmed.StartsWith('>'))
            {
                var quoteSb = new StringBuilder();
                while (i < lines.Length && lines[i].Trim().StartsWith('>'))
                {
                    string qLine = lines[i].Trim();
                    string content = qLine.Length > 1 ? qLine[1..].TrimStart() : string.Empty;
                    if (quoteSb.Length > 0) quoteSb.Append('\n');
                    quoteSb.Append(content);
                    i++;
                }
                blocks.Add(new MdBlock.Blockquote(Parse(quoteSb.ToString())));
                continue;
            }

            // 6. GFM Table
            if (i + 1 < lines.Length && trimmed.Contains('|') && IsTableSeparatorLine(lines[i + 1]))
            {
                List<string> headerCells = SplitTableRow(trimmed);
                List<MdTableAlign> alignments = ParseTableAlignments(lines[i + 1], headerCells.Count);
                var headers = headerCells.Select(ParseInlines).ToList();
                var rows = new List<IReadOnlyList<IReadOnlyList<MdInline>>>();
                i += 2;
                while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && lines[i].Contains('|'))
                {
                    List<string> rowCells = SplitTableRow(lines[i].Trim());
                    while (rowCells.Count < headerCells.Count) rowCells.Add(string.Empty);
                    if (rowCells.Count > headerCells.Count) rowCells = rowCells.Take(headerCells.Count).ToList();
                    rows.Add(rowCells.Select(ParseInlines).ToList());
                    i++;
                }
                blocks.Add(new MdBlock.TableBlock(alignments, headers, rows));
                continue;
            }

            // 7. Bullet / Task / Ordered list
            if (TryParseListItem(trimmed, out bool ordered, out bool? isChecked, out string itemText))
            {
                var items = new List<MdListItem> { new(isChecked, ParseInlines(itemText)) };
                i++;
                while (i < lines.Length &&
                       TryParseListItem(lines[i].Trim(), out bool nextOrdered, out bool? nextChecked, out string nextText) &&
                       nextOrdered == ordered)
                {
                    items.Add(new MdListItem(nextChecked, ParseInlines(nextText)));
                    i++;
                }
                blocks.Add(new MdBlock.ListBlock(ordered, items));
                continue;
            }

            // 8. Paragraph (consume consecutive plain lines)
            var paraSb = new StringBuilder(trimmed);
            i++;
            while (i < lines.Length)
            {
                string next = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(next) ||
                    next.StartsWith("```", StringComparison.Ordinal) ||
                    next.StartsWith("$$", StringComparison.Ordinal) ||
                    next.StartsWith('>') ||
                    IsHorizontalRule(next) ||
                    TryParseHeading(next, out _, out _) ||
                    TryParseListItem(next, out _, out _, out _) ||
                    (i + 1 < lines.Length && next.Contains('|') && IsTableSeparatorLine(lines[i + 1])))
                {
                    break;
                }
                paraSb.Append(' ').Append(next);
                i++;
            }
            blocks.Add(new MdBlock.Paragraph(ParseInlines(paraSb.ToString())));
        }

        return blocks;
    }

    public static IReadOnlyList<MdInline> ParseInlines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<MdInline>();
        }

        var result = new List<MdInline>();
        var plain = new StringBuilder();
        int i = 0;

        void FlushPlain()
        {
            if (plain.Length > 0)
            {
                result.Add(new MdInline.Text(plain.ToString()));
                plain.Clear();
            }
        }

        while (i < text.Length)
        {
            char c = text[i];

            // Escaped character (e.g. \$)
            if (c == '\\' && i + 1 < text.Length && text[i + 1] is '$' or '*' or '_' or '`' or '~' or '[' or '\\')
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Inline LaTeX $...$ (currency guard: opening $ cannot be followed by space or digit-only price without closing $)
            if (c == '$' && (i + 1 >= text.Length || text[i + 1] != '$'))
            {
                int close = FindClosingInlineMath(text, i + 1);
                if (close > i + 1)
                {
                    string latex = text[(i + 1)..close].Trim();
                    if (!string.IsNullOrEmpty(latex) && !IsLikelyCurrency(text, i, close))
                    {
                        FlushPlain();
                        result.Add(new MdInline.Math(latex));
                        i = close + 1;
                        continue;
                    }
                }
            }

            // Inline code `...`
            if (c == '`')
            {
                int close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    result.Add(new MdInline.Code(text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            // Bold **...** or __...__
            if (i + 1 < text.Length && ((c == '*' && text[i + 1] == '*') || (c == '_' && text[i + 1] == '_')))
            {
                string delim = text.Substring(i, 2);
                int close = text.IndexOf(delim, i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    result.Add(new MdInline.Bold(text[(i + 2)..close]));
                    i = close + 2;
                    continue;
                }
            }

            // Strikethrough ~~...~~
            if (i + 1 < text.Length && c == '~' && text[i + 1] == '~')
            {
                int close = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain();
                    result.Add(new MdInline.Strikethrough(text[(i + 2)..close]));
                    i = close + 2;
                    continue;
                }
            }

            // Italic *...* or _..._
            if (c is '*' or '_')
            {
                int close = text.IndexOf(c, i + 1);
                if (close > i + 1 && !char.IsWhiteSpace(text[i + 1]) && !char.IsWhiteSpace(text[close - 1]))
                {
                    FlushPlain();
                    result.Add(new MdInline.Italic(text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }

            // Link [label](url)
            if (c == '[')
            {
                int closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    int closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        FlushPlain();
                        string label = text[(i + 1)..closeBracket];
                        string url = text[(closeBracket + 2)..closeParen].Trim();
                        result.Add(new MdInline.Link(label, url));
                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            plain.Append(c);
            i++;
        }

        FlushPlain();
        return result;
    }

    private static int FindClosingInlineMath(string text, int start)
    {
        if (start >= text.Length || char.IsWhiteSpace(text[start]))
        {
            return -1;
        }

        for (int idx = start; idx < text.Length; idx++)
        {
            if (text[idx] == '\\')
            {
                idx++;
                continue;
            }
            if (text[idx] == '$')
            {
                if (idx > start && !char.IsWhiteSpace(text[idx - 1]))
                {
                    return idx;
                }
                return -1;
            }
        }
        return -1;
    }

    private static bool IsLikelyCurrency(string text, int openDollar, int closeDollar)
    {
        string inner = text[(openDollar + 1)..closeDollar];
        // e.g. "$5 and $10" -> inner is "5 and " (ends with space -> already rejected, or "5.00" with space after)
        return inner.Length > 0 && char.IsDigit(inner[0]) && inner.Contains(' ');
    }

    private static bool IsHorizontalRule(string trimmed)
    {
        if (trimmed.Length < 3) return false;
        char ch = trimmed[0];
        if (ch is not ('-' or '*' or '_')) return false;
        int count = 0;
        foreach (char c in trimmed)
        {
            if (c == ch) count++;
            else if (!char.IsWhiteSpace(c)) return false;
        }
        return count >= 3;
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        int i = 0;
        while (i < trimmed.Length && i < 6 && trimmed[i] == '#') i++;
        if (i == 0 || i >= trimmed.Length || trimmed[i] != ' ') return false;
        level = i;
        text = trimmed[(i + 1)..].Trim();
        return true;
    }

    private static bool TryParseListItem(string trimmed, out bool ordered, out bool? isChecked, out string text)
    {
        ordered = false;
        isChecked = null;
        text = string.Empty;

        string? afterMarker = null;
        if (trimmed.Length >= 2 && trimmed[0] is '-' or '*' && trimmed[1] == ' ')
        {
            ordered = false;
            afterMarker = trimmed[2..];
        }
        else
        {
            int dot = trimmed.IndexOf(". ", StringComparison.Ordinal);
            if (dot > 0 && dot <= 3 && trimmed[..dot].All(char.IsDigit))
            {
                ordered = true;
                afterMarker = trimmed[(dot + 2)..];
            }
        }

        if (afterMarker is null) return false;

        if (afterMarker.StartsWith("[ ] ", StringComparison.Ordinal))
        {
            isChecked = false;
            text = afterMarker[4..];
        }
        else if (afterMarker.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase))
        {
            isChecked = true;
            text = afterMarker[4..];
        }
        else
        {
            text = afterMarker;
        }
        return true;
    }

    private static bool IsTableSeparatorLine(string line)
    {
        string t = line.Trim();
        if (!t.Contains('|') || !t.Contains('-')) return false;
        foreach (char c in t)
        {
            if (c is not ('|' or '-' or ':' or ' ' or '\t')) return false;
        }
        return true;
    }

    private static List<string> SplitTableRow(string row)
    {
        string t = row.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return t.Split('|').Select(static c => c.Trim()).ToList();
    }

    private static List<MdTableAlign> ParseTableAlignments(string separatorLine, int colCount)
    {
        List<string> cols = SplitTableRow(separatorLine);
        var result = new List<MdTableAlign>(colCount);
        for (int c = 0; c < colCount; c++)
        {
            string cell = c < cols.Count ? cols[c] : "---";
            bool left = cell.StartsWith(':');
            bool right = cell.EndsWith(':');
            result.Add((left, right) switch
            {
                (true, true) => MdTableAlign.Center,
                (false, true) => MdTableAlign.Right,
                _ => MdTableAlign.Left
            });
        }
        return result;
    }
}
