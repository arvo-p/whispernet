using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;

namespace Whispernet.Client.Linux.Gui.Feed;

public sealed record FeedArticleModel(
    string Id,
    string Title,
    string Author,
    string BodyMarkdown,
    DateTimeOffset PublishedAtUtc);

public sealed class FeedViewHostCallbacks
{
    public Action<FeedArticleModel>? OnEditRequested { get; init; }
    public Action<string?, string, string>? OnPublish { get; init; }
    public Action? OnCancel { get; init; }
    public Action? OnPopOutWindow { get; init; }
    public Action? OnPopOutFloating { get; init; }
}

/// <summary>
/// Undoable Markdown/LaTeX formatting helpers & keyboard shortcuts for MultiLineTextBox.
/// </summary>
public static class MarkdownEditorActions
{
    public static void AttachShortcuts(MultiLineTextBox editor, Action? onPublish = null)
    {
        editor.KeyDown += e =>
        {
            if (!e.PrimaryKey) return;

            if (e.ShiftKey)
            {
                switch (e.Key)
                {
                    case Key.M:
                        WrapSelection(editor, "$$\n", "\n$$", "\\sum_{i=1}^{n} x_i");
                        e.Handled = true;
                        break;
                    case Key.S:
                        WrapSelection(editor, "~~", "~~", "strikethrough");
                        e.Handled = true;
                        break;
                    case Key.T:
                        ToggleLinePrefix(editor, "- [ ] ");
                        e.Handled = true;
                        break;
                }
            }
            else
            {
                switch (e.Key)
                {
                    case Key.M:
                        WrapSelection(editor, "$", "$", "x^2");
                        e.Handled = true;
                        break;
                    case Key.B:
                        WrapSelection(editor, "**", "**", "bold");
                        e.Handled = true;
                        break;
                    case Key.I:
                        WrapSelection(editor, "*", "*", "italic");
                        e.Handled = true;
                        break;
                    case Key.E:
                    {
                        string sel = GetSelectedTextSafe(editor);
                        if (sel.Contains('\n'))
                            WrapSelection(editor, "```\n", "\n```", "code");
                        else
                            WrapSelection(editor, "`", "`", "code");
                        e.Handled = true;
                        break;
                    }
                    case Key.K:
                        WrapSelection(editor, "[", "](https://)", "link text");
                        e.Handled = true;
                        break;
                    case Key.D1:
                        ToggleHeading(editor, 1);
                        e.Handled = true;
                        break;
                    case Key.D2:
                        ToggleHeading(editor, 2);
                        e.Handled = true;
                        break;
                    case Key.D3:
                        ToggleHeading(editor, 3);
                        e.Handled = true;
                        break;
                    case Key.Enter:
                        onPublish?.Invoke();
                        e.Handled = true;
                        break;
                }
            }
        };
    }

    public static (int Start, int Length) GetNormalizedSelection(MultiLineTextBox editor)
    {
        string doc = editor.Text ?? string.Empty;
        string sel = editor.SelectedText ?? string.Empty;
        int caret = Math.Clamp(editor.CaretPosition, 0, doc.Length);
        if (string.IsNullOrEmpty(sel))
        {
            return (caret, 0);
        }

        if (caret >= sel.Length && doc.AsSpan(caret - sel.Length, sel.Length).SequenceEqual(sel))
        {
            return (caret - sel.Length, sel.Length);
        }

        if (caret + sel.Length <= doc.Length && doc.AsSpan(caret, sel.Length).SequenceEqual(sel))
        {
            return (caret, sel.Length);
        }

        int idx = doc.IndexOf(sel, StringComparison.Ordinal);
        return idx >= 0 ? (idx, sel.Length) : (caret, 0);
    }

    public static string GetSelectedTextSafe(MultiLineTextBox editor)
        => editor.SelectedText ?? string.Empty;

    public static void WrapSelection(MultiLineTextBox editor, string prefix, string suffix, string placeholder)
    {
        (int start, int len) = GetNormalizedSelection(editor);
        string selected = len > 0 ? (editor.SelectedText ?? string.Empty) : string.Empty;
        string inner = len > 0 ? selected : placeholder;
        string replacement = prefix + inner + suffix;
        editor.ReplaceRange(start, len, replacement);
        editor.Select(start + prefix.Length, inner.Length);
        editor.Focus();
    }

