using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace DtwBookPublisher.Core.Services;

public sealed record ManuscriptDocument(
    string FilePath,
    string Format,
    string Content,
    int WordCount,
    bool ExistsOnDisk,
    string ContentHtml = "",
    string OriginalBackupPath = "",
    string DocTitle = "",
    string DocAuthor = "",
    string DetectedVariant = "");

/// <summary>
/// Native C#/.NET multi-format manuscript reader and writer.
/// Reads: .doc (legacy Word 97-2003 OLE2 binary), .docx, .pdf, .epub, .odt, .rtf, .html, .htm, .txt, .md.
/// Writes: KDP-ready Word .docx (or .rtf/.txt/.md), preserving untouched original source files
/// and enforcing public repo hygiene (never writes inside a Git working tree).
/// </summary>
public static partial class ManuscriptService
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace OdtText = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";

    public static readonly string[] SupportedReadExtensions =
    [
        ".doc", ".docx", ".pdf", ".epub", ".odt", ".rtf", ".txt", ".md", ".html", ".htm"
    ];

    public static string GetDefaultManuscriptsDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DtwBookPublisher", "manuscripts");
    }

    public static string GetDefaultManuscriptPath(string projectId)
    {
        var safeId = Guid.TryParse(projectId, out var parsed) ? parsed.ToString() : Guid.NewGuid().ToString();
        return Path.Combine(GetDefaultManuscriptsDirectory(), $"{safeId}.docx");
    }

    public static ManuscriptDocument Load(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new ManuscriptDocument(string.Empty, "docx", string.Empty, 0, false);
        }

        var fullPath = Path.GetFullPath(filePath.Trim());
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!File.Exists(fullPath))
        {
            return new ManuscriptDocument(fullPath, ext.TrimStart('.'), string.Empty, 0, false, string.Empty, string.Empty);
        }

        string normalized;
        string contentHtml;
        string docTitle = string.Empty;
        string docAuthor = string.Empty;
        string detectedVariant = ext.TrimStart('.');

        switch (ext)
        {
            case ".doc":
            {
                var docRes = LegacyDocReader.Read(fullPath);
                normalized = CleanImportedManuscript(docRes.PlainText);
                contentHtml = string.IsNullOrWhiteSpace(docRes.RichHtml)
                    ? RichFormatConverter.PlainTextToRichHtml(normalized)
                    : docRes.RichHtml;
                docTitle = docRes.DocTitle;
                docAuthor = docRes.DocAuthor;
                detectedVariant = docRes.DetectedVariant;
                break;
            }
            case ".rtf":
            {
                var blocks = RichFormatConverter.ParseRtfToBlocks(File.ReadAllText(fullPath, Encoding.Latin1));
                contentHtml = RichFormatConverter.BlocksToHtml(blocks);
                normalized = CleanImportedManuscript(RichFormatConverter.BlocksToPlainText(blocks));
                break;
            }
            case ".docx":
            {
                var blocks = RichFormatConverter.ReadDocxToBlocks(fullPath);
                contentHtml = RichFormatConverter.BlocksToHtml(blocks);
                normalized = CleanImportedManuscript(RichFormatConverter.BlocksToPlainText(blocks));
                (docTitle, docAuthor) = TryReadDocxCoreProperties(fullPath);
                break;
            }
            case ".odt":
            {
                var blocks = RichFormatConverter.ReadOdtToBlocks(fullPath);
                contentHtml = RichFormatConverter.BlocksToHtml(blocks);
                normalized = CleanImportedManuscript(RichFormatConverter.BlocksToPlainText(blocks));
                break;
            }
            case ".html":
            case ".htm":
            {
                var rawHtml = File.ReadAllText(fullPath, Encoding.UTF8);
                var blocks = RichFormatConverter.ParseHtmlToBlocks(rawHtml);
                contentHtml = RichFormatConverter.BlocksToHtml(blocks);
                normalized = CleanImportedManuscript(RichFormatConverter.BlocksToPlainText(blocks));
                break;
            }
            case ".pdf":
            {
                normalized = CleanImportedManuscript(ReadPdfText(fullPath));
                contentHtml = RichFormatConverter.PlainTextToRichHtml(normalized);
                break;
            }
            case ".epub":
            {
                normalized = CleanImportedManuscript(ReadEpubText(fullPath));
                contentHtml = RichFormatConverter.PlainTextToRichHtml(normalized);
                break;
            }
            case ".txt":
            case ".md":
            {
                normalized = CleanImportedManuscript(File.ReadAllText(fullPath, Encoding.UTF8));
                contentHtml = RichFormatConverter.PlainTextToRichHtml(normalized);
                break;
            }
            default:
                throw new NotSupportedException(
                    $"Unsupported manuscript format '{ext}'. Supported formats: {string.Join(", ", SupportedReadExtensions)}.");
        }

        return new ManuscriptDocument(
            fullPath,
            ext.TrimStart('.'),
            normalized,
            CountWords(normalized),
            true,
            contentHtml,
            string.Empty,
            docTitle,
            docAuthor,
            detectedVariant);
    }

    private static (string Title, string Author) TryReadDocxCoreProperties(string docxPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(docxPath);
            var coreEntry = archive.GetEntry("docProps/core.xml");
            if (coreEntry is null) return (string.Empty, string.Empty);
            using var stream = coreEntry.Open();
            var doc = XDocument.Load(stream);
            XNamespace dc = "http://purl.org/dc/elements/1.1/";
            var title = (doc.Descendants(dc + "title").FirstOrDefault()?.Value ?? string.Empty).Trim();
            var author = (doc.Descendants(dc + "creator").FirstOrDefault()?.Value ?? string.Empty).Trim();
            return (title, author);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    public static string EnsureOriginalBackup(string sourceFilePath, string? projectId = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath)) return string.Empty;
        try
        {
            var originalsDir = Path.Combine(GetDefaultManuscriptsDirectory(), "originals");
            KdpAutomationService.ValidateUserDataDirectory(originalsDir);
            Directory.CreateDirectory(originalsDir);
            var safePrefix = Guid.TryParse(projectId, out var g) ? g.ToString("N")[..8] : "orig";
            var srcName = Path.GetFileName(sourceFilePath);
            var backupPath = Path.Combine(originalsDir, $"{safePrefix}-{srcName}");
            if (!File.Exists(backupPath))
            {
                File.Copy(sourceFilePath, backupPath, overwrite: false);
            }
            return backupPath;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static ManuscriptDocument Save(string filePath, string content, string? contentHtml = null, string? projectId = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A destination file path is required.", nameof(filePath));
        }

        var fullPath = Path.GetFullPath(filePath.Trim());
        var parentDir = Path.GetDirectoryName(fullPath) ?? throw new ArgumentException("Invalid file path.", nameof(filePath));

        // Enforce public repo hygiene: never save private manuscripts inside a Git working tree.
        KdpAutomationService.ValidateUserDataDirectory(parentDir);
        Directory.CreateDirectory(parentDir);

        // Preserve original file untouched as backup before any first modification
        var backupPath = File.Exists(fullPath) ? EnsureOriginalBackup(fullPath, projectId) : string.Empty;

        var hasHtml = !string.IsNullOrWhiteSpace(contentHtml);
        var blocks = hasHtml
            ? RichFormatConverter.ParseHtmlToBlocks(contentHtml!)
            : RichFormatConverter.ParsePlainTextToBlocks(content ?? string.Empty);
        var sanitizedHtml = RichFormatConverter.BlocksToHtml(blocks);
        var normalized = hasHtml && string.IsNullOrWhiteSpace(content)
            ? RichFormatConverter.BlocksToPlainText(blocks)
            : (content ?? string.Empty).Replace("\r\n", "\n");

        var ext = Path.GetExtension(fullPath).ToLowerInvariant();

        if (ext == ".txt" || ext == ".md")
        {
            var tmp = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, normalized.Replace("\n", Environment.NewLine), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, fullPath, overwrite: true);
        }
        else if (ext == ".rtf")
        {
            var rtf = RichFormatConverter.RichHtmlToRtf(sanitizedHtml);
            var tmp = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, rtf, Encoding.ASCII);
            File.Move(tmp, fullPath, overwrite: true);
        }
        else
        {
            // Convert read-only/source formats (.pdf, .epub, .odt, .html) to a KDP-ready .docx without overwriting the original source.
            if (ext != ".docx")
            {
                fullPath = Path.ChangeExtension(fullPath, ".docx");
                ext = ".docx";
            }

            RichFormatConverter.WriteBlocksToDocx(fullPath, blocks);
        }

        return new ManuscriptDocument(fullPath, ext.TrimStart('.'), normalized, CountWords(normalized), true, sanitizedHtml, backupPath);
    }

    public static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var count = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }
        return count;
    }

    private static string ReadPdfText(string pdfPath)
    {
        using var document = PdfDocument.Open(pdfPath);
        var pageLineLists = new List<List<(string Text, double Top, double Height)>>(document.NumberOfPages);

        foreach (var page in document.GetPages())
        {
            var words = page.GetWords().ToList();
            if (words.Count == 0) continue;

            // Group words into visual lines using baseline Y proximity
            var lines = new List<(double BaselineY, double Height, List<UglyToad.PdfPig.Content.Word> Words)>();
            foreach (var word in words.OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
            {
                var y = word.BoundingBox.Bottom;
                var h = Math.Max(6.0, word.BoundingBox.Height);
                var matchedIdx = -1;
                for (var i = 0; i < lines.Count; i++)
                {
                    if (Math.Abs(lines[i].BaselineY - y) <= Math.Max(3.0, lines[i].Height * 0.45))
                    {
                        matchedIdx = i;
                        break;
                    }
                }

                if (matchedIdx >= 0)
                {
                    lines[matchedIdx].Words.Add(word);
                }
                else
                {
                    lines.Add((y, h, [word]));
                }
            }

            var pageLines = new List<(string Text, double Top, double Height)>();
            foreach (var line in lines.OrderByDescending(l => l.BaselineY))
            {
                var sorted = line.Words.OrderBy(w => w.BoundingBox.Left).ToList();
                var text = string.Join(" ", sorted.Select(w => w.Text.Trim()).Where(t => t.Length > 0));
                if (!string.IsNullOrWhiteSpace(text))
                {
                    pageLines.Add((text, line.BaselineY, line.Height));
                }
            }

            if (pageLines.Count > 0)
            {
                pageLineLists.Add(pageLines);
            }
        }

        // Detect repeating running headers/footers across pages (appearing on >= 30% of pages, min 2)
        var edgeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (pageLineLists.Count >= 2)
        {
            foreach (var pl in pageLineLists)
            {
                var first = NormalizeEdgeHeaderKey(pl[0].Text);
                var last = NormalizeEdgeHeaderKey(pl[^1].Text);
                if (first.Length > 0) edgeCounts[first] = edgeCounts.TryGetValue(first, out var c1) ? c1 + 1 : 1;
                if (last.Length > 0 && last != first) edgeCounts[last] = edgeCounts.TryGetValue(last, out var c2) ? c2 + 1 : 1;
            }
        }

        var repeatThreshold = Math.Max(2, (int)Math.Ceiling(pageLineLists.Count * 0.3));
        var repeatingEdges = edgeCounts
            .Where(kv => kv.Value >= repeatThreshold)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var outputPages = new List<string>();
        foreach (var pl in pageLineLists)
        {
            var filtered = new List<(string Text, double Top, double Height)>();
            for (var i = 0; i < pl.Count; i++)
            {
                var line = pl[i];
                var isEdge = i == 0 || i == pl.Count - 1;
                if (isEdge && (repeatingEdges.Contains(NormalizeEdgeHeaderKey(line.Text)) || IsPageNumberOrFooterLine(line.Text)))
                {
                    continue;
                }
                filtered.Add(line);
            }

            if (filtered.Count == 0) continue;

            // Compute median vertical gap between consecutive lines to preserve real paragraph breaks
            var gaps = new List<double>();
            for (var i = 1; i < filtered.Count; i++)
            {
                var gap = filtered[i - 1].Top - filtered[i].Top;
                if (gap > 2 && gap < 80) gaps.Add(gap);
            }
            gaps.Sort();
            var normalGap = gaps.Count > 0 ? gaps[gaps.Count / 2] : 14.0;
            var paraThreshold = Math.Max(normalGap * 1.45, 16.0);

            var sb = new StringBuilder();
            for (var i = 0; i < filtered.Count; i++)
            {
                var text = filtered[i].Text;
                if (i == 0)
                {
                    sb.Append(text);
                    continue;
                }

                var gap = filtered[i - 1].Top - filtered[i].Top;
                var isHeading = ChapterStartLineRegex().IsMatch(text) || ChapterStartLineRegex().IsMatch(filtered[i - 1].Text);
                if (gap >= paraThreshold || isHeading)
                {
                    sb.Append("\n\n").Append(text);
                }
                else if (filtered[i - 1].Text.EndsWith('-'))
                {
                    // Rejoin hyphenated line-wrap cleanly
                    sb.Length -= 1;
                    sb.Append(text);
                }
                else
                {
                    sb.Append(' ').Append(text);
                }
            }

            outputPages.Add(sb.ToString());
        }

        return string.Join("\n\n", outputPages);
    }

    private static string NormalizeEdgeHeaderKey(string line)
    {
        var stripped = PageNumberTokenRegex().Replace(line.Trim(), "#");
        return stripped.Trim();
    }

    private static bool IsPageNumberOrFooterLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return true;
        if (PurePageLineRegex().IsMatch(trimmed)) return true;
        if (trimmed.Contains("Bookshelf", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("Page", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.Contains("UTC", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("Contents", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Strips export/provenance metadata blocks, JSON headers, SHA-256 hashes, and TOC boilerplate
    /// so the author's manuscript editor and blurb analyzer see clean story prose only.
    /// </summary>
    public static string CleanImportedManuscript(string text)
    {
        var normalized = NormalizeExtractedText(text);
        if (string.IsNullOrWhiteSpace(normalized)) return string.Empty;

        // Remove inline JSON provenance / metadata blobs and export hash blocks
        var paragraphs = normalized
            .Split(["\n\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0 && !IsBoilerplateOrMetadataParagraph(p))
            .ToList();

        if (paragraphs.Count == 0)
        {
            return normalized;
        }

        // If a clear Chapter 1 / Prologue appears near the top after machine-export metadata (never author Title/Copyright/Dedication), trim export boilerplate
        var searchLimit = Math.Min(paragraphs.Count, 12);
        for (var i = 1; i < searchLimit; i++)
        {
            if (ChapterStartLineRegex().IsMatch(paragraphs[i]))
            {
                var priorText = string.Join(" ", paragraphs.Take(i));
                var looksLikeAuthorFrontMatter =
                    priorText.Contains("Copyright", StringComparison.OrdinalIgnoreCase) ||
                    priorText.Contains("All rights reserved", StringComparison.OrdinalIgnoreCase) ||
                    priorText.Contains("Dedication", StringComparison.OrdinalIgnoreCase);

                var looksLikeExportBoilerplate =
                    !looksLikeAuthorFrontMatter && (
                        priorText.Contains("Doctrine Export", StringComparison.OrdinalIgnoreCase) ||
                        priorText.Contains("Bookshelf", StringComparison.OrdinalIgnoreCase) ||
                        priorText.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) ||
                        priorText.Contains("PROVENANCE", StringComparison.OrdinalIgnoreCase) ||
                        priorText.Contains("An original novel by", StringComparison.OrdinalIgnoreCase) ||
                        (priorText.Contains("Contents", StringComparison.OrdinalIgnoreCase) && priorText.Contains("UTC", StringComparison.OrdinalIgnoreCase)));

                if (looksLikeExportBoilerplate)
                {
                    paragraphs = paragraphs.Skip(i).ToList();
                    break;
                }
            }
        }

        return string.Join("\n\n", paragraphs).Trim();
    }

    private static bool IsBoilerplateOrMetadataParagraph(string p)
    {
        if (IsPageNumberOrFooterLine(p)) return true;
        if (p.Contains("PROVENANCE", StringComparison.OrdinalIgnoreCase) && p.Contains('{')) return true;
        if (p.Contains("ANCHOR", StringComparison.Ordinal) && p.Contains("SOURCE", StringComparison.Ordinal)) return true;
        if (p.Contains("EXPORT TEXT SHA-256", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Contains("CANON TIER", StringComparison.OrdinalIgnoreCase) && p.Contains("FORM", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Contains("The Sanctum - Doctrine Export", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.StartsWith('{') && p.EndsWith('}') && p.Contains("\":", StringComparison.Ordinal)) return true;
        if (HexHashRegex().IsMatch(p) && p.Length < 220) return true;
        return false;
    }

    private static string ReadDocxText(string docxPath)
    {
        using var archive = ZipFile.OpenRead(docxPath);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("Invalid .docx file: missing word/document.xml.");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var paragraphs = new List<string>();

        foreach (var para in doc.Descendants(W + "p"))
        {
            var sb = new StringBuilder();
            foreach (var node in para.Descendants())
            {
                if (node.Name == W + "t")
                {
                    sb.Append(node.Value);
                }
                else if (node.Name == W + "tab")
                {
                    sb.Append('\t');
                }
                else if (node.Name == W + "br")
                {
                    sb.Append('\n');
                }
            }

            paragraphs.Add(sb.ToString());
        }

        return string.Join("\n\n", paragraphs);
    }

    private static string ReadEpubText(string epubPath)
    {
        using var archive = ZipFile.OpenRead(epubPath);
        var htmlEntries = archive.Entries
            .Where(e =>
                e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var chapters = new List<string>();
        foreach (var entry in htmlEntries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var extracted = ReadHtmlText(reader.ReadToEnd());
            if (!string.IsNullOrWhiteSpace(extracted))
            {
                chapters.Add(extracted);
            }
        }

        return string.Join("\n\n", chapters);
    }

    private static string ReadOdtText(string odtPath)
    {
        using var archive = ZipFile.OpenRead(odtPath);
        var entry = archive.GetEntry("content.xml")
            ?? throw new InvalidDataException("Invalid .odt file: missing content.xml.");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var paragraphs = doc.Descendants()
            .Where(el => el.Name == OdtText + "p" || el.Name == OdtText + "h")
            .Select(el => el.Value.Trim())
            .Where(s => s.Length > 0);

        return string.Join("\n\n", paragraphs);
    }

    private static string ReadRtfText(string rtfPath)
    {
        var raw = File.ReadAllText(rtfPath, Encoding.UTF8);
        // Strip header groups like fonttbl/colortbl/stylesheet, convert \par to paragraph breaks, and strip control words.
        var stripped = RtfSkipGroupsRegex().Replace(raw, string.Empty);
        stripped = RtfParRegex().Replace(stripped, "\n\n");
        stripped = RtfHexRegex().Replace(stripped, m =>
        {
            var code = Convert.ToInt32(m.Groups[1].Value, 16);
            return ((char)code).ToString();
        });
        stripped = RtfControlWordRegex().Replace(stripped, string.Empty);
        stripped = stripped.Replace("{", string.Empty).Replace("}", string.Empty);
        return stripped;
    }

    private static string ReadHtmlText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var noScripts = HtmlScriptStyleRegex().Replace(html, string.Empty);
        var withBreaks = HtmlBlockBreakRegex().Replace(noScripts, "\n\n");
        var plain = HtmlTagRegex().Replace(withBreaks, string.Empty);
        return WebUtility.HtmlDecode(plain);
    }

    private static string NormalizeExtractedText(string text)
    {
        var normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
        normalized = MultiBlankLinesRegex().Replace(normalized, "\n\n");
        return normalized.Trim();
    }

    private static void WriteDocxText(string docxPath, string normalizedContent)
    {
        var tmpPath = docxPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var fs = File.Create(tmpPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(archive, "[Content_Types].xml",
"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
</Types>
""");

                WriteZipEntry(archive, "_rels/.rels",
"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
</Relationships>
""");

                var paragraphs = normalizedContent
                    .Split(["\n\n"], StringSplitOptions.None)
                    .Select(BuildParagraphElement);

                var documentXml = new XDocument(
                    new XDeclaration("1.0", "UTF-8", "yes"),
                    new XElement(W + "document",
                        new XAttribute(XNamespace.Xmlns + "w", W.NamespaceName),
                        new XElement(W + "body", paragraphs)));

                var entry = archive.CreateEntry("word/document.xml", CompressionLevel.Optimal);
                using var entryStream = entry.Open();
                documentXml.Save(entryStream);
            }

            File.Move(tmpPath, docxPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static XElement BuildParagraphElement(string paragraphText)
    {
        var p = new XElement(W + "p");
        var lines = paragraphText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var r = new XElement(W + "r",
                new XElement(W + "t",
                    new XAttribute(XNamespace.Xml + "space", "preserve"),
                    lines[i]));
            p.Add(r);
            if (i < lines.Length - 1)
            {
                p.Add(new XElement(W + "r", new XElement(W + "br")));
            }
        }
        return p;
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    [GeneratedRegex(@"\{\\(?:fonttbl|colortbl|stylesheet|info|pict|header|footer)[^{}]*\}", RegexOptions.IgnoreCase)]
    private static partial Regex RtfSkipGroupsRegex();

    [GeneratedRegex(@"\\par\b\s*", RegexOptions.IgnoreCase)]
    private static partial Regex RtfParRegex();

    [GeneratedRegex(@"\\'([0-9a-fA-F]{2})")]
    private static partial Regex RtfHexRegex();

    [GeneratedRegex(@"\\[a-zA-Z]+-?\d*\s?")]
    private static partial Regex RtfControlWordRegex();

    [GeneratedRegex(@"<(script|style)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlScriptStyleRegex();

    [GeneratedRegex(@"</?(?:p|div|br|h[1-6]|li|section|article)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiBlankLinesRegex();

    [GeneratedRegex(@"\b(?:page\s*)?\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex PageNumberTokenRegex();

    [GeneratedRegex(@"^(?:page\s*\d+(?:\s*of\s*\d+)?|\d{1,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PurePageLineRegex();

    [GeneratedRegex(@"^(?:chapter\s+(?:\d+|[a-z]+)|prologue|epilogue|part\s+(?:\d+|[a-z]+))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterStartLineRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{32,64}\b")]
    private static partial Regex HexHashRegex();
}
