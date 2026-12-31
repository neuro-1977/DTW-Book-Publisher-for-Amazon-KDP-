using System.Globalization;
using System.Text;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record PrintPdfExportResult(
    bool Ok,
    string OutputPath,
    int PageCount,
    string TrimSize,
    double InsideGutterInches,
    long SizeBytes,
    string Message,
    string Error);

/// <summary>
/// Zero-dependency native C# KDP Print-Ready Paperback PDF 1.4 exporter.
/// Uses exact KdpPrintMathService trim dimensions (6x9, 5.5x8.5, 5x8 in) and dynamic
/// alternating inside gutter margins, standard PDF Type1 Times-Roman/Bold/Italic fonts,
/// chapter page breaks, alignment, blockquotes, scene breaks, and centered footers.
/// </summary>
public static class PrintPdfExporterService
{
    public static PrintPdfExportResult Export(
        BookProject project,
        string contentHtmlOrPlain,
        string outputPath)
    {
        if (string.IsNullOrWhiteSpace(contentHtmlOrPlain))
        {
            return new PrintPdfExportResult(false, string.Empty, 0, string.Empty, 0, 0, string.Empty,
                "Manuscript is empty — load or write your book before exporting Print PDF.");
        }

        try
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var blocks = contentHtmlOrPlain.Contains('<') && contentHtmlOrPlain.Contains('>')
                ? RichFormatConverter.ParseHtmlToBlocks(contentHtmlOrPlain)
                : RichFormatConverter.ParsePlainTextToBlocks(contentHtmlOrPlain);

            var plain = RichFormatConverter.BlocksToPlainText(blocks);
            var wordCount = ManuscriptService.CountWords(plain);
            var geom = KdpPrintMathService.CalculateGeometry(project, wordCount);

            var pageW = geom.TrimWidthInches * 72.0;
            var pageH = geom.TrimHeightInches * 72.0;
            var insideMargin = Math.Max(0.5, geom.InsideGutterMarginInches) * 72.0;
            var outsideMargin = 0.55 * 72.0;
            var topMargin = 0.72 * 72.0;
            var bottomMargin = 0.72 * 72.0;
            var textWidth = pageW - insideMargin - outsideMargin;

            // Lay out blocks into PDF pages
            var pages = new List<StringBuilder>();
            StringBuilder? curPage = null;
            var cursorY = 0.0;
            var pageNum = 0;

            void StartNewPage()
            {
                curPage = new StringBuilder();
                pages.Add(curPage);
                pageNum++;
                cursorY = pageH - topMargin;
            }

            double GetLeftX() => (pageNum % 2 == 1) ? insideMargin : outsideMargin;

            StartNewPage();

            var olNum = 1;
            foreach (var block in blocks)
            {
                if (block.Kind == "page-break")
                {
                    olNum = 1;
                    StartNewPage();
                    continue;
                }

                if (block.Kind == "h1" && cursorY < pageH - topMargin - 40)
                {
                    // Classic book design: start major chapters on a fresh page
                    StartNewPage();
                }

                var isHeading = block.Kind is "h1" or "h2" or "h3";
                var fontSize = block.Kind switch
                {
                    "h1" => 18.0,
                    "h2" => 14.0,
                    "h3" => 12.5,
                    _ => 11.0
                };
                var leading = fontSize * 1.42;
                var extraIndent = block.Kind is "blockquote" or "li" or "oli" ? 24.0 : 0.0;
                var maxLineWidth = Math.Max(72.0, textWidth - extraIndent * (block.Kind == "blockquote" ? 2.0 : 1.0));

                if (block.Kind == "h1") cursorY -= 36.0;
                else if (isHeading) cursorY -= 12.0;

                var text = block.Kind == "scene-break"
                    ? "* * *"
                    : string.Concat(block.Runs.Select(r => r.Text)).Replace("\n", " ").Trim();
                if (text.Length == 0) continue;

                if (block.Kind == "li") text = "- " + text;
                else if (block.Kind == "oli") text = $"{olNum++}. " + text;
                else olNum = 1;

                var anyBold = isHeading || block.Runs.Any(r => r.Bold);
                var anyItalic = block.Kind == "blockquote" || (!isHeading && block.Runs.All(r => r.Italic));
                var pdfFont = (anyBold, anyItalic) switch
                {
                    (true, true) => "/F4",
                    (true, false) => "/F2",
                    (false, true) => "/F3",
                    _ => "/F1"
                };

                var wrappedLines = WrapTextToWidth(text, fontSize, maxLineWidth);
                for (var li = 0; li < wrappedLines.Count; li++)
                {
                    if (cursorY - leading < bottomMargin + 16.0)
                    {
                        StartNewPage();
                    }

                    var line = wrappedLines[li];
                    var lineWidth = EstimateStringWidthPt(line, fontSize);
                    var leftBase = GetLeftX() + extraIndent;
                    var x = block.Align switch
                    {
                        "center" => leftBase + Math.Max(0, (maxLineWidth - lineWidth) / 2.0),
                        "right" => leftBase + Math.Max(0, maxLineWidth - lineWidth),
                        _ => leftBase + (!isHeading && block.Kind == "p" && li == 0 ? 14.0 : 0.0)
                    };

                    curPage!.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "BT {0} {1:F2} Tf 1 0 0 1 {2:F2} {3:F2} Tm ({4}) Tj ET\n",
                        pdfFont, fontSize, x, cursorY, EscapePdfLiteral(line));
                    cursorY -= leading;
                }

                cursorY -= isHeading ? 12.0 : 5.0;
            }

