using System.Diagnostics;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace Whispernet.Client.Linux.Gui.Feed;

/// <summary>
/// Renders parsed GFM Markdown + inline/display LaTeX AST blocks into MewUI controls.
/// </summary>
public static class FeedMarkdownRenderer
{
    private static readonly Color ColHeader = Color.FromRgb(242, 243, 245);
    private static readonly Color ColBody = Color.FromRgb(219, 222, 225);
    private static readonly Color ColMuted = Color.FromRgb(148, 155, 164);
    private static readonly Color ColCodeBg = Color.FromRgb(24, 25, 29);
    private static readonly Color ColQuoteBg = Color.FromRgb(38, 40, 46);
    private static readonly Color ColAccent = Color.FromRgb(88, 101, 242);
    private static readonly Color ColLink = Color.FromRgb(0, 168, 252);
    private static readonly Color ColGreen = Color.FromRgb(35, 165, 90);
    private static readonly Color ColBorder = Color.FromRgb(58, 61, 69);

    public static FrameworkElement Render(string? markdown)
    {
        IReadOnlyList<MdBlock> blocks = FeedMarkdownParser.Parse(markdown);
        var root = new StackPanel()
            .Vertical()
            .Spacing(10);

        if (blocks.Count == 0)
        {
            root.Add(
                new Label()
                    .Text("Nothing to preview yet.")
                    .FontSize(13)
                    .Foreground(ColMuted)
                    .Italic()
            );
            return root;
        }

        foreach (MdBlock block in blocks)
        {
            root.Add(RenderBlock(block));
        }

        return root;
    }

