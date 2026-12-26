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
    bool ExistsOnDisk);

/// <summary>
/// Native C#/.NET multi-format manuscript reader and writer.
/// Reads: .pdf, .docx, .epub, .odt, .rtf, .html, .htm, .txt, .md.
/// Writes: KDP-ready Word .docx (or .txt/.md when editing plain text),
/// enforcing public repo hygiene (never writes inside a Git working tree).
/// </summary>
public static partial class ManuscriptService
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace OdtText = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";

    public static readonly string[] SupportedReadExtensions =
    [
        ".pdf", ".docx", ".epub", ".odt", ".rtf", ".txt", ".md", ".html", ".htm"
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
            return new ManuscriptDocument(fullPath, ext.TrimStart('.'), string.Empty, 0, false);
        }

        var text = ext switch
        {
            ".pdf" => ReadPdfText(fullPath),
            ".docx" => ReadDocxText(fullPath),
            ".epub" => ReadEpubText(fullPath),
            ".odt" => ReadOdtText(fullPath),
            ".rtf" => ReadRtfText(fullPath),
            ".html" or ".htm" => ReadHtmlText(File.ReadAllText(fullPath, Encoding.UTF8)),
            ".txt" or ".md" => File.ReadAllText(fullPath, Encoding.UTF8),
            _ => throw new NotSupportedException(
                $"Unsupported manuscript format '{ext}'. Supported formats: {string.Join(", ", SupportedReadExtensions)}.")
        };

        var normalized = NormalizeExtractedText(text);
        return new ManuscriptDocument(fullPath, ext.TrimStart('.'), normalized, CountWords(normalized), true);
    }

    public static ManuscriptDocument Save(string filePath, string content)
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

        var normalized = (content ?? string.Empty).Replace("\r\n", "\n");
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();

        if (ext == ".txt" || ext == ".md")
        {
            File.WriteAllText(fullPath, normalized.Replace("\n", Environment.NewLine), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        else
        {
            // Convert read-only/source formats (.pdf, .epub, .odt, .rtf, .html) to a KDP-ready .docx without overwriting the original source.
            if (ext != ".docx")
            {
                fullPath = Path.ChangeExtension(fullPath, ".docx");
                ext = ".docx";
            }

            WriteDocxText(fullPath, normalized);
        }

        return new ManuscriptDocument(fullPath, ext.TrimStart('.'), normalized, CountWords(normalized), true);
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
        var pages = new List<string>(document.NumberOfPages);
        foreach (var page in document.GetPages())
        {
            var pageText = page.Text;
            if (!string.IsNullOrWhiteSpace(pageText))
            {
                pages.Add(pageText.Trim());
            }
        }
        return string.Join("\n\n", pages);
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
}
