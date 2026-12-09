using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using Aprillz.MewUI.Svg;

namespace Whispernet.Client.Linux.Gui.Feed;

/// <summary>
/// Pure C# recursive-descent LaTeX math AST parser and box-metrics SVG renderer
/// using Aprillz.MewUI.Svg (zero SkiaSharp or external CLI dependencies).
/// </summary>
public static class LatexMathRenderer
{
    private static readonly ConcurrentDictionary<(string Latex, int FontPx, bool IsDisplay), RenderedMathSvg> SvgCache = new();

    public sealed record RenderedMathSvg(string Svg, double Width, double Height, SvgImageSource? ImageSource);

    public static RenderedMathSvg Render(string latex, double fontSize = 15.0, bool isDisplay = false, string colorHex = "#E6EDF3")
    {
        string keyLatex = latex?.Trim() ?? string.Empty;
        int fontPx = Math.Clamp((int)Math.Round(fontSize), 10, 48);
        return SvgCache.GetOrAdd((keyLatex, fontPx, isDisplay), k => BuildSvg(k.Latex, k.FontPx, k.IsDisplay, colorHex));
    }

    private static RenderedMathSvg BuildSvg(string latex, double fontSize, bool isDisplay, string colorHex)
    {
        try
        {
            List<Token> tokens = Tokenize(latex);
            int pos = 0;
            MathNode root = ParseSequence(tokens, ref pos, stopAtRightBrace: false);
            MathBox box = Layout(root, fontSize, isDisplay);

            double padX = isDisplay ? 8 : 3;
            double padY = isDisplay ? 6 : 2;
            double totalW = Math.Max(8, box.Width + padX * 2);
            double totalH = Math.Max(fontSize * 1.2, box.Ascent + box.Descent + padY * 2);
            double baselineY = padY + box.Ascent;

            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{0:F1}\" height=\"{1:F1}\" viewBox=\"0 0 {0:F1} {1:F1}\">",
                totalW, totalH);
            EmitSvg(box, padX, baselineY, colorHex, sb);
            sb.Append("</svg>");

            string svg = sb.ToString();
            SvgImageSource? src = null;
            try
            {
                src = SvgImageSource.FromString(svg);
            }
            catch
            {
            }
            return new RenderedMathSvg(svg, totalW, totalH, src);
        }
        catch
        {
            string escaped = WebUtility.HtmlEncode(latex);
            double w = Math.Max(16, latex.Length * fontSize * 0.62 + 8);
            double h = fontSize * 1.4;
            string fallbackSvg = string.Format(CultureInfo.InvariantCulture,
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{0:F1}\" height=\"{1:F1}\" viewBox=\"0 0 {0:F1} {1:F1}\">" +
                "<text x=\"4\" y=\"{2:F1}\" fill=\"{3}\" font-family=\"monospace\" font-size=\"{4:F1}\">{5}</text></svg>",
                w, h, fontSize * 1.05, colorHex, fontSize * 0.9, escaped);
            SvgImageSource? src = null;
            try { src = SvgImageSource.FromString(fallbackSvg); } catch { }
            return new RenderedMathSvg(fallbackSvg, w, h, src);
        }
    }

    // =========================================================================
    // 1. TOKENIZER
    // =========================================================================
    private enum TokenKind { Text, Command, LBrace, RBrace, LBracket, RBracket, Sup, Sub, Space }
    private sealed record Token(TokenKind Kind, string Value);

    private static List<Token> Tokenize(string input)
    {
        var list = new List<Token>();
        int i = 0;
        while (i < input.Length)
        {
            char c = input[i];
            if (char.IsWhiteSpace(c))
            {
                while (i < input.Length && char.IsWhiteSpace(input[i])) i++;
                list.Add(new Token(TokenKind.Space, " "));
                continue;
            }
            if (c == '\\')
            {
                i++;
                if (i < input.Length)
                {
                    if (char.IsLetter(input[i]))
                    {
                        int start = i;
                        while (i < input.Length && char.IsLetter(input[i])) i++;
                        list.Add(new Token(TokenKind.Command, input[start..i]));
                    }
                    else
                    {
                        list.Add(new Token(TokenKind.Command, input[i].ToString()));
                        i++;
                    }
                }
                continue;
            }
            if (c == '{') { list.Add(new Token(TokenKind.LBrace, "{")); i++; continue; }
            if (c == '}') { list.Add(new Token(TokenKind.RBrace, "}")); i++; continue; }
            if (c == '[') { list.Add(new Token(TokenKind.LBracket, "[")); i++; continue; }
            if (c == ']') { list.Add(new Token(TokenKind.RBracket, "]")); i++; continue; }
            if (c == '^') { list.Add(new Token(TokenKind.Sup, "^")); i++; continue; }
            if (c == '_') { list.Add(new Token(TokenKind.Sub, "_")); i++; continue; }

            list.Add(new Token(TokenKind.Text, c.ToString()));
            i++;
        }
        return list;
    }

    // =========================================================================
    // 2. AST & RECURSIVE-DESCENT PARSER
    // =========================================================================
    private abstract record MathNode
    {
        public sealed record Seq(IReadOnlyList<MathNode> Items) : MathNode;
        public sealed record Atom(string Text, bool IsItalic, bool IsBold = false, bool IsOperator = false) : MathNode;
        public sealed record Frac(MathNode Numerator, MathNode Denominator) : MathNode;
        public sealed record Sqrt(MathNode Radicand, MathNode? Index = null) : MathNode;
        public sealed record SupSub(MathNode Base, MathNode? Sup, MathNode? Sub) : MathNode;
        public sealed record Accent(string Symbol, MathNode Inner) : MathNode;
    }

    private static MathNode ParseSequence(List<Token> tokens, ref int pos, bool stopAtRightBrace)
    {
        var items = new List<MathNode>();
        while (pos < tokens.Count)
        {
            Token t = tokens[pos];
            if (stopAtRightBrace && t.Kind == TokenKind.RBrace)
            {
                pos++;
                break;
            }
            if (t.Kind == TokenKind.Space)
            {
                pos++;
                continue;
            }

            MathNode atom = ParsePrimary(tokens, ref pos);

            // Parse optional _sub and ^sup in any order
            MathNode? sub = null;
            MathNode? sup = null;
            while (pos < tokens.Count && tokens[pos].Kind is TokenKind.Sub or TokenKind.Sup)
            {
                TokenKind kind = tokens[pos].Kind;
                pos++;
                SkipSpaces(tokens, ref pos);
                MathNode script = ParsePrimary(tokens, ref pos);
                if (kind == TokenKind.Sub) sub = script;
                else sup = script;
            }

            items.Add(sub is not null || sup is not null ? new MathNode.SupSub(atom, sup, sub) : atom);
        }

        return items.Count == 1 ? items[0] : new MathNode.Seq(items);
    }

    private static MathNode ParsePrimary(List<Token> tokens, ref int pos)
    {
        SkipSpaces(tokens, ref pos);
        if (pos >= tokens.Count) return new MathNode.Atom(string.Empty, false);

        Token t = tokens[pos];
        if (t.Kind == TokenKind.LBrace)
        {
            pos++;
            return ParseSequence(tokens, ref pos, stopAtRightBrace: true);
        }

        if (t.Kind == TokenKind.Command)
        {
            pos++;
            string cmd = t.Value;
            switch (cmd)
            {
                case "frac" or "dfrac" or "tfrac":
                {
                    MathNode num = ParsePrimary(tokens, ref pos);
                    MathNode den = ParsePrimary(tokens, ref pos);
                    return new MathNode.Frac(num, den);
                }
                case "sqrt":
                {
                    MathNode? index = null;
                    SkipSpaces(tokens, ref pos);
                    if (pos < tokens.Count && tokens[pos].Kind == TokenKind.LBracket)
                    {
                        pos++;
                        var idxItems = new List<MathNode>();
                        while (pos < tokens.Count && tokens[pos].Kind != TokenKind.RBracket)
                        {
                            idxItems.Add(ParsePrimary(tokens, ref pos));
                        }
                        if (pos < tokens.Count && tokens[pos].Kind == TokenKind.RBracket) pos++;
                        index = new MathNode.Seq(idxItems);
                    }
                    MathNode rad = ParsePrimary(tokens, ref pos);
                    return new MathNode.Sqrt(rad, index);
                }
                case "text" or "mathrm" or "operatorname":
                {
                    string raw = ReadRawGroupText(tokens, ref pos);
                    return new MathNode.Atom(raw, IsItalic: false);
                }
                case "mathbf" or "boldsymbol":
                {
                    string raw = ReadRawGroupText(tokens, ref pos);
                    return new MathNode.Atom(raw, IsItalic: false, IsBold: true);
                }
                case "mathbb":
                {
                    string raw = ReadRawGroupText(tokens, ref pos);
                    string mapped = raw switch
                    {
                        "R" => "ℝ",
                        "N" => "ℕ",
                        "Z" => "ℤ",
                        "Q" => "ℚ",
                        "C" => "ℂ",
                        _ => raw
                    };
                    return new MathNode.Atom(mapped, IsItalic: false, IsBold: true);
                }
                case "hat": return new MathNode.Accent("^", ParsePrimary(tokens, ref pos));
                case "bar" or "overline": return new MathNode.Accent("¯", ParsePrimary(tokens, ref pos));
                case "vec": return new MathNode.Accent("→", ParsePrimary(tokens, ref pos));
                case "tilde": return new MathNode.Accent("~", ParsePrimary(tokens, ref pos));
                case "left" or "right":
                {
                    SkipSpaces(tokens, ref pos);
                    if (pos < tokens.Count)
                    {
                        string delim = tokens[pos].Value;
                        pos++;
                        return new MathNode.Atom(delim == "." ? string.Empty : delim, IsItalic: false);
                    }
                    return new MathNode.Atom(string.Empty, false);
                }
                default:
                    if (CommandSymbols.TryGetValue(cmd, out (string Sym, bool IsOp) sym))
                    {
                        return new MathNode.Atom(sym.Sym, IsItalic: false, IsOperator: sym.IsOp);
                    }
                    if (TextOperators.Contains(cmd))
                    {
                        return new MathNode.Atom(cmd, IsItalic: false, IsOperator: true);
                    }
                    return new MathNode.Atom(cmd, IsItalic: false);
            }
        }

        pos++;
        bool isLetter = t.Value.Length == 1 && char.IsLetter(t.Value[0]);
        bool isBinOp = t.Value is "+" or "-" or "=" or "<" or ">";
        return new MathNode.Atom(t.Value, IsItalic: isLetter, IsOperator: isBinOp);
    }

    private static string ReadRawGroupText(List<Token> tokens, ref int pos)
    {
        SkipSpaces(tokens, ref pos);
        if (pos >= tokens.Count) return string.Empty;
        if (tokens[pos].Kind != TokenKind.LBrace)
        {
            string single = tokens[pos].Value;
            pos++;
            return single;
        }
        pos++;
        var sb = new StringBuilder();
        int depth = 1;
        while (pos < tokens.Count && depth > 0)
        {
            Token tk = tokens[pos++];
            if (tk.Kind == TokenKind.LBrace) depth++;
            else if (tk.Kind == TokenKind.RBrace) { depth--; if (depth == 0) break; }
            sb.Append(tk.Value);
        }
        return sb.ToString();
    }

    private static void SkipSpaces(List<Token> tokens, ref int pos)
    {
        while (pos < tokens.Count && tokens[pos].Kind == TokenKind.Space) pos++;
    }

    // =========================================================================
    // 3. BOX METRICS & SVG EMISSION
    // =========================================================================
    private abstract record MathBox(double Width, double Ascent, double Descent)
    {
        public sealed record Row(double Width, double Ascent, double Descent, IReadOnlyList<(double X, double YOffset, MathBox Box)> Children)
            : MathBox(Width, Ascent, Descent);

        public sealed record TextGlyph(double Width, double Ascent, double Descent, string Text, double FontSize, bool IsItalic, bool IsBold)
            : MathBox(Width, Ascent, Descent);

        public sealed record Line(double Width, double Ascent, double Descent, double X1, double Y1, double X2, double Y2, double StrokeWidth)
            : MathBox(Width, Ascent, Descent);

        public sealed record RadicalPath(double Width, double Ascent, double Descent, double CheckW, double TotalW, double TopY, double BottomY, double StrokeWidth)
            : MathBox(Width, Ascent, Descent);
    }

    private static MathBox Layout(MathNode node, double fontSize, bool isDisplay)
    {
        switch (node)
        {
            case MathNode.Atom atom:
            {
                if (string.IsNullOrEmpty(atom.Text))
                    return new MathBox.Row(0, fontSize * 0.7, fontSize * 0.2, Array.Empty<(double, double, MathBox)>());

                double scale = atom.IsOperator && atom.Text is "∑" or "∫" or "∬" or "∏" or "⋃" or "⋂"
                    ? (isDisplay ? 1.55 : 1.2)
                    : 1.0;
                double fs = fontSize * scale;
                double pad = atom.IsOperator ? fs * 0.14 : 0;
                double w = EstimateTextWidth(atom.Text, fs, atom.IsItalic) + pad * 2;
                double asc = fs * 0.78;
                double desc = fs * 0.25;
                var glyph = new MathBox.TextGlyph(w - pad * 2, asc, desc, atom.Text, fs, atom.IsItalic, atom.IsBold);
                return pad > 0
                    ? new MathBox.Row(w, asc, desc, new[] { (pad, 0.0, (MathBox)glyph) })
                    : glyph;
            }

            case MathNode.Seq seq:
            {
                double x = 0, asc = fontSize * 0.7, desc = fontSize * 0.2;
                var children = new List<(double, double, MathBox)>(seq.Items.Count);
                foreach (MathNode item in seq.Items)
                {
                    MathBox b = Layout(item, fontSize, isDisplay);
                    children.Add((x, 0.0, b));
                    x += b.Width + fontSize * 0.04;
                    asc = Math.Max(asc, b.Ascent);
                    desc = Math.Max(desc, b.Descent);
                }
                if (children.Count > 0) x -= fontSize * 0.04;
                return new MathBox.Row(Math.Max(0, x), asc, desc, children);
            }

            case MathNode.Frac frac:
            {
                double subFs = Math.Max(9.0, fontSize * (isDisplay ? 0.85 : 0.74));
                MathBox num = Layout(frac.Numerator, subFs, false);
                MathBox den = Layout(frac.Denominator, subFs, false);
                double barW = Math.Max(num.Width, den.Width) + fontSize * 0.35;
                double axisOffset = fontSize * 0.32;
                double gap = fontSize * 0.14;

                double numY = -(axisOffset + gap + num.Descent);
                double denY = -(axisOffset - gap - den.Ascent);
                double asc = axisOffset + gap + num.Ascent + num.Descent;
                double desc = Math.Max(fontSize * 0.2, den.Ascent + den.Descent + gap - axisOffset);

                var bar = new MathBox.Line(barW, 0, 0, 0, -axisOffset, barW, -axisOffset, Math.Max(1.0, fontSize * 0.075));
                return new MathBox.Row(barW, asc, desc, new (double, double, MathBox)[]
                {
                    ((barW - num.Width) / 2.0, numY, num),
                    (0.0, 0.0, bar),
                    ((barW - den.Width) / 2.0, denY, den)
                });
            }

            case MathNode.Sqrt sqrt:
            {
                MathBox inner = Layout(sqrt.Radicand, fontSize, false);
                double checkW = fontSize * 0.55;
                double padTop = fontSize * 0.18;
                double totalW = checkW + inner.Width + fontSize * 0.16;
                double asc = inner.Ascent + padTop;
                double desc = inner.Descent;
                var radPath = new MathBox.RadicalPath(totalW, asc, desc, checkW, totalW, -asc + 1.0, desc, Math.Max(1.1, fontSize * 0.08));
                var children = new List<(double, double, MathBox)>
                {
                    (0.0, 0.0, radPath),
                    (checkW + fontSize * 0.08, 0.0, inner)
                };
                if (sqrt.Index is not null)
                {
                    MathBox idx = Layout(sqrt.Index, fontSize * 0.55, false);
                    children.Add((0.0, -inner.Ascent * 0.55, idx));
                }
                return new MathBox.Row(totalW, asc, desc, children);
            }

            case MathNode.SupSub ss:
            {
                MathBox baseBox = Layout(ss.Base, fontSize, isDisplay);
                double scriptFs = Math.Max(8.5, fontSize * 0.68);
                MathBox? supBox = ss.Sup is not null ? Layout(ss.Sup, scriptFs, false) : null;
                MathBox? subBox = ss.Sub is not null ? Layout(ss.Sub, scriptFs, false) : null;

                double supShift = supBox is not null ? -(baseBox.Ascent * 0.55) : 0;
                double subShift = subBox is not null ? (baseBox.Descent + scriptFs * 0.25) : 0;
                double scriptW = Math.Max(supBox?.Width ?? 0, subBox?.Width ?? 0);
                double totalW = baseBox.Width + scriptW + fontSize * 0.05;

                double asc = Math.Max(baseBox.Ascent, supBox is not null ? (-supShift + supBox.Ascent) : 0);
                double desc = Math.Max(baseBox.Descent, subBox is not null ? (subShift + subBox.Descent) : 0);

                var children = new List<(double, double, MathBox)> { (0.0, 0.0, baseBox) };
                if (supBox is not null) children.Add((baseBox.Width + fontSize * 0.03, supShift, supBox));
                if (subBox is not null) children.Add((baseBox.Width + fontSize * 0.03, subShift, subBox));
                return new MathBox.Row(totalW, asc, desc, children);
            }

            case MathNode.Accent acc:
            {
                MathBox inner = Layout(acc.Inner, fontSize, isDisplay);
                double accFs = fontSize * 0.72;
                var accGlyph = new MathBox.TextGlyph(accFs * 0.5, accFs * 0.6, 0, acc.Symbol, accFs, false, false);
                double asc = inner.Ascent + fontSize * 0.32;
                return new MathBox.Row(inner.Width, asc, inner.Descent, new (double, double, MathBox)[]
                {
                    ((inner.Width - accGlyph.Width) / 2.0, -inner.Ascent * 0.85, accGlyph),
                    (0.0, 0.0, inner)
                });
            }

            default:
                return new MathBox.Row(0, fontSize * 0.7, fontSize * 0.2, Array.Empty<(double, double, MathBox)>());
        }
    }

    private static void EmitSvg(MathBox box, double x, double baselineY, string colorHex, StringBuilder sb)
    {
        switch (box)
        {
            case MathBox.Row row:
                foreach ((double cx, double cy, MathBox child) in row.Children)
                {
                    EmitSvg(child, x + cx, baselineY + cy, colorHex, sb);
                }
                break;

            case MathBox.TextGlyph g:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "<text x=\"{0:F1}\" y=\"{1:F1}\" fill=\"{2}\" font-family=\"serif\" font-size=\"{3:F1}\"{4}{5}>{6}</text>",
                    x, baselineY, colorHex, g.FontSize,
                    g.IsItalic ? " font-style=\"italic\"" : "",
                    g.IsBold ? " font-weight=\"bold\"" : "",
                    WebUtility.HtmlEncode(g.Text));
                break;

            case MathBox.Line l:
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "<line x1=\"{0:F1}\" y1=\"{1:F1}\" x2=\"{2:F1}\" y2=\"{3:F1}\" stroke=\"{4}\" stroke-width=\"{5:F2}\" stroke-linecap=\"round\"/>",
                    x + l.X1, baselineY + l.Y1, x + l.X2, baselineY + l.Y2, colorHex, l.StrokeWidth);
                break;

            case MathBox.RadicalPath r:
                double topY = baselineY + r.TopY;
                double botY = baselineY + r.BottomY;
                double midY = (topY + botY) * 0.55;
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "<path d=\"M {0:F1} {1:F1} L {2:F1} {3:F1} L {4:F1} {5:F1} L {6:F1} {5:F1}\" fill=\"none\" stroke=\"{7}\" stroke-width=\"{8:F2}\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>",
                    x + 1.0, midY,
                    x + r.CheckW * 0.45, botY,
                    x + r.CheckW, topY,
                    x + r.TotalW,
                    colorHex, r.StrokeWidth);
                break;
        }
    }

    private static double EstimateTextWidth(string text, double fontSize, bool isItalic)
    {
        double w = 0;
        foreach (char c in text)
        {
            w += c switch
            {
                'i' or 'l' or 'I' or '1' or '.' or ',' or ':' or ';' => fontSize * 0.34,
                'm' or 'w' or 'M' or 'W' or '∑' or '∏' or '⋃' or '⋂' or '⇒' or '→' => fontSize * 0.85,
                ' ' => fontSize * 0.3,
                _ => fontSize * (isItalic ? 0.56 : 0.58)
            };
        }
        return Math.Max(fontSize * 0.35, w);
    }

    private static readonly HashSet<string> TextOperators = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "csc", "sec", "cot", "arcsin", "arccos", "arctan",
        "sinh", "cosh", "tanh", "ln", "log", "exp", "lim", "sup", "inf", "max", "min", "arg", "det", "gcd"
    };

    private static readonly Dictionary<string, (string Sym, bool IsOp)> CommandSymbols = new(StringComparer.Ordinal)
    {
        ["alpha"] = ("α", false), ["beta"] = ("β", false), ["gamma"] = ("γ", false), ["delta"] = ("δ", false),
        ["epsilon"] = ("ε", false), ["varepsilon"] = ("ε", false), ["zeta"] = ("ζ", false), ["eta"] = ("η", false),
        ["theta"] = ("θ", false), ["iota"] = ("ι", false), ["kappa"] = ("κ", false), ["lambda"] = ("λ", false),
        ["mu"] = ("μ", false), ["nu"] = ("ν", false), ["xi"] = ("ξ", false), ["pi"] = ("π", false),
        ["rho"] = ("ρ", false), ["sigma"] = ("σ", false), ["tau"] = ("τ", false), ["upsilon"] = ("υ", false),
        ["phi"] = ("φ", false), ["varphi"] = ("ϕ", false), ["chi"] = ("χ", false), ["psi"] = ("ψ", false), ["omega"] = ("ω", false),
        ["Gamma"] = ("Γ", false), ["Delta"] = ("Δ", false), ["Theta"] = ("Θ", false), ["Lambda"] = ("Λ", false),
        ["Xi"] = ("Ξ", false), ["Pi"] = ("Π", false), ["Sigma"] = ("Σ", false), ["Phi"] = ("Φ", false),
        ["Psi"] = ("Ψ", false), ["Omega"] = ("Ω", false),
        ["infty"] = ("∞", false), ["partial"] = ("∂", false), ["nabla"] = ("∇", false),
        ["sum"] = ("∑", true), ["prod"] = ("∏", true), ["int"] = ("∫", true), ["iint"] = ("∬", true),
        ["bigcup"] = ("⋃", true), ["bigcap"] = ("⋂", true),
        ["pm"] = ("±", true), ["mp"] = ("∓", true), ["times"] = ("×", true), ["div"] = ("÷", true), ["cdot"] = ("·", true),
        ["le"] = ("≤", true), ["leq"] = ("≤", true), ["ge"] = ("≥", true), ["geq"] = ("≥", true),
        ["ne"] = ("≠", true), ["neq"] = ("≠", true), ["approx"] = ("≈", true), ["equiv"] = ("≡", true), ["sim"] = ("∼", true),
        ["in"] = ("∈", true), ["notin"] = ("∉", true), ["subset"] = ("⊂", true), ["subseteq"] = ("⊆", true),
        ["cup"] = ("∪", true), ["cap"] = ("∩", true),
        ["forall"] = ("∀", false), ["exists"] = ("∃", false), ["neg"] = ("¬", false), ["emptyset"] = ("∅", false),
        ["to"] = ("→", true), ["rightarrow"] = ("→", true), ["leftarrow"] = ("←", true), ["leftrightarrow"] = ("↔", true),
        ["Rightarrow"] = ("⇒", true), ["Leftarrow"] = ("⇐", true), ["Leftrightarrow"] = ("⇔", true), ["mapsto"] = ("↦", true),
        ["ldots"] = ("…", false), ["cdots"] = ("⋯", false), ["dots"] = ("…", false),
        ["lceil"] = ("⌈", false), ["rceil"] = ("⌉", false), ["lfloor"] = ("⌊", false), ["rfloor"] = ("⌋", false),
        ["{"] = ("{", false), ["}"] = ("}", false), ["|"] = ("‖", false), [","] = (" ", false), [";"] = ("  ", false)
    };
}