    private static FrameworkElement RenderBlock(MdBlock block)
    {
        switch (block)
        {
            case MdBlock.Heading h:
            {
                double size = h.Level switch
                {
                    1 => 22,
                    2 => 18,
                    3 => 15,
                    _ => 13.5
                };
                FrameworkElement content = RenderInlines(h.Inlines, size, ColHeader, forceBold: true);
                if (h.Level <= 2)
                {
                    return new StackPanel()
                        .Vertical()
                        .Spacing(4)
                        .Children(
                            content,
                            new Border().Height(1).Background(ColBorder)
                        );
                }
                return content;
            }

            case MdBlock.Paragraph p:
                return RenderInlines(p.Inlines, 13.5, ColBody, forceBold: false);

            case MdBlock.CodeBlock cb:
            {
                var stack = new StackPanel().Vertical().Spacing(4);
                if (!string.IsNullOrWhiteSpace(cb.Language))
                {
                    stack.Add(
                        new Label()
                            .Text(cb.Language.ToUpperInvariant())
                            .FontSize(10)
                            .Bold()
                            .Foreground(ColMuted)
                    );
                }
                stack.Add(
                    new Label()
                        .Text(cb.Code)
                        .FontSize(12)
                        .FontFamily("monospace")
                        .Foreground(ColHeader)
                        .TextWrapping(TextWrapping.Wrap)
                );
                return new Border()
                    .Background(ColCodeBg)
                    .BorderBrush(ColBorder)
                    .BorderThickness(1)
                    .CornerRadius(6)
                    .Padding(12, 10)
                    .Child(stack);
            }

            case MdBlock.MathBlock mb:
            {
                LatexMathRenderer.RenderedMathSvg rendered = LatexMathRenderer.Render(mb.Latex, fontSize: 18, isDisplay: true);
                FrameworkElement inner = rendered.ImageSource is not null
                    ? new Image().Source(rendered.ImageSource).Size(rendered.Width, rendered.Height).CenterHorizontal()
                    : new Label().Text(mb.Latex).FontSize(14).FontFamily("monospace").Foreground(ColHeader).CenterHorizontal();

                return new Border()
                    .Background(ColCodeBg)
                    .BorderBrush(ColBorder)
                    .BorderThickness(1)
                    .CornerRadius(6)
                    .Padding(14, 10)
                    .Child(inner);
            }

            case MdBlock.Blockquote bq:
            {
                var innerStack = new StackPanel().Vertical().Spacing(6);
                foreach (MdBlock child in bq.Children)
                {
                    innerStack.Add(RenderBlock(child));
                }
                return new Border()
                    .Background(ColQuoteBg)
                    .BorderBrush(ColAccent)
                    .BorderThickness(1)
                    .CornerRadius(4)
                    .Padding(12, 8)
                    .Child(innerStack);
            }

            case MdBlock.ListBlock lb:
            {
                var listStack = new StackPanel().Vertical().Spacing(4);
                for (int i = 0; i < lb.Items.Count; i++)
                {
                    MdListItem item = lb.Items[i];
                    FrameworkElement marker;
                    if (item.IsChecked is bool isChecked)
                    {
                        marker = new Border()
                            .Background(isChecked ? ColGreen : ColCodeBg)
                            .BorderBrush(isChecked ? ColGreen : ColMuted)
                            .BorderThickness(1)
                            .CornerRadius(3)
                            .Padding(5, 1)
                            .CenterVertical()
                            .Child(
                                new Label()
                                    .Text(isChecked ? "✓" : " ")
                                    .FontSize(11)
                                    .Bold()
                                    .Foreground(ColHeader)
                            );
                    }
                    else
                    {
                        string bullet = lb.Ordered ? $"{i + 1}." : "•";
                        marker = new Label()
                            .Text(bullet)
                            .FontSize(13.5)
                            .Bold()
                            .Foreground(ColMuted)
                            .Width(20);
                    }

                    var row = new Grid()
                        .Columns("Auto,*")
                        .Spacing(8)
                        .Children(
                            marker.Column(0),
                            RenderInlines(item.Inlines, 13.5, ColBody, forceBold: false).Column(1)
                        );
                    listStack.Add(row);
                }
                return listStack;
            }

            case MdBlock.TableBlock tb:
            {
                int cols = tb.Headers.Count;
                string colDef = string.Join(",", Enumerable.Repeat("*", cols));
                var tableStack = new StackPanel().Vertical().Spacing(0);

                var headerGrid = new Grid().Columns(colDef);
                for (int c = 0; c < cols; c++)
                {
                    headerGrid.Add(
                        new Border()
                            .Background(ColQuoteBg)
                            .BorderBrush(ColBorder)
                            .BorderThickness(1)
                            .Padding(10, 6)
                            .Child(RenderInlines(tb.Headers[c], 13, ColHeader, forceBold: true))
                            .Column(c)
                    );
                }
                tableStack.Add(headerGrid);

                for (int r = 0; r < tb.Rows.Count; r++)
                {
                    IReadOnlyList<IReadOnlyList<MdInline>> rowCells = tb.Rows[r];
                    var rowGrid = new Grid().Columns(colDef);
                    Color rowBg = (r % 2 == 0) ? ColCodeBg : Color.FromRgb(30, 32, 37);
                    for (int c = 0; c < cols; c++)
                    {
                        IReadOnlyList<MdInline> cellInlines = c < rowCells.Count ? rowCells[c] : Array.Empty<MdInline>();
                        rowGrid.Add(
                            new Border()
                                .Background(rowBg)
                                .BorderBrush(ColBorder)
                                .BorderThickness(1)
                                .Padding(10, 6)
                                .Child(RenderInlines(cellInlines, 12.5, ColBody, forceBold: false))
                                .Column(c)
                        );
                    }
                    tableStack.Add(rowGrid);
                }

                return new Border()
                    .BorderBrush(ColBorder)
                    .BorderThickness(1)
                    .CornerRadius(6)
                    .Child(tableStack);
            }

            case MdBlock.HorizontalRule:
                return new Border().Height(1).Background(ColBorder);

            default:
                return new Label().Text(string.Empty);
        }
    }

