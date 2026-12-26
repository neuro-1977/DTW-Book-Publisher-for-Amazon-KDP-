using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace DtwBookPublisher.Core.Services;

public sealed record ManuscriptDocument(
    string FilePath,
    string Format,
    string Content,
    int WordCount,
    bool ExistsOnDisk);

/// <summary>
/// Native C#/.NET manuscript reader and writer supporting Word (.docx via OpenXML ZIP)
/// and plain text (.txt / .md) without external dependencies.
/// Enforces public repo hygiene: refuses saving manuscripts inside any Git repository.
/// </summary>
public static class ManuscriptService
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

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
            ".docx" => ReadDocxText(fullPath),
            ".txt" or ".md" or ".rtf" => File.ReadAllText(fullPath, Encoding.UTF8),
            _ => throw new NotSupportedException($"In-app editing supports .docx, .txt, and .md files (selected: '{ext}').")
        };

        return new ManuscriptDocument(fullPath, ext.TrimStart('.'), text, CountWords(text), true);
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
}