    public static void ToggleHeading(MultiLineTextBox editor, int level)
    {
        string targetPrefix = new string('#', Math.Clamp(level, 1, 6)) + " ";
        string doc = editor.Text ?? string.Empty;
        (int selStart, int selLen) = GetNormalizedSelection(editor);
        int selEnd = selStart + selLen;

        int lineStart = selStart > 0 ? doc.LastIndexOf('\n', selStart - 1) + 1 : 0;
        int lineEnd = selEnd < doc.Length ? doc.IndexOf('\n', selEnd) : -1;
        if (lineEnd < 0) lineEnd = doc.Length;

        string block = doc[lineStart..lineEnd];
        string[] lines = block.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.StartsWith(targetPrefix, StringComparison.Ordinal))
            {
                lines[i] = l[targetPrefix.Length..];
            }
            else
            {
                int existingHashes = 0;
                while (existingHashes < l.Length && existingHashes < 6 && l[existingHashes] == '#') existingHashes++;
                if (existingHashes > 0 && existingHashes < l.Length && l[existingHashes] == ' ')
                {
                    lines[i] = targetPrefix + l[(existingHashes + 1)..];
                }
                else
                {
                    lines[i] = targetPrefix + l;
                }
            }
        }

        string updated = string.Join('\n', lines);
        editor.ReplaceRange(lineStart, lineEnd - lineStart, updated);
        editor.Select(lineStart, updated.Length);
        editor.Focus();
    }

    public static void ToggleLinePrefix(MultiLineTextBox editor, string prefix)
    {
        string doc = editor.Text ?? string.Empty;
        (int selStart, int selLen) = GetNormalizedSelection(editor);
        int selEnd = selStart + selLen;

        int lineStart = selStart > 0 ? doc.LastIndexOf('\n', selStart - 1) + 1 : 0;
        int lineEnd = selEnd < doc.Length ? doc.IndexOf('\n', selEnd) : -1;
        if (lineEnd < 0) lineEnd = doc.Length;

        string block = doc[lineStart..lineEnd];
        string[] lines = block.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = lines[i].StartsWith(prefix, StringComparison.Ordinal)
                ? lines[i][prefix.Length..]
                : prefix + lines[i];
        }

        string updated = string.Join('\n', lines);
        editor.ReplaceRange(lineStart, lineEnd - lineStart, updated);
        editor.Select(lineStart, updated.Length);
        editor.Focus();
    }

    public static void InsertSnippet(MultiLineTextBox editor, string snippet)
    {
        (int start, int len) = GetNormalizedSelection(editor);
        editor.ReplaceRange(start, len, snippet);
        editor.Select(start + snippet.Length, 0);
        editor.Focus();
    }
}

/// <summary>
/// Composable Feed Reader & Editor views that can be embedded in FeedPage,
/// shown in a pseudo-floating modal, or popped out into a separate MewUI Window.
/// </summary>
public static class FeedViews
{
    private static readonly Color ColBg = Color.FromRgb(49, 51, 56);
    private static readonly Color ColPanel = Color.FromRgb(43, 45, 49);
    private static readonly Color ColDark = Color.FromRgb(30, 31, 34);
    private static readonly Color ColBorder = Color.FromRgb(63, 65, 71);
    private static readonly Color ColHeader = Color.FromRgb(242, 243, 245);
    private static readonly Color ColMuted = Color.FromRgb(148, 155, 164);
    private static readonly Color ColBlurple = Color.FromRgb(88, 101, 242);
    private static readonly Color ColGreen = Color.FromRgb(35, 165, 90);
    private static readonly Color ColBtnGray = Color.FromRgb(78, 80, 88);
    private static readonly Color ColRed = Color.FromRgb(218, 55, 60);

    public static FrameworkElement BuildFeedReaderView(
        FeedArticleModel article,
        FeedViewHostCallbacks callbacks,
        bool isPoppedOut = false)
    {
        var actions = new StackPanel().Horizontal().Spacing(6).CenterVertical();
        if (callbacks.OnEditRequested is not null)
        {
            actions.Add(MakeBtn("Edit", ColBlurple, () => callbacks.OnEditRequested(article)));
        }
        if (!isPoppedOut && callbacks.OnPopOutFloating is not null)
        {
            actions.Add(MakeBtn("Floating", ColBtnGray, callbacks.OnPopOutFloating));
        }
        if (!isPoppedOut && callbacks.OnPopOutWindow is not null)
        {
            actions.Add(MakeBtn("Pop-out Window", ColBtnGray, callbacks.OnPopOutWindow));
        }

        var header = new Border()
            .Background(ColPanel)
            .BorderBrush(ColBorder)
            .BorderThickness(1)
            .Padding(16, 12)
            .Child(
                new Grid()
                    .Columns("*,Auto")
                    .Spacing(12)
                    .Children(
                        new StackPanel()
                            .Vertical()
                            .Spacing(3)
                            .Children(
                                new Label().Text(article.Title).FontSize(20).Bold().Foreground(ColHeader),
                                new Label().Text($"By {article.Author} · {article.PublishedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}").FontSize(11).Foreground(ColMuted)
                            )
                            .Column(0),
                        actions.Column(1)
                    )
            );

        var scroll = new ScrollViewer()
            .VerticalScroll(ScrollMode.Auto)
            .HorizontalScroll(ScrollMode.Disabled)
            .Padding(18, 14)
            .Content(FeedMarkdownRenderer.Render(article.BodyMarkdown));

        return new Border()
            .Background(ColBg)
            .CornerRadius(8)
            .StretchHorizontal()
            .StretchVertical()
            .Child(
                new Grid()
                    .Rows("Auto,*")
                    .Children(
                        header.Row(0),
                        scroll.Row(1)
                    )
            );
    }