    private static FrameworkElement RenderInlines(
        IReadOnlyList<MdInline> inlines,
        double fontSize,
        Color defaultColor,
        bool forceBold)
    {
        if (inlines.Count == 0)
        {
            return new Label().Text(string.Empty).FontSize(fontSize);
        }

        if (inlines.Count == 1 && inlines[0] is MdInline.Text singleText)
        {
            var lbl = new Label()
                .Text(singleText.Value)
                .FontSize(fontSize)
                .Foreground(defaultColor)
                .TextWrapping(TextWrapping.Wrap);
            if (forceBold) lbl.Bold();
            return lbl;
        }

        var wrap = new WrapPanel().Spacing(0);
        foreach (MdInline inline in inlines)
        {
            switch (inline)
            {
                case MdInline.Text t:
                    AddWrappedWords(wrap, t.Value, fontSize, defaultColor, forceBold, italic: false, strike: false);
                    break;

                case MdInline.Bold b:
                    AddWrappedWords(wrap, b.Value, fontSize, ColHeader, bold: true, italic: false, strike: false);
                    break;

                case MdInline.Italic it:
                    AddWrappedWords(wrap, it.Value, fontSize, defaultColor, bold: forceBold, italic: true, strike: false);
                    break;

                case MdInline.Strikethrough st:
                    AddWrappedWords(wrap, st.Value, fontSize, ColMuted, bold: false, italic: false, strike: true);
                    break;

                case MdInline.Code c:
                    wrap.Add(
                        new Border()
                            .Background(ColCodeBg)
                            .BorderBrush(ColBorder)
                            .BorderThickness(1)
                            .CornerRadius(4)
                            .Padding(5, 1)
                            .CenterVertical()
                            .Child(
                                new Label()
                                    .Text(c.Value)
                                    .FontSize(Math.Max(11, fontSize - 1.5))
                                    .FontFamily("monospace")
                                    .Foreground(Color.FromRgb(242, 180, 120))
                            )
                    );
                    break;

                case MdInline.Link lk:
                {
                    string targetUrl = lk.Url;
                    var linkBtn = new Button()
                        .Content(lk.Label)
                        .Background(Color.Transparent)
                        .BorderThickness(0)
                        .Padding(2, 0)
                        .FontSize(fontSize)
                        .Foreground(ColLink)
                        .ToolTip(targetUrl)
                        .CenterVertical()
                        .OnClick(() => OpenSafeUrl(targetUrl));
                    if (forceBold) linkBtn.Bold();
                    wrap.Add(linkBtn);
                    break;
                }

                case MdInline.Math m:
                {
                    LatexMathRenderer.RenderedMathSvg rendered = LatexMathRenderer.Render(m.Latex, fontSize: fontSize, isDisplay: false);
                    if (rendered.ImageSource is not null)
                    {
                        wrap.Add(
                            new Image()
                                .Source(rendered.ImageSource)
                                .Size(rendered.Width, rendered.Height)
                                .CenterVertical()
                        );
                    }
                    else
                    {
                        wrap.Add(
                            new Label()
                                .Text($"${m.Latex}$")
                                .FontSize(fontSize)
                                .FontFamily("monospace")
                                .Foreground(ColHeader)
                                .CenterVertical()
                        );
                    }
                    break;
                }
            }
        }

        return wrap;
    }

    private static void AddWrappedWords(
        WrapPanel wrap,
        string text,
        double fontSize,
        Color color,
        bool bold,
        bool italic,
        bool strike)
    {
        if (string.IsNullOrEmpty(text)) return;

        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;

            string token = text[start..i];
            if (strike) token = $"[del: {token}]".Replace("[del: ", "").Replace("]", "");
            var lbl = new Label()
                .Text(token)
                .FontSize(fontSize)
                .Foreground(color)
                .CenterVertical();
            if (bold) lbl.Bold();
            if (italic) lbl.Italic();
            if (strike)
            {
                // Visual strikethrough via muted tone + Unicode combining long stroke overlay
                lbl.Text(ApplyUnicodeStrikethrough(token));
            }
            wrap.Add(lbl);
        }
    }

    private static string ApplyUnicodeStrikethrough(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        var sb = new System.Text.StringBuilder(input.Length * 2);
        foreach (char c in input)
        {
            sb.Append(c);
            if (!char.IsWhiteSpace(c)) sb.Append('\u0336');
        }
        return sb.ToString();
    }

    private static void OpenSafeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri)) return;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
        }
    }
}
