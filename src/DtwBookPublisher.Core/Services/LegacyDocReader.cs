using System.Buffers.Binary;
using System.Text;

namespace DtwBookPublisher.Core.Services;

public sealed record LegacyDocReadResult(
    string PlainText,
    string RichHtml,
    string DocTitle,
    string DocAuthor,
    string DocSubject,
    string DetectedVariant);

/// <summary>
/// Zero-dependency native C# reader for legacy Microsoft Word .doc manuscripts.
/// Handles:
///  1. True OLE2 Compound File Binary Format (CFBF) Word 97-2003 (.doc) via FIB + Clx/PlcPcd Piece Table
///     plus OLE \x05SummaryInformation metadata (Title, Author, Subject).
///  2. Legacy Word 6.0/95 OLE2 .doc via fcMin..fcMac fallback.
///  3. Disguised .doc files actually saved as RTF, OpenXML DOCX (ZIP), HTML/WordML, or plain text.
/// Zero external Office, LibreOffice, Pandoc, or Python dependencies.
/// </summary>
public static class LegacyDocReader
{
    private static readonly byte[] Ole2Magic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static LegacyDocReadResult Read(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (bytes.Length == 0)
        {
            return new LegacyDocReadResult(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "empty");
        }

        // 1. Disguised ZIP/DOCX saved with .doc extension
        if (bytes.Length >= 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K' && bytes[2] == 0x03 && bytes[3] == 0x04)
        {
            var blocks = RichFormatConverter.ReadDocxToBlocks(filePath);
            var html = RichFormatConverter.BlocksToHtml(blocks);
            var plain = RichFormatConverter.BlocksToPlainText(blocks);
            return new LegacyDocReadResult(plain, html, string.Empty, string.Empty, string.Empty, "docx-as-doc");
        }

        // 2. Disguised RTF saved with .doc extension (very common in legacy manuscripts)
        var headAscii = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 256)).TrimStart();
        if (headAscii.StartsWith(@"{\rtf", StringComparison.OrdinalIgnoreCase))
        {
            var blocks = RichFormatConverter.ParseRtfToBlocks(Encoding.Latin1.GetString(bytes));
            var html = RichFormatConverter.BlocksToHtml(blocks);
            var plain = RichFormatConverter.BlocksToPlainText(blocks);
            return new LegacyDocReadResult(plain, html, string.Empty, string.Empty, string.Empty, "rtf-as-doc");
        }

        // 3. Disguised HTML / WordML / MHTML saved with .doc extension
        if (headAscii.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            headAscii.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
            headAscii.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
            headAscii.StartsWith("MIME-Version:", StringComparison.OrdinalIgnoreCase))
        {
            var raw = Encoding.UTF8.GetString(bytes);
            var blocks = RichFormatConverter.ParseHtmlToBlocks(raw);
            var html = RichFormatConverter.BlocksToHtml(blocks);
            var plain = RichFormatConverter.BlocksToPlainText(blocks);
            return new LegacyDocReadResult(plain, html, string.Empty, string.Empty, string.Empty, "html-as-doc");
        }

        // 4. True OLE2 Compound File Binary Format (Microsoft Word 97-2003 / Word 95 .doc)
        if (bytes.Length >= 512 && StartsWithMagic(bytes, Ole2Magic))
        {
            return ReadOle2WordDoc(bytes);
        }