    private enum EditorMode { Split = 0, Write = 1, Preview = 2 }

    public static FrameworkElement BuildFeedEditorView(
        FeedArticleModel? existing,
        string authorName,
        FeedViewHostCallbacks callbacks,
        bool isPoppedOut = false)
    {
        EditorMode mode = EditorMode.Split;
        var titleBox = new TextBox()
            .Text(existing?.Title ?? string.Empty)
            .Placeholder("Article title...")
            .FontSize(15)
            .Bold()
            .Background(ColDark)
            .Foreground(ColHeader)
            .BorderBrush(ColBorder)
            .Padding(10, 6);

        var errLabel = new Label().Text(string.Empty).FontSize(11).Foreground(ColRed);

        var editorBox = new MultiLineTextBox
        {
            Text = existing?.BodyMarkdown ?? "# New Feed Article\n\nWrite **GitHub Flavored Markdown** with inline LaTeX like $E = mc^2$ or display blocks:\n\n$$\n\\sum_{i=1}^{n} i = \\frac{n(n+1)}{2}\n$$\n"
        };
        editorBox
            .FontFamily("monospace")
            .FontSize(13)
            .Background(ColDark)
            .Foreground(ColHeader)
            .BorderBrush(ColBorder)
            .Padding(10, 8);

        var previewHost = new ScrollViewer()
            .VerticalScroll(ScrollMode.Auto)
            .HorizontalScroll(ScrollMode.Disabled)
            .Padding(14, 10)
            .Content(FeedMarkdownRenderer.Render(editorBox.Text));

        var previewBorder = new Border()
            .Background(ColPanel)
            .BorderBrush(ColBorder)
            .BorderThickness(1)
            .CornerRadius(6)
            .Child(previewHost);

        void RefreshPreview()
        {
            previewHost.Content(FeedMarkdownRenderer.Render(editorBox.Text));
        }

        editorBox.TextChanged += _ => RefreshPreview();

        void PublishNow()
        {
            string t = titleBox.Text?.Trim() ?? string.Empty;
            string body = editorBox.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(t))
            {
                errLabel.Text("Enter a title before publishing.");
                return;
            }
            if (string.IsNullOrWhiteSpace(body))
            {
                errLabel.Text("Write some content before publishing.");
                return;
            }
            errLabel.Text(string.Empty);
            callbacks.OnPublish?.Invoke(existing?.Id, t, body);
        }

        MarkdownEditorActions.AttachShortcuts(editorBox, PublishNow);

        var contentArea = new Grid().Columns("*,*").Spacing(10);
        void ApplyMode(EditorMode next)
        {
            mode = next;
            contentArea.Clear();
            switch (mode)
            {
                case EditorMode.Split:
                    contentArea.Columns("*,*");
                    contentArea.Add(editorBox.Column(0));
                    contentArea.Add(previewBorder.Column(1));
                    break;
                case EditorMode.Write:
                    contentArea.Columns("*");
                    contentArea.Add(editorBox.Column(0));
                    break;
                case EditorMode.Preview:
                    contentArea.Columns("*");
                    RefreshPreview();
                    contentArea.Add(previewBorder.Column(0));
                    break;
            }
        }
        ApplyMode(EditorMode.Split);

