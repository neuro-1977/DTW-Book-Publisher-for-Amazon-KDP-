using System.Text.RegularExpressions;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record HeuristicTaggedBlock(
    int Index,
    string Kind, // "metadata" | "heading" | "scene-break" | "dialogue" | "prose"
    int CharacterOffset,
    int WordCount,
    string Preview);

public sealed record HeuristicBackstoryCue(
    string EntityName,
    string CueKind, // "relationship" | "history" | "location-tie" | "occupation"
    string Excerpt);

public sealed record HeuristicScanReport(
    bool UsedUnstructuredFallback,
    string FallbackReason,
    int MetadataBlockCount,
    int HeadingBlockCount,
    int SceneShiftCount,
    int DialogueBlockCount,
    int ProseBlockCount,
    IReadOnlyList<HeuristicTaggedBlock> SampleBlocks,
    IReadOnlyList<HeuristicBackstoryCue> BackstoryCues);

/// <summary>
/// Modular, 100% deterministic, zero-LLM rule-based scanner for "organized chaos" manuscript drafts.
/// Accepts raw, unformatted, freestyle prose without rejecting missing headers or chapter markers:
///  - Classifies blocks into metadata, heading, scene-break, dialogue, or prose
///  - Detects heuristic structural shifts (dividers, multi-line whitespace breaks, time/location jumps)
///  - Extracts character relationship and backstory cues for Cast &amp; Continuity
///  - Produces an unstructured fallback chapter bucket when formal chapter markers are absent
/// </summary>
public static partial class ManuscriptHeuristicScanner
{
    public const string PresetTitle = "[CHANGE ME: Book Title]";
    public const string PresetAuthorFirst = "[CHANGE ME: First Name]";
    public const string PresetAuthorLast = "[CHANGE ME: Last Name]";
    public const string PresetChapterOne = "[CHANGE ME: Chapter 1]";

    public static bool IsPresetPlaceholder(string? value)
    {
        var t = (value ?? string.Empty).Trim();
        return t.StartsWith("[CHANGE ME:", StringComparison.OrdinalIgnoreCase);
    }

    public static (HeuristicScanReport Report, List<DetectedSection> FallbackSections) Scan(
        string text,
        IReadOnlyList<DetectedSection> formalSections)
    {
        var normalized = (text ?? string.Empty).Replace("\r\n", "\n");
        var blocks = new List<HeuristicTaggedBlock>();
        var shiftOffsets = new List<(string Label, int Offset)>();
        var backstoryCues = new List<HeuristicBackstoryCue>();

        var metaCount = 0;
        var headCount = 0;
        var sceneCount = 0;
        var dialogueCount = 0;
        var proseCount = 0;

        if (!string.IsNullOrWhiteSpace(normalized))
        {
            var rawBlocks = SplitWithOffsets(normalized);
            for (var i = 0; i < rawBlocks.Count; i++)
            {
                var (blockText, offset, leadingBlankLines) = rawBlocks[i];
                var trimmed = blockText.Trim();
                if (trimmed.Length == 0) continue;

                var kind = ClassifyBlock(trimmed, i, leadingBlankLines);
                switch (kind)
                {
                    case "metadata": metaCount++; break;
                    case "heading": headCount++; break;
                    case "scene-break":
                        sceneCount++;
                        shiftOffsets.Add((BuildShiftLabel(trimmed, shiftOffsets.Count + 1), offset));
                        break;
                    case "dialogue": dialogueCount++; break;
                    default: proseCount++; break;
                }

                // Also detect time/location jump openers at the start of prose blocks after the opening
                if (i > 0 && kind == "prose" && (leadingBlankLines >= 3 || TimeOrLocationShiftRx().IsMatch(trimmed)))
                {
                    sceneCount++;
                    shiftOffsets.Add((BuildShiftLabel(trimmed, shiftOffsets.Count + 1), offset));
                }

                if (blocks.Count < 40)
                {
                    var preview = trimmed.Replace('\n', ' ');
                    if (preview.Length > 90) preview = preview[..87].TrimEnd() + "…";
                    blocks.Add(new HeuristicTaggedBlock(i, kind, offset, ManuscriptService.CountWords(trimmed), preview));
                }

                // Backstory & relationship cues (zero LLM)
                if (backstoryCues.Count < 24 && kind is "prose" or "dialogue")
                {
                    ExtractBackstoryCuesFromBlock(trimmed, backstoryCues);
                }
            }
        }

        // Unstructured fallback container when formal chapter headings are absent
        var fallbackSections = new List<DetectedSection>();
        var usedFallback = false;
        var fallbackReason = string.Empty;

        if (formalSections.Count == 0 && !string.IsNullOrWhiteSpace(normalized.Trim()))
        {
            usedFallback = true;
            var totalWords = ManuscriptService.CountWords(normalized);

            // If a longer freestyle draft has clean heuristic structural breaks, offer them as editable fallback sections;
            // otherwise wrap the entire draft cleanly into "[CHANGE ME: Chapter 1]" so zero prose is rejected or lost.
            var usableShifts = shiftOffsets
                .Where(s => s.Offset > 180 && s.Offset < normalized.Length - 180)
                .ToList();

            if (totalWords >= 450 && usableShifts.Count is >= 1 and <= 25)
            {
                fallbackReason = $"No formal chapter headings detected — organized into {usableShifts.Count + 1} editable sections from scene/time transitions.";
                var boundaries = new List<(string Heading, int Start)> { (PresetChapterOne, 0) };
                for (var s = 0; s < usableShifts.Count; s++)
                {
                    boundaries.Add(($"[CHANGE ME: Chapter {s + 2}]", usableShifts[s].Offset));
                }

                for (var b = 0; b < boundaries.Count; b++)
                {
                    var start = boundaries[b].Start;
                    var end = b + 1 < boundaries.Count ? boundaries[b + 1].Start : normalized.Length;
                    var slice = normalized.Substring(start, Math.Max(0, end - start));
                    fallbackSections.Add(new DetectedSection(boundaries[b].Heading, start, end, ManuscriptService.CountWords(slice)));
                }
            }
            else
            {
                fallbackReason = "No formal chapter markers detected — absorbed cleanly into an unstructured draft bucket ([CHANGE ME: Chapter 1]).";
                fallbackSections.Add(new DetectedSection(PresetChapterOne, 0, normalized.Length, totalWords));
            }
        }

        var report = new HeuristicScanReport(
            UsedUnstructuredFallback: usedFallback,
            FallbackReason: fallbackReason,
            MetadataBlockCount: metaCount,
            HeadingBlockCount: headCount,
            SceneShiftCount: sceneCount,
            DialogueBlockCount: dialogueCount,
            ProseBlockCount: proseCount,
            SampleBlocks: blocks,
            BackstoryCues: backstoryCues);

        return (report, fallbackSections);
    }