        // 5. Fallback plain text file with .doc extension
        var fallbackText = DecodeBestPlainText(bytes);
        return new LegacyDocReadResult(
            fallbackText,
            RichFormatConverter.PlainTextToRichHtml(fallbackText),
            string.Empty,
            string.Empty,
            string.Empty,
            "text-as-doc");
    }

    private static LegacyDocReadResult ReadOle2WordDoc(byte[] fileBytes)
    {
        var ole = OleCompoundFile.Parse(fileBytes);
        var wordStream = ole.TryReadStream("WordDocument");
        if (wordStream is null || wordStream.Length < 64)
        {
            throw new InvalidDataException("This .doc file is an OLE compound file but does not contain a readable WordDocument stream.");
        }

        // Extract optional OLE SummaryInformation metadata (Title, Author, Subject)
        var (docTitle, docAuthor, docSubject) = ReadSummaryInformation(ole.TryReadStream("\x05SummaryInformation"));

        var wIdent = BinaryPrimitives.ReadUInt16LittleEndian(wordStream.AsSpan(0, 2));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(wordStream.AsSpan(0x000A, 2));
        var isEncrypted = (flags & 0x0100) != 0;
        if (isEncrypted)
        {
            throw new InvalidDataException("This .doc manuscript is password-protected/encrypted. Open it once in Word or LibreOffice and remove the password (or save as .docx), then attach it again.");
        }

        var use1Table = (flags & 0x0200) != 0;
        string rawExtracted = string.Empty;
        string variant = "word97-ole2";

        // Attempt 1: Official Word 97-2003 Piece Table (FIB -> 1Table/0Table -> Clx -> PlcPcd)
        if (wordStream.Length >= 0x01AA)
        {
            var ccpText = BinaryPrimitives.ReadInt32LittleEndian(wordStream.AsSpan(0x004C, 4));
            var fcClx = BinaryPrimitives.ReadUInt32LittleEndian(wordStream.AsSpan(0x01A2, 4));
            var lcbClx = BinaryPrimitives.ReadUInt32LittleEndian(wordStream.AsSpan(0x01A6, 4));
            var tableStream = ole.TryReadStream(use1Table ? "1Table" : "0Table")
                ?? ole.TryReadStream(use1Table ? "0Table" : "1Table");

            if (tableStream is not null && lcbClx > 0 && fcClx < (uint)tableStream.Length)
            {
                var safeLen = (int)Math.Min(lcbClx, (uint)tableStream.Length - fcClx);
                rawExtracted = ExtractTextFromClx(wordStream, tableStream.AsSpan((int)fcClx, safeLen), ccpText);
            }
        }

        // Attempt 2: Word 6.0 / Word 95 non-complex fcMin..fcMac range
        if (string.IsNullOrWhiteSpace(rawExtracted) && wordStream.Length >= 0x0020)
        {
            var fcMin = BinaryPrimitives.ReadUInt32LittleEndian(wordStream.AsSpan(0x0018, 4));
            var fcMac = BinaryPrimitives.ReadUInt32LittleEndian(wordStream.AsSpan(0x001C, 4));
            if (fcMac > fcMin && fcMac <= (uint)wordStream.Length && (fcMac - fcMin) < 30_000_000)
            {
                variant = wIdent == 0xA5DC ? "word95-ole2" : "word-fcmin-ole2";
                rawExtracted = DecodeWin1252Slice(wordStream.AsSpan((int)fcMin, (int)(fcMac - fcMin)));
            }
        }

        // Attempt 3: Last-resort readable prose recovery from WordDocument stream
        if (string.IsNullOrWhiteSpace(rawExtracted))
        {
            variant = "word-heuristic-ole2";
            rawExtracted = ExtractHeuristicProse(wordStream);
        }

        var normalized = NormalizeWordStreamText(rawExtracted);
        var richHtml = RichFormatConverter.PlainTextToRichHtml(normalized);
        return new LegacyDocReadResult(normalized, richHtml, docTitle, docAuthor, docSubject, variant);
    }

    private static string ExtractTextFromClx(byte[] wordStream, ReadOnlySpan<byte> clx, int ccpText)
    {
        var pos = 0;
        // Skip optional Clx Grpprl records (clxt == 0x01)
        while (pos < clx.Length && clx[pos] == 0x01)
        {
            if (pos + 3 > clx.Length) return string.Empty;
            var cbGrpprl = BinaryPrimitives.ReadUInt16LittleEndian(clx.Slice(pos + 1, 2));
            pos += 3 + cbGrpprl;
        }

        if (pos + 5 > clx.Length || clx[pos] != 0x02)
        {
            return string.Empty;
        }

        var lcbPcdt = BinaryPrimitives.ReadInt32LittleEndian(clx.Slice(pos + 1, 4));
        pos += 5;
        if (lcbPcdt < 16 || pos + lcbPcdt > clx.Length)
        {
            lcbPcdt = Math.Min(lcbPcdt, clx.Length - pos);
        }
        if (lcbPcdt < 16) return string.Empty;

        // PlcPcd layout: (n + 1) uint32 CPs followed by n 8-byte PCD entries => 4*(n+1) + 8*n = 12*n + 4
        var pieceCount = (lcbPcdt - 4) / 12;
        if (pieceCount <= 0) return string.Empty;

        var pcdTableStart = pos + (pieceCount + 1) * 4;
        var sb = new StringBuilder(Math.Min(Math.Max(ccpText, 1024), 4_000_000));
        var maxChars = ccpText > 0 ? ccpText : int.MaxValue;
        var emitted = 0;

        for (var i = 0; i < pieceCount && emitted < maxChars; i++)
        {
            var cpStart = BinaryPrimitives.ReadUInt32LittleEndian(clx.Slice(pos + i * 4, 4));
            var cpEnd = BinaryPrimitives.ReadUInt32LittleEndian(clx.Slice(pos + (i + 1) * 4, 4));
            if (cpEnd <= cpStart) continue;

            var pieceChars = (int)Math.Min(cpEnd - cpStart, (uint)(maxChars - emitted));
            var pcdOffset = pcdTableStart + i * 8;
            if (pcdOffset + 6 > clx.Length) break;

            var fcCompressed = BinaryPrimitives.ReadUInt32LittleEndian(clx.Slice(pcdOffset + 2, 4));
            var isCompressedAnsi = (fcCompressed & 0x4000_0000u) != 0;
            var rawFc = fcCompressed & 0x3FFF_FFFFu;

            if (isCompressedAnsi)
            {
                var byteOffset = (int)(rawFc / 2);
                if (byteOffset < 0 || byteOffset >= wordStream.Length) continue;
                var avail = Math.Min(pieceChars, wordStream.Length - byteOffset);
                sb.Append(DecodeWin1252Slice(wordStream.AsSpan(byteOffset, avail)));
                emitted += avail;
            }
            else
            {
                var byteOffset = (int)rawFc;
                if (byteOffset < 0 || byteOffset + 2 > wordStream.Length) continue;
                var availBytes = Math.Min(pieceChars * 2, wordStream.Length - byteOffset);
                availBytes -= availBytes % 2;
                if (availBytes > 0)
                {
                    sb.Append(Encoding.Unicode.GetString(wordStream, byteOffset, availBytes));
                    emitted += availBytes / 2;
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Cleans MS-DOC special control characters and Word field codes (\x13 instruction \x14 display \x15).
    /// Keeps visible text inside fields while discarding invisible TOC/PAGE/HYPERLINK instructions.
    /// </summary>
    internal static string NormalizeWordStreamText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var sb = new StringBuilder(raw.Length);
        var fieldDepth = 0;
        var inFieldResult = new Stack<bool>();

        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '\x13') // Field begin (invisible instruction starts)
            {
                fieldDepth++;
                inFieldResult.Push(false);
                continue;
            }
            if (ch == '\x14') // Field separator (visible display text starts)
            {
                if (inFieldResult.Count > 0)
                {
                    inFieldResult.Pop();
                    inFieldResult.Push(true);
                }
                continue;
            }
            if (ch == '\x15') // Field end
            {
                if (fieldDepth > 0) fieldDepth--;
                if (inFieldResult.Count > 0) inFieldResult.Pop();
                continue;
            }

            // Inside an active field's instruction portion? Skip it!
            if (fieldDepth > 0 && inFieldResult.Count > 0 && !inFieldResult.Peek())
            {
                continue;
            }

            switch (ch)
            {
                case '\r':
                    // Word paragraph mark
                    if (i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                    sb.Append("\n\n");
                    break;
                case '\x0B': // Soft line break (Shift+Enter)
                    sb.Append('\n');
                    break;
                case '\x0C': // Explicit page/section break
                    sb.Append("\n\n[PAGE BREAK]\n\n");
                    break;
                case '\x07': // Table cell / row delimiter
                    sb.Append('\n');
                    break;
                case '\x1E': // Non-breaking hyphen
                    sb.Append('-');
                    break;
                case '\x1F': // Optional hyphen
                case '\x01': // Inline object / graphic anchor
                case '\x02': // Footnote/endnote auto-number
                case '\x05': // Annotation mark
                case '\x08': // Drawn object anchor
                case '\0':
                    break;
                case '\u00A0': // Non-breaking space
                    sb.Append(' ');
                    break;
                default:
                    if (ch >= 0x20 || ch == '\t' || ch == '\n')
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }

        // Collapse excessive blank lines while preserving intentional paragraph spacing
        var lines = sb.ToString()
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.TrimEnd());

        var cleaned = new StringBuilder();
        var blankRun = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                blankRun++;
                if (blankRun <= 1 && cleaned.Length > 0)
                {
                    cleaned.Append('\n');
                }
            }
            else
            {
                blankRun = 0;
                cleaned.Append(line).Append('\n');
            }
        }

        return cleaned.ToString().Trim();
    }

    private static string DecodeWin1252Slice(ReadOnlySpan<byte> slice)
    {
        var sb = new StringBuilder(slice.Length);
        foreach (var b in slice)
        {
            sb.Append(b switch
            {
                0x80 => '€',
                0x82 => '‚',
                0x83 => 'ƒ',
                0x84 => '„',
                0x85 => '…',
                0x86 => '†',
                0x87 => '‡',
                0x88 => 'ˆ',
                0x89 => '‰',
                0x8B => '‹',
                0x8C => 'Œ',
                0x91 => '‘',
                0x92 => '’',
                0x93 => '“',
                0x94 => '”',
                0x95 => '•',
                0x96 => '–',
                0x97 => '—',
                0x98 => '˜',
                0x99 => '™',
                0x9B => '›',
                0x9C => 'œ',
                0x9F => 'Ÿ',
                _ => (char)b
            });
        }
        return sb.ToString();
    }

    private static string ExtractHeuristicProse(byte[] wordStream)
    {
        var best = new StringBuilder();
        var run = new StringBuilder();
        foreach (var b in wordStream)
        {
            if ((b >= 0x20 && b <= 0x7E) || b == 0x0D || b == 0x0A || b == 0x09 || b is 0x91 or 0x92 or 0x93 or 0x94 or 0x96 or 0x97)
            {
                run.Append(DecodeWin1252Slice([b]));
            }
            else
            {
                if (run.Length >= 40)
                {
                    var candidate = run.ToString().Trim();
                    if (candidate.Count(char.IsLetter) > candidate.Length * 0.55)
                    {
                        best.AppendLine(candidate).AppendLine();
                    }
                }
                run.Clear();
            }
        }
        if (run.Length >= 40) best.AppendLine(run.ToString().Trim());
        return best.ToString();
    }

    private static string DecodeBestPlainText(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool StartsWithMagic(byte[] data, byte[] magic)
    {
        if (data.Length < magic.Length) return false;
        for (var i = 0; i < magic.Length; i++)
            if (data[i] != magic[i]) return false;
        return true;
    }

    /// <summary>
    /// Parses OLE \x05SummaryInformation property set to pull document Title (PID 2), Subject (PID 3), and Author (PID 4).
    /// </summary>
    private static (string Title, string Author, string Subject) ReadSummaryInformation(byte[]? stream)
    {
        var title = string.Empty;
        var author = string.Empty;
        var subject = string.Empty;
        if (stream is null || stream.Length < 48) return (title, author, subject);

        try
        {
            var byteOrder = BinaryPrimitives.ReadUInt16LittleEndian(stream.AsSpan(0, 2));
            if (byteOrder != 0xFFFE) return (title, author, subject);
            var numSections = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(24, 4));
            if (numSections == 0) return (title, author, subject);

            var sectionOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(44, 4));
            if (sectionOffset <= 0 || sectionOffset + 8 > stream.Length) return (title, author, subject);

            var propCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(sectionOffset + 4, 4));
            var codePage = 1252;

            // First scan for PID 1 (CodePage)
            for (var i = 0; i < propCount && sectionOffset + 8 + (i + 1) * 8 <= stream.Length; i++)
            {
                var pid = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(sectionOffset + 8 + i * 8, 4));
                var relOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(sectionOffset + 12 + i * 8, 4));
                var valPos = sectionOffset + relOff;
                if (pid == 1 && valPos + 6 <= stream.Length)
                {
                    var vt = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(valPos, 4));
                    if (vt == 2) codePage = BinaryPrimitives.ReadUInt16LittleEndian(stream.AsSpan(valPos + 4, 2));
                }
            }

            for (var i = 0; i < propCount && sectionOffset + 8 + (i + 1) * 8 <= stream.Length; i++)
            {
                var pid = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(sectionOffset + 8 + i * 8, 4));
                if (pid is not (2 or 3 or 4)) continue;

                var relOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(sectionOffset + 12 + i * 8, 4));
                var valPos = sectionOffset + relOff;
                if (valPos + 8 > stream.Length) continue;

                var vt = BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(valPos, 4));
                var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan(valPos + 4, 4));
                if (len <= 0 || len > 4096) continue;

                string extracted = string.Empty;
                if (vt == 30 && valPos + 8 + len <= stream.Length) // VT_LPSTR
                {
                    extracted = codePage == 65001
                        ? Encoding.UTF8.GetString(stream, valPos + 8, len).TrimEnd('\0').Trim()
                        : DecodeWin1252Slice(stream.AsSpan(valPos + 8, len)).TrimEnd('\0').Trim();
                }
                else if (vt == 31 && valPos + 8 + len * 2 <= stream.Length) // VT_LPWSTR
                {
                    extracted = Encoding.Unicode.GetString(stream, valPos + 8, len * 2).TrimEnd('\0').Trim();
                }

                if (pid == 2) title = extracted;
                else if (pid == 3) subject = extracted;
                else if (pid == 4) author = extracted;
            }
        }
        catch
        {
            // SummaryInformation metadata is optional; never block reading document prose.
        }

        return (title, author, subject);
    }

    // =========================================================================
    // Minimal Self-Contained OLE2 Compound File Binary Format (CFBF) Parser
    // =========================================================================
    private sealed class OleCompoundFile
    {
        private const uint EndOfChain = 0xFFFFFFFE;
        private const uint FreeSect = 0xFFFFFFFF;

        private readonly byte[] _data;
        private readonly int _sectorSize;
        private readonly int _miniSectorSize;
        private readonly uint _miniStreamCutoff;
        private readonly uint[] _fat;
        private readonly uint[] _miniFat;
        private readonly byte[] _miniStream;
        private readonly Dictionary<string, DirEntry> _entries;

        private sealed record DirEntry(string Name, byte EntryType, uint StartSector, long Size);

        private OleCompoundFile(
            byte[] data,
            int sectorSize,
            int miniSectorSize,
            uint miniStreamCutoff,
            uint[] fat,
            uint[] miniFat,
            byte[] miniStream,
            Dictionary<string, DirEntry> entries)
        {
            _data = data;
            _sectorSize = sectorSize;
            _miniSectorSize = miniSectorSize;
            _miniStreamCutoff = miniStreamCutoff;
            _fat = fat;
            _miniFat = miniFat;
            _miniStream = miniStream;
            _entries = entries;
        }

        public static OleCompoundFile Parse(byte[] data)
        {
            var sectorShift = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x1E, 2));
            var miniSectorShift = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x20, 2));
            var sectorSize = sectorShift is >= 7 and <= 15 ? 1 << sectorShift : 512;
            var miniSectorSize = miniSectorShift is >= 4 and <= 10 ? 1 << miniSectorShift : 64;

            var firstDirSector = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x30, 4));
            var miniStreamCutoff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x38, 4));
            if (miniStreamCutoff == 0) miniStreamCutoff = 4096;
            var firstMiniFatSector = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x3C, 4));
            var numMiniFatSectors = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x40, 4));
            var firstDifatSector = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x44, 4));
            var numDifatSectors = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x48, 4));

            // 1. Collect FAT sector IDs from inline 109 DIFAT slots + chained DIFAT sectors
            var fatSectors = new List<uint>(128);
            for (var i = 0; i < 109; i++)
            {
                var sid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x4C + i * 4, 4));
                if (sid != FreeSect && sid != EndOfChain) fatSectors.Add(sid);
            }

            var difatSid = firstDifatSector;
            var entriesPerDifat = (sectorSize / 4) - 1;
            for (var d = 0; d < numDifatSectors && difatSid != EndOfChain && difatSid != FreeSect; d++)
            {
                var offset = SectorOffset(difatSid, sectorSize);
                if (offset < 0 || offset + sectorSize > data.Length) break;
                for (var j = 0; j < entriesPerDifat; j++)
                {
                    var sid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + j * 4, 4));
                    if (sid != FreeSect && sid != EndOfChain) fatSectors.Add(sid);
                }
                difatSid = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + entriesPerDifat * 4, 4));
            }

            // 2. Assemble FAT table
            var intsPerSector = sectorSize / 4;
            var fat = new uint[fatSectors.Count * intsPerSector];
            for (var i = 0; i < fatSectors.Count; i++)
            {
                var offset = SectorOffset(fatSectors[i], sectorSize);
                if (offset < 0 || offset + sectorSize > data.Length) continue;
                for (var j = 0; j < intsPerSector; j++)
                {
                    fat[i * intsPerSector + j] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + j * 4, 4));
                }
            }

            // 3. Read Directory Stream
            var dirBytes = ReadFatChain(data, fat, firstDirSector, sectorSize, -1);
            var entries = new Dictionary<string, DirEntry>(StringComparer.OrdinalIgnoreCase);
            DirEntry? rootEntry = null;

            for (var off = 0; off + 128 <= dirBytes.Length; off += 128)
            {
                var entryType = dirBytes[off + 0x42];
                if (entryType == 0) continue;

                var nameByteLen = BinaryPrimitives.ReadUInt16LittleEndian(dirBytes.AsSpan(off + 0x40, 2));
                if (nameByteLen < 2 || nameByteLen > 64) continue;
                var name = Encoding.Unicode.GetString(dirBytes, off, nameByteLen - 2);
                var startSector = BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(off + 0x74, 4));
                long size = sectorSize >= 4096
                    ? BinaryPrimitives.ReadInt64LittleEndian(dirBytes.AsSpan(off + 0x78, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(dirBytes.AsSpan(off + 0x78, 4));

                var entry = new DirEntry(name, entryType, startSector, size);
                if (entryType == 5)
                {
                    rootEntry = entry;
                }
                else if (entryType == 2 && !entries.ContainsKey(name))
                {
                    entries[name] = entry;
                }
            }

            // 4. Read MiniFAT and MiniStream (if present)
            var miniFat = Array.Empty<uint>();
            if (numMiniFatSectors > 0 && firstMiniFatSector != EndOfChain && firstMiniFatSector != FreeSect)
            {
                var miniFatBytes = ReadFatChain(data, fat, firstMiniFatSector, sectorSize, (long)numMiniFatSectors * sectorSize);
                miniFat = new uint[miniFatBytes.Length / 4];
                for (var i = 0; i < miniFat.Length; i++)
                    miniFat[i] = BinaryPrimitives.ReadUInt32LittleEndian(miniFatBytes.AsSpan(i * 4, 4));
            }

            var miniStream = rootEntry is not null && rootEntry.Size > 0 && rootEntry.StartSector != EndOfChain && rootEntry.StartSector != FreeSect
                ? ReadFatChain(data, fat, rootEntry.StartSector, sectorSize, rootEntry.Size)
                : Array.Empty<byte>();

            return new OleCompoundFile(data, sectorSize, miniSectorSize, miniStreamCutoff, fat, miniFat, miniStream, entries);
        }

        public byte[]? TryReadStream(string name)
        {
            if (!_entries.TryGetValue(name, out var entry) || entry.Size <= 0)
            {
                return null;
            }

            if (entry.Size < _miniStreamCutoff && _miniStream.Length > 0 && _miniFat.Length > 0)
            {
                return ReadMiniChain(entry.StartSector, entry.Size);
            }

            return ReadFatChain(_data, _fat, entry.StartSector, _sectorSize, entry.Size);
        }

        private byte[] ReadMiniChain(uint startSector, long size)
        {
            using var ms = new MemoryStream((int)Math.Min(size, 64 * 1024 * 1024));
            var sid = startSector;
            var guard = 0;
            while (sid != EndOfChain && sid != FreeSect && ms.Length < size && guard++ < _miniFat.Length + 2)
            {
                var offset = (long)sid * _miniSectorSize;
                if (offset < 0 || offset >= _miniStream.Length) break;
                var toCopy = (int)Math.Min(_miniSectorSize, Math.Min(_miniStream.Length - offset, size - ms.Length));
                ms.Write(_miniStream, (int)offset, toCopy);
                if (sid >= _miniFat.Length) break;
                sid = _miniFat[sid];
            }
            return ms.ToArray();
        }

        private static byte[] ReadFatChain(byte[] data, uint[] fat, uint startSector, int sectorSize, long expectedSize)
        {
            using var ms = new MemoryStream(expectedSize > 0 ? (int)Math.Min(expectedSize, 64 * 1024 * 1024) : 4096);
            var sid = startSector;
            var guard = 0;
            var maxHops = Math.Max(fat.Length + 2, 16);
            while (sid != EndOfChain && sid != FreeSect && guard++ < maxHops)
            {
                var offset = SectorOffset(sid, sectorSize);
                if (offset < 0 || offset >= data.Length) break;
                var avail = Math.Min(sectorSize, data.Length - offset);
                if (expectedSize > 0)
                    avail = (int)Math.Min(avail, expectedSize - ms.Length);
                if (avail <= 0) break;
                ms.Write(data, offset, avail);
                if (expectedSize > 0 && ms.Length >= expectedSize) break;
                if (sid >= fat.Length) break;
                sid = fat[sid];
            }
            return ms.ToArray();
        }

        private static int SectorOffset(uint sid, int sectorSize)
        {
            var raw = (long)(sid + 1) * sectorSize;
            return raw > int.MaxValue ? -1 : (int)raw;
        }
    }
}