            // Add subtle centered page numbers (skip page 1 title/opening page)
            for (var pIdx = 1; pIdx < pages.Count; pIdx++)
            {
                var numLabel = (pIdx + 1).ToString(CultureInfo.InvariantCulture);
                var numW = EstimateStringWidthPt(numLabel, 9.5);
                var cx = (pageW - numW) / 2.0;
                pages[pIdx].AppendFormat(
                    CultureInfo.InvariantCulture,
                    "BT /F1 9.50 Tf 1 0 0 1 {0:F2} {1:F2} Tm ({2}) Tj ET\n",
                    cx, bottomMargin * 0.52, numLabel);
            }

            WritePdfFile(outputPath, pageW, pageH, pages);

            var fi = new FileInfo(outputPath);
            return new PrintPdfExportResult(
                true,
                outputPath,
                pages.Count,
                geom.TrimSize,
                geom.InsideGutterMarginInches,
                fi.Length,
                $"Exported KDP Print-Ready PDF ({pages.Count} pages, {geom.TrimSize}, inside gutter {geom.InsideGutterMarginInches:F3}\", {Math.Max(1, fi.Length / 1024)} KB) to {outputPath}",
                string.Empty);
        }
        catch (Exception ex)
        {
            return new PrintPdfExportResult(false, outputPath, 0, string.Empty, 0, 0, string.Empty,
                $"Could not export Print PDF: {ex.Message}");
        }
    }

    private static List<string> WrapTextToWidth(string text, double fontSize, double maxWidthPt)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        var current = new StringBuilder();

        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (current.Length > 0 && EstimateStringWidthPt(candidate, fontSize) > maxWidthPt)
            {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(word);
            }
            else
            {
                if (current.Length > 0) current.Append(' ');
                current.Append(word);
            }
        }

        if (current.Length > 0) lines.Add(current.ToString());
        return lines;
    }

    private static double EstimateStringWidthPt(string s, double fontSize)
    {
        var units = 0.0;
        foreach (var ch in s)
        {
            units += ch switch
            {
                'i' or 'l' or 'I' or '.' or ',' or '\'' or '!' or ':' or ';' => 0.28,
                'f' or 't' or 'r' or 'j' or ' ' => 0.34,
                'm' or 'w' or 'M' or 'W' or '—' => 0.78,
                >= 'A' and <= 'Z' => 0.64,
                _ => 0.48
            };
        }
        return units * fontSize;
    }

    private static string EscapePdfLiteral(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var ch in s)
        {
            var mapped = ch switch
            {
                '“' or '”' => '"',
                '‘' or '’' => '\'',
                '—' => '-',
                '–' => '-',
                '…' => '.',
                _ => ch <= 126 && ch >= 32 ? ch : ' '
            };
            if (mapped is '\\' or '(' or ')') sb.Append('\\');
            sb.Append(mapped);
        }
        return sb.ToString();
    }

    private static void WritePdfFile(string outputPath, double pageW, double pageH, List<StringBuilder> pages)
    {
        var tmpPath = outputPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var bw = new BinaryWriter(fs, Encoding.ASCII);
            var offsets = new List<long> { 0 }; // object 0 free entry

            void WriteAscii(string s) => bw.Write(Encoding.ASCII.GetBytes(s));
            int StartObj(int id)
            {
                offsets.Add(fs.Position);
                WriteAscii($"{id} 0 obj\n");
                return id;
            }
            void EndObj() => WriteAscii("endobj\n");

            WriteAscii("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

            // Objects:
            // 1: Catalog, 2: Pages, 3: F1 Times-Roman, 4: F2 Times-Bold, 5: F3 Times-Italic, 6: F4 Times-BoldItalic
            // 7..(7+2*N-1): alternating Page object & Content stream object
            var pageObjIds = new List<int>();
            for (var i = 0; i < pages.Count; i++) pageObjIds.Add(7 + i * 2);

            StartObj(1);
            WriteAscii("<< /Type /Catalog /Pages 2 0 R >>\n");
            EndObj();

            StartObj(2);
            WriteAscii($"<< /Type /Pages /Kids [{string.Join(" ", pageObjIds.Select(id => $"{id} 0 R"))}] /Count {pages.Count} >>\n");
            EndObj();

            StartObj(3); WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Times-Roman >>\n"); EndObj();
            StartObj(4); WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Times-Bold >>\n"); EndObj();
            StartObj(5); WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Times-Italic >>\n"); EndObj();
            StartObj(6); WriteAscii("<< /Type /Font /Subtype /Type1 /BaseFont /Times-BoldItalic >>\n"); EndObj();

            for (var i = 0; i < pages.Count; i++)
            {
                var pObj = 7 + i * 2;
                var cObj = pObj + 1;
                var streamBytes = Encoding.ASCII.GetBytes(pages[i].ToString());

                StartObj(pObj);
                WriteAscii(string.Format(
                    CultureInfo.InvariantCulture,
                    "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {0:F2} {1:F2}] /Resources << /Font << /F1 3 0 R /F2 4 0 R /F3 5 0 R /F4 6 0 R >> >> /Contents {2} 0 R >>\n",
                    pageW, pageH, cObj));
                EndObj();

                StartObj(cObj);
                WriteAscii($"<< /Length {streamBytes.Length} >>\nstream\n");
                bw.Write(streamBytes);
                WriteAscii("endstream\n");
                EndObj();
            }

            var xrefPos = fs.Position;
            WriteAscii($"xref\n0 {offsets.Count}\n");
            WriteAscii("0000000000 65535 f \n");
            for (var i = 1; i < offsets.Count; i++)
            {
                WriteAscii($"{offsets[i]:D10} 00000 n \n");
            }
            WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
            bw.Flush();
            fs.Close();

            File.Move(tmpPath, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath)) { try { File.Delete(tmpPath); } catch { } }
        }
    }
}