    private static string ClassifyBlock(string trimmed, int blockIndex, int leadingBlankLines)
    {
        if (SceneDividerRx().IsMatch(trimmed) || trimmed.Equals("[PAGE BREAK]", StringComparison.OrdinalIgnoreCase))
            return "scene-break";

        if (FormalHeadingRx().IsMatch(trimmed) && trimmed.Length <= 110)
            return "heading";

        if (blockIndex <= 5 && MetadataCueRx().IsMatch(trimmed) && trimmed.Length <= 140)
            return "metadata";

        // Short standalone title-like header after a big whitespace gap
        if (leadingBlankLines >= 3 && trimmed.Length is >= 3 and <= 65 && !trimmed.Contains('\n') && !trimmed.EndsWith('.') && !trimmed.StartsWith('"') && !trimmed.StartsWith('“'))
            return "heading";

        // Dialogue-dominant block (opens with quote or >= 35% quoted text)
        if (trimmed.StartsWith('"') || trimmed.StartsWith('“') || trimmed.StartsWith('\'') || trimmed.StartsWith('‘'))
            return "dialogue";

        var quotedChars = QuotedSpeechRx().Matches(trimmed).Sum(m => m.Length);
        if (trimmed.Length > 0 && quotedChars >= trimmed.Length * 0.35)
            return "dialogue";

        return "prose";
    }

    private static string BuildShiftLabel(string trimmed, int idx)
    {
        if (SceneDividerRx().IsMatch(trimmed)) return $"Scene Break {idx}";
        var first = trimmed.Split('\n')[0].Trim();
        return first.Length > 36 ? first[..33].TrimEnd() + "…" : first;
    }

    private static void ExtractBackstoryCuesFromBlock(string block, List<HeuristicBackstoryCue> sink)
    {
        foreach (Match m in RelationshipCueRx().Matches(block))
        {
            var entity = m.Groups["name"].Value.Trim();
            if (entity.Length < 3) continue;
            var excerpt = ExtractSurroundingSentence(block, m.Index);
            if (!sink.Any(c => c.EntityName.Equals(entity, StringComparison.OrdinalIgnoreCase) && c.CueKind == "relationship"))
            {
                sink.Add(new HeuristicBackstoryCue(entity, "relationship", excerpt));
            }
            if (sink.Count >= 24) return;
        }

        foreach (Match m in HistoryCueRx().Matches(block))
        {
            var entity = m.Groups["name"].Value.Trim();
            if (entity.Length < 3) continue;
            var excerpt = ExtractSurroundingSentence(block, m.Index);
            if (!sink.Any(c => c.EntityName.Equals(entity, StringComparison.OrdinalIgnoreCase) && c.CueKind == "history"))
            {
                sink.Add(new HeuristicBackstoryCue(entity, "history", excerpt));
            }
            if (sink.Count >= 24) return;
        }
    }