        var toolbar = new WrapPanel()
            .Spacing(4)
            .Children(
                MakeToolBtn("H1", "Heading 1 (Ctrl+1)", () => MarkdownEditorActions.ToggleHeading(editorBox, 1)),
                MakeToolBtn("H2", "Heading 2 (Ctrl+2)", () => MarkdownEditorActions.ToggleHeading(editorBox, 2)),
                MakeToolBtn("H3", "Heading 3 (Ctrl+3)", () => MarkdownEditorActions.ToggleHeading(editorBox, 3)),
                MakeToolBtn("B", "Bold (Ctrl+B)", () => MarkdownEditorActions.WrapSelection(editorBox, "**", "**", "bold")),
                MakeToolBtn("I", "Italic (Ctrl+I)", () => MarkdownEditorActions.WrapSelection(editorBox, "*", "*", "italic")),
                MakeToolBtn("S", "Strikethrough (Ctrl+Shift+S)", () => MarkdownEditorActions.WrapSelection(editorBox, "~~", "~~", "strike")),
                MakeToolBtn("Code", "Inline/Block Code (Ctrl+E)", () =>
                {
                    string sel = MarkdownEditorActions.GetSelectedTextSafe(editorBox);
                    if (sel.Contains('\n')) MarkdownEditorActions.WrapSelection(editorBox, "```\n", "\n```", "code");
                    else MarkdownEditorActions.WrapSelection(editorBox, "`", "`", "code");
                }),
                MakeToolBtn("Link", "Link (Ctrl+K)", () => MarkdownEditorActions.WrapSelection(editorBox, "[", "](https://)", "link")),
                MakeToolBtn("Task", "Task List (Ctrl+Shift+T)", () => MarkdownEditorActions.ToggleLinePrefix(editorBox, "- [ ] ")),
                MakeToolBtn("Table", "Insert GFM Table", () => MarkdownEditorActions.InsertSnippet(editorBox, "\n| Column A | Column B |\n| :--- | ---: |\n| Value 1 | $x^2$ |\n")),
                MakeToolBtn("$x$", "Inline LaTeX (Ctrl+M)", () => MarkdownEditorActions.WrapSelection(editorBox, "$", "$", "x^2")),
                MakeToolBtn("$$x$$", "Display LaTeX (Ctrl+Shift+M)", () => MarkdownEditorActions.WrapSelection(editorBox, "$$\n", "\n$$", "\\frac{a}{b}"))
            );

        var topActions = new StackPanel().Horizontal().Spacing(6).CenterVertical();
        topActions.Add(MakeBtn("Split", ColBtnGray, () => ApplyMode(EditorMode.Split)));
        topActions.Add(MakeBtn("Write", ColBtnGray, () => ApplyMode(EditorMode.Write)));
        topActions.Add(MakeBtn("Preview", ColBtnGray, () => ApplyMode(EditorMode.Preview)));
        if (!isPoppedOut && callbacks.OnPopOutFloating is not null)
        {
            topActions.Add(MakeBtn("Floating", ColBtnGray, callbacks.OnPopOutFloating));
        }
        if (!isPoppedOut && callbacks.OnPopOutWindow is not null)
        {
            topActions.Add(MakeBtn("Pop-out", ColBtnGray, callbacks.OnPopOutWindow));
        }
        if (callbacks.OnCancel is not null)
        {
            topActions.Add(MakeBtn("Cancel", ColBtnGray, callbacks.OnCancel));
        }
        topActions.Add(MakeBtn("Publish", ColGreen, PublishNow));

        var header = new Border()
            .Background(ColPanel)
            .BorderBrush(ColBorder)
            .BorderThickness(1)
            .Padding(12, 10)
            .Child(
                new StackPanel()
                    .Vertical()
                    .Spacing(8)
                    .Children(
                        new Grid()
                            .Columns("*,Auto")
                            .Spacing(10)
                            .Children(
                                titleBox.Column(0),
                                topActions.Column(1)
                            ),
                        toolbar,
                        errLabel
                    )
            );

        return new Border()
            .Background(ColBg)
            .CornerRadius(8)
            .StretchHorizontal()
            .StretchVertical()
            .Child(
                new Grid()
                    .Rows("Auto,*")
                    .Children(
                        header.Row(0),
                        new Border().Padding(12).Child(contentArea).Row(1)
                    )
            );
    }

    private static Button MakeBtn(string text, Color bg, Action onClick)
        => new Button()
            .Content(text)
            .Background(bg)
            .Foreground(ColHeader)
            .FontSize(11)
            .Bold()
            .CornerRadius(5)
            .Padding(10, 5)
            .OnClick(onClick);

    private static Button MakeToolBtn(string text, string tooltip, Action onClick)
        => new Button()
            .Content(text)
            .Background(ColBtnGray)
            .Foreground(ColHeader)
            .FontSize(11)
            .CornerRadius(4)
            .Padding(8, 3)
            .ToolTip(tooltip)
            .OnClick(onClick);
}
