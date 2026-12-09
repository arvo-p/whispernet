using Aprillz.MewUI;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Linux.Gui;

internal static class Program{
    public static int Main(string[] args){
        string? rootDir = ParseRootOption(args);
        string effectiveRoot = string.IsNullOrWhiteSpace(rootDir)
            ? WhispernetPaths.GetDataDirectory()
            : Path.GetFullPath(rootDir);

        var accountService = new AccountService(effectiveRoot);
        var gui = new WhispernetGuiWindow(effectiveRoot, accountService);

        if (args.Contains("--feed-check", StringComparer.OrdinalIgnoreCase)){
            string sample = """
                # Title $x^2$
                Price is $5 and $10 but math is $E = mc^2$ and ~~old~~ `code`.
                - [x] Done
                - [ ] Todo
                | A | B |
                | :--- | ---: |
                | 1 | $\frac{a}{b}$ |
                ```csharp
                int x = 1;
                ```
                $$
                \sum_{i=1}^{n} i = \sqrt{a^2 + b^2}
                $$
                """;
            var blocks = Feed.FeedMarkdownParser.Parse(sample);
            if (blocks.Count < 6) throw new InvalidOperationException($"Expected >= 6 GFM blocks, got {blocks.Count}");
            if (blocks[0] is not Feed.MdBlock.Heading h || h.Inlines.OfType<Feed.MdInline.Math>().Count() != 1)
                throw new InvalidOperationException("Heading inline LaTeX failed.");
            if (blocks[1] is not Feed.MdBlock.Paragraph p ||
                p.Inlines.OfType<Feed.MdInline.Math>().Count() != 1 ||
                p.Inlines.OfType<Feed.MdInline.Strikethrough>().Count() != 1 ||
                p.Inlines.OfType<Feed.MdInline.Code>().Count() != 1)
                throw new InvalidOperationException("Paragraph GFM/LaTeX inline parsing failed.");
            var mathSvg = Feed.LatexMathRenderer.Render(@"\sum_{i=1}^{n} \frac{x_i}{\sqrt{a^2+b^2}}", 16, true);
            if (!mathSvg.Svg.Contains("<svg", StringComparison.Ordinal) || mathSvg.ImageSource is null)
                throw new InvalidOperationException("LatexMathRenderer failed to produce SvgImageSource.");
            Console.WriteLine($"[FEED-CHECK] GFM + LaTeX parser & SVG renderer OK (blocks={blocks.Count}, svgW={mathSvg.Width:F1}, svgH={mathSvg.Height:F1}).");
            return 0;
        }

        if (args.Contains("--headless-check", StringComparer.OrdinalIgnoreCase)){
            X11Platform.Register();
            MewVGX11Backend.Register();
            gui.InitializeAsync().GetAwaiter().GetResult();
            Console.WriteLine($"[GUI-CHECK] Whispernet.Client.Linux.Gui initialized successfully (root='{effectiveRoot}').");
            return 0;
        }

        X11Platform.Register();
        MewVGX11Backend.Register();

        Window window = gui.BuildWindow();
        Application.Run(window);
        gui.Shutdown();
        return 0;
    }

    private static string? ParseRootOption(string[] args){
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("--root", StringComparison.OrdinalIgnoreCase) || args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase))
				return args[i + 1];
        return null;
    }
}