    private static string ExtractSurroundingSentence(string block, int matchIndex)
    {
        var start = Math.Max(0, block.LastIndexOfAny(['.', '!', '?', '\n'], Math.Max(0, matchIndex - 1)) + 1);
        var endIdx = block.IndexOfAny(['.', '!', '?', '\n'], Math.Min(block.Length - 1, matchIndex + 1));
        var end = endIdx > start ? endIdx + 1 : Math.Min(block.Length, start + 150);
        var s = block[start..end].Replace('\n', ' ').Trim();
        return s.Length > 155 ? s[..152].TrimEnd() + "…" : s;
    }

    private static List<(string Text, int Offset, int LeadingBlankLines)> SplitWithOffsets(string text)
    {
        var results = new List<(string, int, int)>();
        var lines = text.Split('\n');
        var sb = new System.Text.StringBuilder();
        var blockStart = -1;
        var blankRun = 0;
        var leadingBlanksForCurrent = 0;
        var pos = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                if (sb.Length > 0)
                {
                    results.Add((sb.ToString(), blockStart, leadingBlanksForCurrent));
                    sb.Clear();
                    blockStart = -1;
                }
                blankRun++;
            }
            else
            {
                if (sb.Length == 0)
                {
                    blockStart = pos;
                    leadingBlanksForCurrent = blankRun;
                    blankRun = 0;
                }
                else
                {
                    sb.Append('\n');
                }
                sb.Append(line);
            }
            pos += line.Length + 1;
        }

        if (sb.Length > 0)
        {
            results.Add((sb.ToString(), blockStart, leadingBlanksForCurrent));
        }

        return results;
    }

    [GeneratedRegex(@"^(?:\*\s*\*\s*\*|-{3,}|~{3,}|={3,}|#{3,}|•\s*•\s*•)$")]
    private static partial Regex SceneDividerRx();

    [GeneratedRegex(@"^(?:chapter\s+(?:\d+|[ivxlcdm]+|\w+)|prologue|epilogue|foreword|introduction|afterword|part\s+(?:\d+|[ivxlcdm]+|\w+)|section\s+\w+|acknowledg\w*|author'?s\s+note|dedication|about\s+the\s+author|[IVXLCDM]{1,5}\.\s+\S)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FormalHeadingRx();

    [GeneratedRegex(@"^(?:written\s+by|by\s+[A-Z]|author\s*:|title\s*:|copyright|all\s+rights\s+reserved|draft\s+\d|working\s+title|date\s*:)", RegexOptions.IgnoreCase)]
    private static partial Regex MetadataCueRx();

    [GeneratedRegex(@"^(?:(?:the\s+next\s+(?:morning|day|evening|week|night))|(?:later\s+that\s+(?:day|evening|night|afternoon))|(?:(?:two|three|four|five|six|seven|ten|several|many|\d+)\s+(?:days|weeks|months|years|hours)\s+(?:later|earlier|before|ago))|(?:meanwhile\b)|(?:back\s+(?:at|in)\s+[A-Z])|(?:(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday),?\s+(?:january|february|march|april|may|june|july|august|september|october|november|december)))\b", RegexOptions.IgnoreCase)]
    private static partial Regex TimeOrLocationShiftRx();

    [GeneratedRegex(@"[""“][^""”]{2,}[""”]")]
    private static partial Regex QuotedSpeechRx();

    [GeneratedRegex(@"\b(?:his|her|their|my)\s+(?:sister|brother|mother|father|aunt|uncle|husband|wife|daughter|son|cousin|grandfather|grandmother|mentor|partner|friend|neighbour|neighbor|boss|rival)\s+(?<name>[A-Z][a-z]{2,}(?:[ \t]+[A-Z][a-z]{2,})?)")]
    private static partial Regex RelationshipCueRx();

    [GeneratedRegex(@"\b(?<name>[A-Z][a-z]{2,}(?:[ \t]+[A-Z][a-z]{2,})?)\s+(?:used\s+to|had\s+grown\s+up|grew\s+up|had\s+lived|worked\s+as|was\s+born|had\s+inherited|left\s+home)\b")]
    private static partial Regex HistoryCueRx();
}
