using System.IO.Compression;
using System.Net;
using System.Text;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record EpubExportResult(
    bool Ok,
    string OutputPath,
    int ChapterCount,
    long SizeBytes,
    string Theme,
    string Message,
    string Error);

/// <summary>
/// Zero-dependency native C# EPUB 3 exporter inspired by Amazon Kindle Create themes
/// (Classic Novel, Modern Clean, Cozy Serif) with interactive Table of Contents (nav.xhtml),
/// proper chapter splitting, and KDP-compliant reflowable XHTML structure.
/// </summary>
public static class EpubExporterService
{
    public static EpubExportResult Export(
        BookProject project,
        string manuscriptContent,
        string outputPath,
        string typographyTheme = "classic",
        string? contentHtml = null)
    {
        if (string.IsNullOrWhiteSpace(manuscriptContent) && string.IsNullOrWhiteSpace(contentHtml))
        {
            return new EpubExportResult(false, string.Empty, 0, 0, typographyTheme, string.Empty,
                "Manuscript text is empty — load or write your book first.");
        }

        try
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var title = string.IsNullOrWhiteSpace(project.Metadata.Title) ? "Untitled Book" : project.Metadata.Title.Trim();
            var author = $"{project.Metadata.AuthorFirstName} {project.Metadata.AuthorLastName}".Trim();
            if (string.IsNullOrWhiteSpace(author)) author = "Author";
            var language = string.Equals(project.Metadata.Language, "English", StringComparison.OrdinalIgnoreCase) ? "en" : "en";
            var bookUuid = $"urn:uuid:{project.ProjectId}";

            var chapters = !string.IsNullOrWhiteSpace(contentHtml)
                ? SplitRichHtmlIntoChapters(contentHtml!, title)
                : SplitIntoChapters(manuscriptContent, title).Select(c => (Heading: c.Heading, BodyXhtml: BuildPlainBodyXhtml(c.Body))).ToList();
            var css = BuildThemeCss(typographyTheme);

            if (File.Exists(outputPath)) File.Delete(outputPath);

            using (var archive = ZipFile.Open(outputPath, ZipArchiveMode.Create))
            {
                // 1. mimetype MUST be the first entry and stored uncompressed per EPUB 3 spec
                var mimeEntry = archive.CreateEntry("mimetype", CompressionLevel.NoCompression);
                using (var sw = new StreamWriter(mimeEntry.Open(), new UTF8Encoding(false)))
                    sw.Write("application/epub+zip");

                // 2. META-INF/container.xml
                WriteUtf8Entry(archive, "META-INF/container.xml", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                      <rootfiles>
                        <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
                      </rootfiles>
                    </container>
                    """);

                // 3. OEBPS/style.css
                WriteUtf8Entry(archive, "OEBPS/style.css", css);

                // 4. Chapter XHTML files
                var manifestItems = new StringBuilder();
                var spineItems = new StringBuilder();
                var navItems = new StringBuilder();

                for (var i = 0; i < chapters.Count; i++)
                {
                    var ch = chapters[i];
                    var fileName = $"chapter-{i + 1:D3}.xhtml";
                    var id = $"ch{i + 1:D3}";
                    WriteUtf8Entry(archive, $"OEBPS/{fileName}", WrapChapterXhtmlDocument(ch.Heading, ch.BodyXhtml));
                    manifestItems.AppendLine($"""    <item id="{id}" href="{fileName}" media-type="application/xhtml+xml"/>""");
                    spineItems.AppendLine($"""    <itemref idref="{id}"/>""");
                    navItems.AppendLine($"""      <li><a href="{fileName}">{WebUtility.HtmlEncode(ch.Heading)}</a></li>""");
                }

                // 5. OEBPS/nav.xhtml (EPUB 3 interactive Kindle Table of Contents)
                var navXhtml = $$"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <!DOCTYPE html>
                    <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" xml:lang="{{language}}">
                    <head>
                      <title>Table of Contents</title>
                      <link rel="stylesheet" type="text/css" href="style.css"/>
                    </head>
                    <body>
                      <nav epub:type="toc" id="toc">
                        <h1>Table of Contents</h1>
                        <ol>
                    {{navItems}}    </ol>
                      </nav>
                    </body>
                    </html>
                    """;
                WriteUtf8Entry(archive, "OEBPS/nav.xhtml", navXhtml);

                // 6. OEBPS/content.opf
                var modifiedUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                var opf = $$"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid">
                      <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                        <dc:identifier id="bookid">{{WebUtility.HtmlEncode(bookUuid)}}</dc:identifier>
                        <dc:title>{{WebUtility.HtmlEncode(title)}}</dc:title>
                        <dc:creator>{{WebUtility.HtmlEncode(author)}}</dc:creator>
                        <dc:language>{{language}}</dc:language>
                        <meta property="dcterms:modified">{{modifiedUtc}}</meta>
                      </metadata>
                      <manifest>
                        <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                        <item id="css" href="style.css" media-type="text/css"/>
                    {{manifestItems}}  </manifest>
                      <spine>
                    {{spineItems}}  </spine>
                    </package>
                    """;
                WriteUtf8Entry(archive, "OEBPS/content.opf", opf);
            }

            var info = new FileInfo(outputPath);
            return new EpubExportResult(
                true,
                outputPath,
                chapters.Count,
                info.Length,
                typographyTheme,
                $"Exported KDP-ready EPUB 3 ({chapters.Count} section(s), {Math.Max(1, info.Length / 1024)} KB, theme: {typographyTheme}) to {outputPath}",
                string.Empty);
        }
        catch (Exception ex)
        {
            return new EpubExportResult(false, outputPath, 0, 0, typographyTheme, string.Empty,
                $"Could not export EPUB: {ex.Message}");
        }
    }

    private static List<(string Heading, string Body)> SplitIntoChapters(string content, string fallbackTitle)
    {
        var analysis = ManuscriptAnalyzerService.Analyze(content, null);
        var result = new List<(string Heading, string Body)>();

        if (analysis.Sections.Count > 0)
        {
            foreach (var sec in analysis.Sections)
            {
                var start = Math.Clamp(sec.CharacterOffset, 0, content.Length);
                var end = Math.Clamp(sec.EndOffset, start, content.Length);
                var slice = content[start..end].Trim();
                // Strip duplicate leading heading line from body
                var nl = slice.IndexOf('\n');
                var body = nl > 0 && slice[..nl].Trim().Equals(sec.Heading.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? slice[(nl + 1)..].Trim()
                    : slice;
                result.Add((sec.Heading, body));
            }
        }
        else
        {
            result.Add((fallbackTitle, content.Trim()));
        }

        return result;
    }

    private static List<(string Heading, string BodyXhtml)> SplitRichHtmlIntoChapters(string contentHtml, string fallbackTitle)
    {
        var blocks = RichFormatConverter.ParseHtmlToBlocks(contentHtml);
        var result = new List<(string Heading, string BodyXhtml)>();
        var currentHeading = fallbackTitle;
        var currentBlocks = new List<RichBlock>();

        void Flush()
        {
            if (currentBlocks.Count > 0)
            {
                result.Add((currentHeading, RichFormatConverter.BlocksToHtml(currentBlocks)));
                currentBlocks.Clear();
            }
        }

        foreach (var b in blocks)
        {
            if (b.Kind == "page-break")
            {
                Flush();
                continue;
            }
            if (b.Kind == "h1")
            {
                Flush();
                var h = string.Concat(b.Runs.Select(r => r.Text)).Trim();
                currentHeading = string.IsNullOrWhiteSpace(h) ? $"Section {result.Count + 1}" : h;
                continue;
            }
            currentBlocks.Add(b);
        }

        Flush();
        if (result.Count == 0)
        {
            result.Add((fallbackTitle, RichFormatConverter.BlocksToHtml(blocks)));
        }
        return result;
    }

    private static string BuildPlainBodyXhtml(string body)
    {
        var paras = body.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var sb = new StringBuilder();
        var isFirst = true;
        foreach (var raw in paras)
        {
            var trimmed = raw.Trim();
            if (trimmed is "***" or "* * *" or "---")
            {
                sb.AppendLine("  <p class=\"scene-break\">* * *</p>");
                isFirst = true;
                continue;
            }
            var encoded = WebUtility.HtmlEncode(trimmed).Replace("\n", "<br/>");
            var cls = isFirst ? " class=\"first-para\"" : string.Empty;
            sb.AppendLine($"  <p{cls}>{encoded}</p>");
            isFirst = false;
        }
        return sb.ToString();
    }

    private static string WrapChapterXhtmlDocument(string heading, string bodyXhtml)
    {
        return $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE html>
            <html xmlns="http://www.w3.org/1999/xhtml" xml:lang="en">
            <head>
              <title>{{WebUtility.HtmlEncode(heading)}}</title>
              <link rel="stylesheet" type="text/css" href="style.css"/>
            </head>
            <body>
              <h1 class="chapter-title">{{WebUtility.HtmlEncode(heading)}}</h1>
            {{bodyXhtml}}
            </body>
            </html>
            """;
    }

    private static string BuildThemeCss(string theme) =>
        (theme ?? "classic").ToLowerInvariant() switch
        {
            "modern" => """
                body { font-family: sans-serif; line-height: 1.6; margin: 5%; }
                h1.chapter-title { font-size: 1.6em; font-weight: 700; margin: 2.2em 0 1.2em; text-align: left; letter-spacing: 0.02em; }
                p { margin: 0 0 0.85em; text-indent: 0; text-align: left; }
                p.scene-break { text-align: center; margin: 1.6em 0; letter-spacing: 0.35em; }
                """,
            "cozy" => """
                body { font-family: Georgia, serif; line-height: 1.65; margin: 6%; }
                h1.chapter-title { font-size: 1.55em; font-style: italic; font-weight: 400; margin: 2.4em 0 1.4em; text-align: center; }
                p { margin: 0; text-indent: 1.4em; text-align: justify; }
                p.first-para { text-indent: 0; }
                p.scene-break { text-align: center; text-indent: 0; margin: 1.5em 0; letter-spacing: 0.4em; }
                """,
            _ => """
                body { font-family: Georgia, "Times New Roman", serif; line-height: 1.55; margin: 5%; }
                h1.chapter-title { font-size: 1.5em; font-weight: 600; margin: 2.5em 0 1.5em; text-align: center; text-transform: uppercase; letter-spacing: 0.08em; }
                p { margin: 0; text-indent: 1.25em; text-align: justify; }
                p.first-para { text-indent: 0; }
                p.scene-break { text-align: center; text-indent: 0; margin: 1.5em 0; letter-spacing: 0.35em; }
                """
        };

    private static void WriteUtf8Entry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }
}
