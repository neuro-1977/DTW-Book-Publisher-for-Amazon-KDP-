using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DtwBookPublisher.Core.Services;

public sealed record RichTextRun(string Text, bool Bold, bool Italic, bool Underline);

public sealed record RichBlock(
    string Kind, // "p" | "h1" | "h2" | "h3" | "blockquote" | "li" | "oli" | "scene-break" | "page-break"
    string Align, // "left" | "center" | "right" | "justify"
    List<RichTextRun> Runs);

/// <summary>
/// Zero-dependency native C# format-preserving converter across OpenXML DOCX (Microsoft Word), RTF,
/// ODT, Markdown, plain text, and safe semantic Rich HTML for the in-app Author's Writing Desk.
/// Preserves Bold, Italic, Underline, Headings (H1-H3), Alignment, Indents/Blockquotes, Lists,
/// Scene Breaks (***), Page Breaks, Smart Quotes, and Em-Dashes.
/// </summary>
public static partial class RichFormatConverter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace OdtText = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";

    // =========================================================================
    // 1. RICH HTML <-> BLOCK MODEL (Canonical Safe AST)
    // =========================================================================

    public static string PlainTextToRichHtml(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText)) return string.Empty;
        var blocks = ParsePlainTextToBlocks(plainText);
        return BlocksToHtml(blocks);
    }

    public static string RichHtmlToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var blocks = ParseHtmlToBlocks(html);
        return BlocksToPlainText(blocks);
    }

    public static string SanitizeRichHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var blocks = ParseHtmlToBlocks(html);
        return BlocksToHtml(blocks);
    }

    public static List<RichBlock> ParsePlainTextToBlocks(string plainText)
    {
        var normalized = (plainText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var rawParas = normalized.Split(["\n\n"], StringSplitOptions.RemoveEmptyEntries);
        var blocks = new List<RichBlock>();

        foreach (var raw in rawParas)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed is "***" or "* * *" or "---" or "~~~")
            {
                blocks.Add(new RichBlock("scene-break", "center", [new RichTextRun("* * *", false, false, false)]));
                continue;
            }

            if (trimmed.Equals("[PAGE BREAK]", StringComparison.OrdinalIgnoreCase) || trimmed == "\f")
            {
                blocks.Add(new RichBlock("page-break", "center", []));
                continue;
            }

            // Markdown / standard headings
            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                blocks.Add(new RichBlock("h3", "left", ParseInlineMarkdown(trimmed[4..].Trim())));
                continue;
            }
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                blocks.Add(new RichBlock("h2", "left", ParseInlineMarkdown(trimmed[3..].Trim())));
                continue;
            }
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                blocks.Add(new RichBlock("h1", "center", ParseInlineMarkdown(trimmed[2..].Trim())));
                continue;
            }
            if (trimmed.Length <= 110 && !trimmed.Contains('\n') && ChapterHeadingRx().IsMatch(trimmed))
            {
                blocks.Add(new RichBlock("h1", "center", [new RichTextRun(trimmed, true, false, false)]));
                continue;
            }
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                var q = string.Join("\n", trimmed.Split('\n').Select(l => l.TrimStart().StartsWith("> ") ? l.TrimStart()[2..] : l));
                blocks.Add(new RichBlock("blockquote", "left", ParseInlineMarkdown(q)));
                continue;
            }

            var lines = trimmed.Split('\n');
            if (lines.All(l => BulletLineRx().IsMatch(l.TrimStart())))
            {
                foreach (var l in lines)
                {
                    var item = BulletLineRx().Replace(l.TrimStart(), string.Empty);
                    blocks.Add(new RichBlock("li", "left", ParseInlineMarkdown(item)));
                }
                continue;
            }
            if (lines.All(l => NumberedLineRx().IsMatch(l.TrimStart())))
            {
                foreach (var l in lines)
                {
                    var item = NumberedLineRx().Replace(l.TrimStart(), string.Empty);
                    blocks.Add(new RichBlock("oli", "left", ParseInlineMarkdown(item)));
                }
                continue;
            }

            blocks.Add(new RichBlock("p", "left", ParseInlineMarkdown(trimmed)));
        }

        return blocks;
    }

    private static List<RichTextRun> ParseInlineMarkdown(string text)
    {
        var runs = new List<RichTextRun>();
        if (string.IsNullOrEmpty(text)) return runs;

        var pos = 0;
        foreach (Match m in InlineMarkdownRx().Matches(text))
        {
            if (m.Index > pos)
            {
                runs.Add(new RichTextRun(text[pos..m.Index], false, false, false));
            }

            if (m.Groups["bold"].Success)
                runs.Add(new RichTextRun(m.Groups["bold"].Value, true, false, false));
            else if (m.Groups["italic"].Success)
                runs.Add(new RichTextRun(m.Groups["italic"].Value, false, true, false));
            else if (m.Groups["under"].Success)
                runs.Add(new RichTextRun(m.Groups["under"].Value, false, false, true));

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
        {
            runs.Add(new RichTextRun(text[pos..], false, false, false));
        }

        return MergeAdjacentRuns(runs);
    }

    public static List<RichBlock> ParseHtmlToBlocks(string html)
    {
        var blocks = new List<RichBlock>();
        if (string.IsNullOrWhiteSpace(html)) return blocks;

        var clean = ScriptStyleRx().Replace(html, string.Empty);
        clean = HtmlCommentRx().Replace(clean, string.Empty);
        clean = WordMsoJunkRx().Replace(clean, string.Empty);

        // Normalize self-closing scene-break / page-break markers before splitting blocks
        clean = Regex.Replace(clean, @"<hr\b[^>]*>", "<p class=\"scene-break\" style=\"text-align:center\">* * *</p>", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"<div\b[^>]*class\s*=\s*[""'][^""']*page-break[^""']*[""'][^>]*>[\s\S]*?</div>", "<p class=\"page-break\"></p>", RegexOptions.IgnoreCase);

        var matches = HtmlBlockElementRx().Matches(clean);
        if (matches.Count == 0)
        {
            var plain = WebUtility.HtmlDecode(StripTagsRx().Replace(clean, string.Empty)).Trim();
            return ParsePlainTextToBlocks(plain);
        }

        foreach (Match m in matches)
        {
            var tag = m.Groups["tag"].Value.ToLowerInvariant();
            var attrs = m.Groups["attrs"].Value;
            var inner = m.Groups["inner"].Value;

            if (Regex.IsMatch(attrs, @"class\s*=\s*[""'][^""']*page-break", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(attrs, @"page-break-after\s*:\s*always", RegexOptions.IgnoreCase))
            {
                blocks.Add(new RichBlock("page-break", "center", []));
                continue;
            }

            if (Regex.IsMatch(attrs, @"class\s*=\s*[""'][^""']*scene-break", RegexOptions.IgnoreCase))
            {
                blocks.Add(new RichBlock("scene-break", "center", [new RichTextRun("* * *", false, false, false)]));
                continue;
            }

            var align = ExtractAlignment(attrs);
            var runs = ParseInlineHtmlRuns(inner);
            var flatText = string.Concat(runs.Select(r => r.Text)).Trim();

            if (flatText.Length == 0) continue;

            if (flatText is "***" or "* * *" or "---")
            {
                blocks.Add(new RichBlock("scene-break", "center", [new RichTextRun("* * *", false, false, false)]));
                continue;
            }

            var kind = tag switch
            {
                "h1" => "h1",
                "h2" => "h2",
                "h3" => "h3",
                "blockquote" => "blockquote",
                "li" => Regex.IsMatch(attrs, @"data-list\s*=\s*[""']ordered", RegexOptions.IgnoreCase) ? "oli" : "li",
                _ => "p"
            };

            blocks.Add(new RichBlock(kind, align, runs));
        }

        return blocks;
    }

    private static List<RichTextRun> ParseInlineHtmlRuns(string innerHtml)
    {
        var runs = new List<RichTextRun>();
        var boldDepth = 0;
        var italicDepth = 0;
        var underDepth = 0;
        var pos = 0;

        foreach (Match m in InlineTagRx().Matches(innerHtml))
        {
            if (m.Index > pos)
            {
                var segment = WebUtility.HtmlDecode(innerHtml[pos..m.Index]);
                if (segment.Length > 0)
                    runs.Add(new RichTextRun(segment, boldDepth > 0, italicDepth > 0, underDepth > 0));
            }

            var closing = m.Groups["close"].Value == "/";
            var tag = m.Groups["tag"].Value.ToLowerInvariant();
            var attrs = m.Groups["attrs"].Value;

            if (tag == "br")
            {
                runs.Add(new RichTextRun("\n", false, false, false));
            }
            else if (tag is "strong" or "b")
            {
                boldDepth = Math.Max(0, boldDepth + (closing ? -1 : 1));
            }
            else if (tag is "em" or "i")
            {
                italicDepth = Math.Max(0, italicDepth + (closing ? -1 : 1));
            }
            else if (tag == "u")
            {
                underDepth = Math.Max(0, underDepth + (closing ? -1 : 1));
            }
            else if (tag == "span" && !closing)
            {
                if (Regex.IsMatch(attrs, @"font-weight\s*:\s*(bold|[6-9]00)", RegexOptions.IgnoreCase)) boldDepth++;
                if (Regex.IsMatch(attrs, @"font-style\s*:\s*italic", RegexOptions.IgnoreCase)) italicDepth++;
                if (Regex.IsMatch(attrs, @"text-decoration[^;]*underline", RegexOptions.IgnoreCase)) underDepth++;
            }
            else if (tag == "span" && closing)
            {
                if (boldDepth > 0) boldDepth--;
                if (italicDepth > 0) italicDepth--;
                if (underDepth > 0) underDepth--;
            }

            pos = m.Index + m.Length;
        }

        if (pos < innerHtml.Length)
        {
            var tail = WebUtility.HtmlDecode(innerHtml[pos..]);
            if (tail.Length > 0)
                runs.Add(new RichTextRun(tail, boldDepth > 0, italicDepth > 0, underDepth > 0));
        }

        return MergeAdjacentRuns(runs);
    }

    public static string BlocksToHtml(IReadOnlyList<RichBlock> blocks)
    {
        var sb = new StringBuilder();
        var inUl = false;
        var inOl = false;

        void CloseLists()
        {
            if (inUl) { sb.AppendLine("</ul>"); inUl = false; }
            if (inOl) { sb.AppendLine("</ol>"); inOl = false; }
        }

        foreach (var block in blocks)
        {
            if (block.Kind == "li")
            {
                if (inOl) { sb.AppendLine("</ol>"); inOl = false; }
                if (!inUl) { sb.AppendLine("<ul>"); inUl = true; }
                sb.Append("  <li>").Append(RenderRunsHtml(block.Runs)).AppendLine("</li>");
                continue;
            }
            if (block.Kind == "oli")
            {
                if (inUl) { sb.AppendLine("</ul>"); inUl = false; }
                if (!inOl) { sb.AppendLine("<ol>"); inOl = true; }
                sb.Append("  <li data-list=\"ordered\">").Append(RenderRunsHtml(block.Runs)).AppendLine("</li>");
                continue;
            }

            CloseLists();

            if (block.Kind == "scene-break")
            {
                sb.AppendLine("<hr class=\"scene-break\"/>");
                continue;
            }
            if (block.Kind == "page-break")
            {
                sb.AppendLine("<div class=\"page-break\" data-page-break=\"true\"></div>");
                continue;
            }

            var tag = block.Kind is "h1" or "h2" or "h3" or "blockquote" ? block.Kind : "p";
            var alignAttr = block.Align is "center" or "right" or "justify"
                ? $" style=\"text-align:{block.Align}\""
                : string.Empty;
            sb.Append('<').Append(tag).Append(alignAttr).Append('>')
              .Append(RenderRunsHtml(block.Runs))
              .Append("</").Append(tag).AppendLine(">");
        }

        CloseLists();
        return sb.ToString().Trim();
    }

    public static string BlocksToPlainText(IReadOnlyList<RichBlock> blocks)
    {
        var parts = new List<string>();
        var listIndex = 1;
        foreach (var b in blocks)
        {
            if (b.Kind == "page-break")
            {
                parts.Add("[PAGE BREAK]");
                listIndex = 1;
                continue;
            }
            if (b.Kind == "scene-break")
            {
                parts.Add("* * *");
                listIndex = 1;
                continue;
            }

            var text = string.Concat(b.Runs.Select(r => r.Text)).Trim();
            if (text.Length == 0) continue;

            if (b.Kind == "li")
            {
                parts.Add($"• {text}");
            }
            else if (b.Kind == "oli")
            {
                parts.Add($"{listIndex++}. {text}");
            }
            else
            {
                listIndex = 1;
                parts.Add(text);
            }
        }
        return string.Join("\n\n", parts).Trim();
    }

    public static string BlocksToMarkdown(IReadOnlyList<RichBlock> blocks)
    {
        var sb = new StringBuilder();
        var listIndex = 1;
        foreach (var b in blocks)
        {
            if (b.Kind == "page-break")
            {
                sb.AppendLine("[PAGE BREAK]").AppendLine();
                listIndex = 1;
                continue;
            }
            if (b.Kind == "scene-break")
            {
                sb.AppendLine("* * *").AppendLine();
                listIndex = 1;
                continue;
            }

            var line = RenderRunsMarkdown(b.Runs).Trim();
            if (line.Length == 0) continue;

            if (b.Kind == "h1") { sb.Append("# ").AppendLine(line).AppendLine(); listIndex = 1; }
            else if (b.Kind == "h2") { sb.Append("## ").AppendLine(line).AppendLine(); listIndex = 1; }
            else if (b.Kind == "h3") { sb.Append("### ").AppendLine(line).AppendLine(); listIndex = 1; }
            else if (b.Kind == "blockquote")
            {
                foreach (var qLine in line.Split('\n'))
                    sb.Append("> ").AppendLine(qLine);
                sb.AppendLine();
                listIndex = 1;
            }
            else if (b.Kind == "li") { sb.Append("- ").AppendLine(line); }
            else if (b.Kind == "oli") { sb.Append(listIndex++).Append(". ").AppendLine(line); }
            else { sb.AppendLine(line).AppendLine(); listIndex = 1; }
        }
        return sb.ToString().Trim();
    }

    public static string BuildStandaloneHtmlDocument(string title, string author, string bodyHtml)
    {
        var safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Untitled Manuscript" : title.Trim());
        var safeAuthor = WebUtility.HtmlEncode(author ?? string.Empty);
        var sanitized = string.IsNullOrWhiteSpace(bodyHtml) ? "<p></p>" : bodyHtml;
        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>{{safeTitle}}</title>
  <style>
    body { max-width: 720px; margin: 48px auto; padding: 0 24px; font-family: Georgia, Cambria, serif; font-size: 18px; line-height: 1.75; color: #1c1917; background: #faf8f5; }
    h1 { text-align: center; font-size: 1.8em; margin: 2em 0 0.8em; }
    h2 { font-size: 1.35em; margin: 1.5em 0 0.6em; }
    blockquote { margin: 1.2em 2em; padding: 0.6em 1em; border-left: 3px solid #b45309; font-style: italic; background: #f3efe8; }
    hr.scene-break { border: none; text-align: center; margin: 1.8em 0; }
    hr.scene-break::after { content: "* * *"; letter-spacing: 0.45em; color: #78716c; }
    div.page-break { page-break-after: always; break-after: page; height: 1px; margin: 2em 0; border-top: 1px dashed #d6d3d1; }
    table { width: 100%; border-collapse: collapse; margin: 1.2em 0; }
    td, th { border: 1px solid #d6d3d1; padding: 8px 10px; text-align: left; }
    pre { background: #f1ede6; padding: 12px 14px; border-radius: 6px; overflow-x: auto; font-family: Consolas, monospace; font-size: 14px; }
    img { max-width: 100%; height: auto; border-radius: 4px; }
    .meta-author { text-align: center; color: #57534e; font-size: 0.95em; margin-bottom: 2.5em; }
  </style>
</head>
<body>
  <h1>{{safeTitle}}</h1>
  {{(string.IsNullOrWhiteSpace(safeAuthor) ? "" : $"<p class=\"meta-author\">by {safeAuthor}</p>")}}
  {{sanitized}}
</body>
</html>
""";
    }

    private static string RenderRunsMarkdown(IReadOnlyList<RichTextRun> runs)
    {
        var sb = new StringBuilder();
        foreach (var r in runs)
        {
            if (string.IsNullOrEmpty(r.Text)) continue;
            var t = r.Text;
            if (r.Bold && r.Italic) t = $"***{t}***";
            else if (r.Bold) t = $"**{t}**";
            else if (r.Italic) t = $"*{t}*";
            if (r.Underline) t = $"<u>{t}</u>";
            sb.Append(t);
        }
        return sb.ToString();
    }

    private static string RenderRunsHtml(IReadOnlyList<RichTextRun> runs)
    {
        var sb = new StringBuilder();
        foreach (var r in runs)
        {
            if (string.IsNullOrEmpty(r.Text)) continue;
            var encoded = WebUtility.HtmlEncode(r.Text).Replace("\n", "<br/>");
            if (r.Underline) encoded = $"<u>{encoded}</u>";
            if (r.Italic) encoded = $"<em>{encoded}</em>";
            if (r.Bold) encoded = $"<strong>{encoded}</strong>";
            sb.Append(encoded);
        }
        return sb.ToString();
    }

    // =========================================================================
    // 2. NATIVE C# RTF <-> RICH BLOCKS
    // =========================================================================

    private sealed class RtfState
    {
        public bool Bold;
        public bool Italic;
        public bool Underline;
        public int FontSizeHalfPts = 24; // 12pt default
        public string Align = "left";
        public int LeftIndentTwips;
        public bool SkipGroup;
        public int UnicodeSkipCount = 1;

        public RtfState Clone() => (RtfState)MemberwiseClone();
    }

    private static readonly HashSet<string> SkippedRtfDestinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "header", "footer",
        "headerl", "headerr", "headerf", "footerl", "footerr", "footerf",
        "listtable", "listoverridetable", "revtbl", "rsidtbl", "generator",
        "xmlnstbl", "themedata", "colorschememapping", "latentstyles", "datastore",
        "mmathPr", "fldinst", "object", "datafield"
    };

    public static List<RichBlock> ParseRtfToBlocks(string rtfContent)
    {
        var blocks = new List<RichBlock>();
        if (string.IsNullOrWhiteSpace(rtfContent)) return blocks;

        var stack = new Stack<RtfState>();
        var state = new RtfState();
        var currentRuns = new List<RichTextRun>();
        var currentText = new StringBuilder();
        var currentAlign = "left";
        var currentMaxHalfPts = 24;
        var currentIndent = 0;
        var isBullet = false;

        void FlushRun()
        {
            if (currentText.Length == 0) return;
            currentRuns.Add(new RichTextRun(currentText.ToString(), state.Bold, state.Italic, state.Underline));
            currentText.Clear();
        }

        void FlushParagraph()
        {
            FlushRun();
            var merged = MergeAdjacentRuns(currentRuns);
            var flat = string.Concat(merged.Select(r => r.Text)).Trim();
            if (flat.Length > 0)
            {
                if (flat is "***" or "* * *" or "---")
                {
                    blocks.Add(new RichBlock("scene-break", "center", [new RichTextRun("* * *", false, false, false)]));
                }
                else if (isBullet || flat.StartsWith("• ") || flat.StartsWith("· "))
                {
                    var cleaned = StripLeadingBullet(merged);
                    blocks.Add(new RichBlock("li", currentAlign, cleaned));
                }
                else if (currentMaxHalfPts >= 34 || (flat.Length <= 110 && ChapterHeadingRx().IsMatch(flat)))
                {
                    blocks.Add(new RichBlock("h1", currentAlign == "left" ? "center" : currentAlign, merged));
                }
                else if (currentMaxHalfPts >= 28 && flat.Length <= 120)
                {
                    blocks.Add(new RichBlock("h2", currentAlign, merged));
                }
                else if (currentIndent >= 540)
                {
                    blocks.Add(new RichBlock("blockquote", currentAlign, merged));
                }
                else
                {
                    blocks.Add(new RichBlock("p", currentAlign, merged));
                }
            }

            currentRuns.Clear();
            currentAlign = state.Align;
            currentMaxHalfPts = state.FontSizeHalfPts;
            currentIndent = state.LeftIndentTwips;
            isBullet = false;
        }

        var len = rtfContent.Length;
        var i = 0;
        while (i < len)
        {
            var c = rtfContent[i];

            if (c == '{')
            {
                FlushRun();
                stack.Push(state.Clone());
                i++;
                continue;
            }

            if (c == '}')
            {
                FlushRun();
                if (stack.Count > 0) state = stack.Pop();
                i++;
                continue;
            }

            if (c == '\r' || c == '\n')
            {
                i++;
                continue;
            }

            if (c == '\\')
            {
                i++;
                if (i >= len) break;

                var next = rtfContent[i];
                if (next == '*' && i + 1 < len && rtfContent[i + 1] == '\\')
                {
                    state.SkipGroup = true;
                    i++;
                    continue;
                }

                if (next is '\\' or '{' or '}')
                {
                    if (!state.SkipGroup) currentText.Append(next);
                    i++;
                    continue;
                }

                if (next == '~')
                {
                    if (!state.SkipGroup) currentText.Append('\u00A0');
                    i++;
                    continue;
                }

                if (next == '-')
                {
                    if (!state.SkipGroup) currentText.Append('\u00AD');
                    i++;
                    continue;
                }

                if (next == '_')
                {
                    if (!state.SkipGroup) currentText.Append('\u2011');
                    i++;
                    continue;
                }

                if (next == '\'' && i + 2 < len)
                {
                    var hex = rtfContent.Substring(i + 1, 2);
                    if (!state.SkipGroup && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bVal))
                    {
                        currentText.Append(DecodeWin1252Byte((byte)bVal));
                    }
                    i += 3;
                    continue;
                }

                if (!char.IsLetter(next))
                {
                    i++;
                    continue;
                }

                // Read control word
                var wordStart = i;
                while (i < len && char.IsLetter(rtfContent[i])) i++;
                var word = rtfContent[wordStart..i];

                // Optional numeric parameter
                var hasParam = false;
                var param = 0;
                var neg = false;
                if (i < len && rtfContent[i] == '-') { neg = true; i++; }
                var numStart = i;
                while (i < len && char.IsDigit(rtfContent[i])) i++;
                if (i > numStart)
                {
                    hasParam = int.TryParse(rtfContent[numStart..i], NumberStyles.Integer, CultureInfo.InvariantCulture, out param);
                    if (neg) param = -param;
                }

                // Single space delimiter after control word is consumed by RTF spec
                if (i < len && rtfContent[i] == ' ') i++;

                if (SkippedRtfDestinations.Contains(word))
                {
                    state.SkipGroup = true;
                    continue;
                }

                if (state.SkipGroup) continue;

                switch (word)
                {
                    case "b":
                        FlushRun();
                        state.Bold = !hasParam || param != 0;
                        break;
                    case "i":
                        FlushRun();
                        state.Italic = !hasParam || param != 0;
                        break;
                    case "ul":
                        FlushRun();
                        state.Underline = !hasParam || param != 0;
                        break;
                    case "ulnone":
                        FlushRun();
                        state.Underline = false;
                        break;
                    case "plain":
                        FlushRun();
                        state.Bold = false;
                        state.Italic = false;
                        state.Underline = false;
                        state.FontSizeHalfPts = 24;
                        break;
                    case "fs":
                        if (hasParam && param > 0)
                        {
                            state.FontSizeHalfPts = param;
                            if (param > currentMaxHalfPts) currentMaxHalfPts = param;
                        }
                        break;
                    case "pard":
                        FlushRun();
                        state.Align = "left";
                        state.LeftIndentTwips = 0;
                        currentAlign = "left";
                        currentIndent = 0;
                        break;
                    case "ql":
                        state.Align = "left";
                        currentAlign = "left";
                        break;
                    case "qc":
                        state.Align = "center";
                        currentAlign = "center";
                        break;
                    case "qr":
                        state.Align = "right";
                        currentAlign = "right";
                        break;
                    case "qj":
                        state.Align = "justify";
                        currentAlign = "justify";
                        break;
                    case "li":
                        if (hasParam)
                        {
                            state.LeftIndentTwips = param;
                            currentIndent = param;
                        }
                        break;
                    case "pntext":
                    case "bullet":
                        isBullet = true;
                        break;
                    case "par":
                        FlushParagraph();
                        break;
                    case "line":
                        currentText.Append('\n');
                        break;
                    case "tab":
                        currentText.Append('\t');
                        break;
                    case "page":
                        FlushParagraph();
                        blocks.Add(new RichBlock("page-break", "center", []));
                        break;
                    case "emdash":
                        currentText.Append('—');
                        break;
                    case "endash":
                        currentText.Append('–');
                        break;
                    case "lquote":
                        currentText.Append('‘');
                        break;
                    case "rquote":
                        currentText.Append('’');
                        break;
                    case "ldblquote":
                        currentText.Append('“');
                        break;
                    case "rdblquote":
                        currentText.Append('”');
                        break;
                    case "uc":
                        if (hasParam && param >= 0) state.UnicodeSkipCount = param;
                        break;
                    case "u":
                        if (hasParam)
                        {
                            var codeUnit = param < 0 ? param + 65536 : param;
                            currentText.Append((char)codeUnit);
                            // Skip fallback ANSI characters according to \ucN
                            var skipped = 0;
                            while (skipped < state.UnicodeSkipCount && i < len)
                            {
                                if (rtfContent[i] == '\\' && i + 3 < len && rtfContent[i + 1] == '\'')
                                {
                                    i += 4;
                                }
                                else if (rtfContent[i] is '{' or '}')
                                {
                                    break;
                                }
                                else
                                {
                                    i++;
                                }
                                skipped++;
                            }
                        }
                        break;
                }

                continue;
            }

            if (!state.SkipGroup)
            {
                currentText.Append(c);
            }
            i++;
        }

        FlushParagraph();
        return blocks;
    }

    public static string RichHtmlToRtf(string html)
    {
        var blocks = ParseHtmlToBlocks(html);
        var sb = new StringBuilder();
        sb.AppendLine(@"{\rtf1\ansi\ansicpg1252\deff0\nouicompat");
        sb.AppendLine(@"{\fonttbl{\f0\froman\fcharset0 Georgia;}{\f1\fswiss\fcharset0 Segoe UI;}}");
        sb.AppendLine(@"\viewkind4\uc1\f0\fs24");

        for (var idx = 0; idx < blocks.Count; idx++)
        {
            var b = blocks[idx];
            if (b.Kind == "page-break")
            {
                sb.AppendLine(@"\page");
                continue;
            }

            var alignCode = b.Align switch
            {
                "center" => @"\qc",
                "right" => @"\qr",
                "justify" => @"\qj",
                _ => @"\ql"
            };

            if (b.Kind == "scene-break")
            {
                sb.AppendLine(@"\pard\sa180\sb180\qc * * *\par");
                continue;
            }

            var prefix = b.Kind switch
            {
                "h1" => $@"\pard\sb360\sa200{alignCode}\fs36\b ",
                "h2" => $@"\pard\sb280\sa160{alignCode}\fs30\b ",
                "h3" => $@"\pard\sb220\sa120{alignCode}\fs26\b ",
                "blockquote" => $@"\pard\li720\ri720\sa140{alignCode}\fs24\i ",
                "li" => $@"\pard\li540\fi-240\sa100{alignCode}\fs24 \u8226?  ",
                "oli" => $@"\pard\li540\fi-240\sa100{alignCode}\fs24 {idx + 1}. ",
                _ => $@"\pard\sa140{alignCode}\fs24 "
            };

            sb.Append(prefix);
            var isHeading = b.Kind is "h1" or "h2" or "h3";
            var isQuote = b.Kind == "blockquote";

            foreach (var run in b.Runs)
            {
                var useB = run.Bold && !isHeading;
                var useI = run.Italic && !isQuote;
                var useU = run.Underline;

                if (useB || useI || useU) sb.Append('{');
                if (useB) sb.Append(@"\b ");
                if (useI) sb.Append(@"\i ");
                if (useU) sb.Append(@"\ul ");
                sb.Append(EscapeRtfText(run.Text));
                if (useB || useI || useU) sb.Append('}');
            }

            if (isHeading) sb.Append(@"\b0\fs24");
            if (isQuote) sb.Append(@"\i0");
            sb.AppendLine(@"\par");
        }

        sb.Append('}');
        return sb.ToString();
    }

    private static string EscapeRtfText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\\') sb.Append(@"\\");
            else if (ch == '{') sb.Append(@"\{");
            else if (ch == '}') sb.Append(@"\}");
            else if (ch == '\n') sb.Append(@"\line ");
            else if (ch == '\t') sb.Append(@"\tab ");
            else if (ch < 128) sb.Append(ch);
            else
            {
                var signed = (short)ch;
                sb.Append(@"\u").Append(signed).Append('?');
            }
        }
        return sb.ToString();
    }

    private static char DecodeWin1252Byte(byte b) => b switch
    {
        0x80 => '€',
        0x85 => '…',
        0x91 => '‘',
        0x92 => '’',
        0x93 => '“',
        0x94 => '”',
        0x95 => '•',
        0x96 => '–',
        0x97 => '—',
        0x99 => '™',
        _ => (char)b
    };

    // =========================================================================
    // 3. FORMAT-PRESERVING OPENXML DOCX <-> RICH BLOCKS
    // =========================================================================

    public static List<RichBlock> ReadDocxToBlocks(string docxPath)
    {
        var blocks = new List<RichBlock>();
        using var archive = ZipFile.OpenRead(docxPath);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("Invalid .docx file: missing word/document.xml.");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);

        foreach (var para in doc.Descendants(W + "p"))
        {
            var pPr = para.Element(W + "pPr");
            var styleVal = pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? string.Empty;
            var jcVal = pPr?.Element(W + "jc")?.Attribute(W + "val")?.Value?.ToLowerInvariant() ?? "left";
            var align = jcVal switch
            {
                "center" => "center",
                "right" => "right",
                "both" or "distribute" => "justify",
                _ => "left"
            };
            var hasNumPr = pPr?.Element(W + "numPr") is not null;
            var leftIndentAttr = pPr?.Element(W + "ind")?.Attribute(W + "left")?.Value;
            var leftIndent = int.TryParse(leftIndentAttr, out var li) ? li : 0;

            var hasPageBreakBefore = pPr?.Element(W + "pageBreakBefore") is not null;
            if (hasPageBreakBefore && blocks.Count > 0)
            {
                blocks.Add(new RichBlock("page-break", "center", []));
            }

            var runs = new List<RichTextRun>();
            var sawPageBreak = false;

            foreach (var r in para.Elements(W + "r"))
            {
                var rPr = r.Element(W + "rPr");
                var bold = IsWordToggleOn(rPr?.Element(W + "b"));
                var italic = IsWordToggleOn(rPr?.Element(W + "i"));
                var underline = rPr?.Element(W + "u") is { } uEl &&
                                !string.Equals(uEl.Attribute(W + "val")?.Value, "none", StringComparison.OrdinalIgnoreCase);

                var sb = new StringBuilder();
                foreach (var child in r.Elements())
                {
                    if (child.Name == W + "t") sb.Append(child.Value);
                    else if (child.Name == W + "tab") sb.Append('\t');
                    else if (child.Name == W + "br")
                    {
                        if (string.Equals(child.Attribute(W + "type")?.Value, "page", StringComparison.OrdinalIgnoreCase))
                        {
                            sawPageBreak = true;
                        }
                        else
                        {
                            sb.Append('\n');
                        }
                    }
                }

                if (sb.Length > 0)
                    runs.Add(new RichTextRun(sb.ToString(), bold, italic, underline));
            }

            var merged = MergeAdjacentRuns(runs);
            var flat = string.Concat(merged.Select(x => x.Text)).Trim();

            if (flat.Length > 0)
            {
                if (flat is "***" or "* * *" or "---")
                {
                    blocks.Add(new RichBlock("scene-break", "center", [new RichTextRun("* * *", false, false, false)]));
                }
                else
                {
                    var isBulletRun = flat.StartsWith("• ", StringComparison.Ordinal) || styleVal.Contains("listbullet", StringComparison.OrdinalIgnoreCase);
                    var isNumberRun = styleVal.Contains("listnumber", StringComparison.OrdinalIgnoreCase) || (leftIndent >= 360 && NumberedLineRx().IsMatch(flat));

                    if (isBulletRun && merged.Count > 0 && merged[0].Text.StartsWith("• ", StringComparison.Ordinal))
                    {
                        merged[0] = merged[0] with { Text = merged[0].Text[2..] };
                    }
                    else if (isNumberRun && merged.Count > 0)
                    {
                        merged[0] = merged[0] with { Text = NumberedLineRx().Replace(merged[0].Text, string.Empty) };
                    }

                    var kind = styleVal.ToLowerInvariant() switch
                    {
                        var s when s.Contains("heading1") || s == "title" => "h1",
                        var s when s.Contains("heading2") || s == "subtitle" => "h2",
                        var s when s.Contains("heading3") => "h3",
                        var s when s.Contains("quote") => "blockquote",
                        _ when isBulletRun || hasNumPr => "li",
                        _ when isNumberRun => "oli",
                        _ when leftIndent >= 540 => "blockquote",
                        _ when flat.Length <= 110 && ChapterHeadingRx().IsMatch(flat) => "h1",
                        _ => "p"
                    };
                    blocks.Add(new RichBlock(kind, align, merged));
                }
            }

            if (sawPageBreak)
            {
                blocks.Add(new RichBlock("page-break", "center", []));
            }
        }

        return blocks;
    }

    public static void WriteBlocksToDocx(string docxPath, IReadOnlyList<RichBlock> blocks)
    {
        var tmpPath = docxPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var fs = File.Create(tmpPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipUtf8(archive, "[Content_Types].xml", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                      <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                      <Default Extension="xml" ContentType="application/xml"/>
                      <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                      <Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
                    </Types>
                    """);

                WriteZipUtf8(archive, "_rels/.rels", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                    </Relationships>
                    """);

                WriteZipUtf8(archive, "word/_rels/document.xml.rels", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                    </Relationships>
                    """);

                WriteZipUtf8(archive, "word/styles.xml", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                      <w:style w:type="paragraph" w:default="1" w:styleId="Normal">
                        <w:name w:val="Normal"/>
                        <w:rPr><w:rFonts w:ascii="Georgia" w:hAnsi="Georgia"/><w:sz w:val="24"/></w:rPr>
                      </w:style>
                      <w:style w:type="paragraph" w:styleId="Heading1">
                        <w:name w:val="heading 1"/>
                        <w:basedOn w:val="Normal"/>
                        <w:pPr><w:jc w:val="center"/><w:spacing w:before="360" w:after="200"/></w:pPr>
                        <w:rPr><w:b/><w:sz w:val="36"/></w:rPr>
                      </w:style>
                      <w:style w:type="paragraph" w:styleId="Heading2">
                        <w:name w:val="heading 2"/>
                        <w:basedOn w:val="Normal"/>
                        <w:pPr><w:spacing w:before="260" w:after="140"/></w:pPr>
                        <w:rPr><w:b/><w:sz w:val="30"/></w:rPr>
                      </w:style>
                      <w:style w:type="paragraph" w:styleId="Heading3">
                        <w:name w:val="heading 3"/>
                        <w:basedOn w:val="Normal"/>
                        <w:pPr><w:spacing w:before="200" w:after="100"/></w:pPr>
                        <w:rPr><w:b/><w:sz w:val="26"/></w:rPr>
                      </w:style>
                      <w:style w:type="paragraph" w:styleId="Quote">
                        <w:name w:val="Quote"/>
                        <w:basedOn w:val="Normal"/>
                        <w:pPr><w:ind w:left="720" w:right="720"/></w:pPr>
                        <w:rPr><w:i/></w:rPr>
                      </w:style>
                    </w:styles>
                    """);

                var body = new XElement(W + "body");
                var olCounter = 1;

                foreach (var block in blocks)
                {
                    if (block.Kind == "page-break")
                    {
                        olCounter = 1;
                        body.Add(new XElement(W + "p",
                            new XElement(W + "r",
                                new XElement(W + "br", new XAttribute(W + "type", "page")))));
                        continue;
                    }

                    var p = new XElement(W + "p");
                    var pPr = new XElement(W + "pPr");

                    if (block.Kind == "h1") pPr.Add(new XElement(W + "pStyle", new XAttribute(W + "val", "Heading1")));
                    else if (block.Kind == "h2") pPr.Add(new XElement(W + "pStyle", new XAttribute(W + "val", "Heading2")));
                    else if (block.Kind == "h3") pPr.Add(new XElement(W + "pStyle", new XAttribute(W + "val", "Heading3")));
                    else if (block.Kind == "blockquote") pPr.Add(new XElement(W + "pStyle", new XAttribute(W + "val", "Quote")));
                    else if (block.Kind == "li") pPr.Add(new XElement(W + "pStyle", new XAttribute(W + "val", "ListBullet")));
                    else if (block.Kind == "oli") pPr.Add(new XElement(W + "pStyle", new XAttribute(W + "val", "ListNumber")));

                    var jc = block.Kind == "scene-break" ? "center" : block.Align switch
                    {
                        "center" => "center",
                        "right" => "right",
                        "justify" => "both",
                        _ => null
                    };
                    if (jc is not null) pPr.Add(new XElement(W + "jc", new XAttribute(W + "val", jc)));

                    if (block.Kind is "li" or "oli")
                    {
                        pPr.Add(new XElement(W + "ind", new XAttribute(W + "left", "540"), new XAttribute(W + "hanging", "240")));
                    }
                    else
                    {
                        olCounter = 1;
                    }

                    if (pPr.HasElements) p.Add(pPr);

                    if (block.Kind == "scene-break")
                    {
                        p.Add(BuildWordRun("* * *", false, false, false));
                    }
                    else
                    {
                        if (block.Kind == "li") p.Add(BuildWordRun("• ", false, false, false));
                        else if (block.Kind == "oli") p.Add(BuildWordRun($"{olCounter++}. ", false, false, false));

                        foreach (var run in block.Runs)
                        {
                            var lines = run.Text.Split('\n');
                            for (var i = 0; i < lines.Length; i++)
                            {
                                if (lines[i].Length > 0)
                                    p.Add(BuildWordRun(lines[i], run.Bold, run.Italic, run.Underline));
                                if (i < lines.Length - 1)
                                    p.Add(new XElement(W + "r", new XElement(W + "br")));
                            }
                        }
                    }

                    body.Add(p);
                }

                var documentXml = new XDocument(
                    new XDeclaration("1.0", "UTF-8", "yes"),
                    new XElement(W + "document",
                        new XAttribute(XNamespace.Xmlns + "w", W.NamespaceName),
                        body));

                var entry = archive.CreateEntry("word/document.xml", CompressionLevel.Optimal);
                using var es = entry.Open();
                documentXml.Save(es);
            }

            File.Move(tmpPath, docxPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch { } }
        }
    }

    public static List<RichBlock> ReadOdtToBlocks(string odtPath)
    {
        var blocks = new List<RichBlock>();
        using var archive = ZipFile.OpenRead(odtPath);
        var entry = archive.GetEntry("content.xml")
            ?? throw new InvalidDataException("Invalid .odt file: missing content.xml.");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        foreach (var el in doc.Descendants().Where(x => x.Name == OdtText + "p" || x.Name == OdtText + "h"))
        {
            var txt = el.Value.Trim();
            if (txt.Length == 0) continue;
            var isHeading = el.Name == OdtText + "h";
            if (txt is "***" or "* * *" or "---")
                blocks.Add(new RichBlock("scene-break", "center", [new RichTextRun("* * *", false, false, false)]));
            else
                blocks.Add(new RichBlock(isHeading ? "h1" : "p", isHeading ? "center" : "left", [new RichTextRun(txt, isHeading, false, false)]));
        }
        return blocks;
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static XElement BuildWordRun(string text, bool bold, bool italic, bool underline)
    {
        var r = new XElement(W + "r");
        if (bold || italic || underline)
        {
            var rPr = new XElement(W + "rPr");
            if (bold) rPr.Add(new XElement(W + "b"));
            if (italic) rPr.Add(new XElement(W + "i"));
            if (underline) rPr.Add(new XElement(W + "u", new XAttribute(W + "val", "single")));
            r.Add(rPr);
        }
        r.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text));
        return r;
    }

    private static bool IsWordToggleOn(XElement? el)
    {
        if (el is null) return false;
        var val = el.Attribute(W + "val")?.Value;
        return val is null || (!val.Equals("0", StringComparison.OrdinalIgnoreCase) && !val.Equals("false", StringComparison.OrdinalIgnoreCase));
    }

    private static List<RichTextRun> StripLeadingBullet(List<RichTextRun> runs)
    {
        if (runs.Count == 0) return runs;
        var first = runs[0];
        var stripped = Regex.Replace(first.Text, @"^\s*[•·\-\*]\s*", string.Empty);
        var copy = new List<RichTextRun>(runs);
        copy[0] = first with { Text = stripped };
        return copy;
    }

    private static List<RichTextRun> MergeAdjacentRuns(List<RichTextRun> runs)
    {
        var result = new List<RichTextRun>();
        foreach (var r in runs)
        {
            if (string.IsNullOrEmpty(r.Text)) continue;
            if (result.Count > 0)
            {
                var last = result[^1];
                if (last.Bold == r.Bold && last.Italic == r.Italic && last.Underline == r.Underline)
                {
                    result[^1] = last with { Text = last.Text + r.Text };
                    continue;
                }
            }
            result.Add(r);
        }
        return result;
    }

    private static string ExtractAlignment(string attrs)
    {
        var m = Regex.Match(attrs, @"text-align\s*:\s*(left|center|right|justify)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "left";
    }

    private static void WriteZipUtf8(ZipArchive archive, string name, string content)
    {
        var e = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(content);
    }

    [GeneratedRegex(@"^(?:chapter\s+(?:\d+|[ivxlcdm]+|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty\w*)|prologue|epilogue|part\s+(?:\d+|[ivxlcdm]+|[a-z]+)|dedication|acknowledg\w*|author'?s\s+note|about\s+the\s+author)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterHeadingRx();

    [GeneratedRegex(@"^[-*•]\s+")]
    private static partial Regex BulletLineRx();

    [GeneratedRegex(@"^\d+\.\s+")]
    private static partial Regex NumberedLineRx();

    [GeneratedRegex(@"\*\*(?<bold>[^*\n]+)\*\*|(?<!\*)\*(?<italic>[^*\n]+)\*(?!\*)|__(?<under>[^_\n]+)__")]
    private static partial Regex InlineMarkdownRx();

    [GeneratedRegex(@"<(script|style|xml|meta|link)[^>]*>[\s\S]*?</\1>|<(meta|link)[^>]*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyleRx();

    [GeneratedRegex(@"<!--[\s\S]*?-->")]
    private static partial Regex HtmlCommentRx();

    [GeneratedRegex(@"\s*(?:class|style)\s*=\s*""[^""]*mso-[^""]*""", RegexOptions.IgnoreCase)]
    private static partial Regex WordMsoJunkRx();

    [GeneratedRegex(@"<(?<tag>h1|h2|h3|p|blockquote|li|div)\b(?<attrs>[^>]*)>(?<inner>[\s\S]*?)</\k<tag>>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockElementRx();

    [GeneratedRegex(@"<(?<close>/?)(?<tag>strong|b|em|i|u|br|span)\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineTagRx();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex StripTagsRx();
}
