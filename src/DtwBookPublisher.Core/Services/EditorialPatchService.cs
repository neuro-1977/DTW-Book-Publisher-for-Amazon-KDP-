using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Ported from Serenity's RevAutonomousLibraryService PATCH_OPS engine.
/// Computes deterministic section SHA-256 hashes, parses anchored atomic PATCH_OPS blocks
/// (safely unwrapping outer quotes while preserving inner dialogue quotes), and performs
/// exact deterministic C# string splicing with zero AI rewriting of surrounding prose.
/// </summary>
public static partial class EditorialPatchService
{
    public static string ComputeSectionSha256(string? chapterText)
    {
        var normalized = Regex.Replace((chapterText ?? string.Empty).Replace("\r\n", "\n").Trim(), @"[ \t]+", " ");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static List<EditorialPatchOp> ParsePatchOps(string? rawReply, out string verdict)
    {
        verdict = "SUGGESTIONS";
        var list = new List<EditorialPatchOp>();
        if (string.IsNullOrWhiteSpace(rawReply)) return list;

        var verdictMatch = VerdictRx().Match(rawReply);
        if (verdictMatch.Success)
        {
            verdict = verdictMatch.Groups[1].Value.Trim().ToUpperInvariant();
        }

        var sectionMatch = PatchSectionRx().Match(rawReply);
        var scope = sectionMatch.Success ? sectionMatch.Groups[1].Value : rawReply;

        foreach (Match m in PatchOpBlockRx().Matches(scope))
        {
            var op = m.Groups["op"].Value.Trim().ToUpperInvariant();
            var anchor = UnwrapQuotedField(m.Groups["anchor"].Value);
            var suggestion = m.Groups["sug"].Success ? UnwrapQuotedField(m.Groups["sug"].Value) : string.Empty;
            var reason = m.Groups["reason"].Success ? UnwrapQuotedField(m.Groups["reason"].Value).ToLowerInvariant() : "clarity";

            if (string.IsNullOrWhiteSpace(anchor)) continue;
            if (op is "REPLACE" or "INSERT_AFTER" && string.IsNullOrWhiteSpace(suggestion)) continue;

            list.Add(new EditorialPatchOp
            {
                Id = Guid.NewGuid().ToString("N")[..10],
                Op = op,
                Anchor = anchor,
                Suggestion = suggestion,
                Reason = string.IsNullOrWhiteSpace(reason) ? "clarity" : reason,
                Status = "pending"
            });
        }

        if (list.Count == 0 && verdict == "SUGGESTIONS" && rawReply.Contains("APPROVED", StringComparison.OrdinalIgnoreCase))
        {
            verdict = "APPROVED";
        }

        return list;
    }

    /// <summary>
    /// Unwraps a single outer quote pair ("...", '...', or “...”) while preserving inner
    /// dialogue quotes verbatim (e.g. "\"No,\" Sarah whispered." -> "No," Sarah whispered.).
    /// </summary>
    public static string UnwrapQuotedField(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();

        // Strip trailing markdown code ticks if LLM wrapped anchor in backticks
        if (s.Length >= 2 && s[0] == '`' && s[^1] == '`')
            s = s[1..^1].Trim();

        // Unwrap ONE outer wrapper pair only (never Trim('"') which eats inner dialogue quotes!)
        if (s.Length >= 2)
        {
            var first = s[0];
            var last = s[^1];
            var wrappedStraight = (first == '"' && last == '"') || (first == '\'' && last == '\'');
            var wrappedSmart = (first == '“' && last == '”') || (first == '‘' && last == '’');
            if (wrappedStraight || wrappedSmart)
            {
                s = s[1..^1];
            }
        }

        return s.Replace("\\\"", "\"").Replace("\\'", "'").Trim();
    }

    /// <summary>
    /// Deterministically splices ONE user-approved PATCH_OP into plain text (and optionally rich HTML)
    /// using exact anchor matching (with smart-quote normalization fallback). Never touches any
    /// surrounding prose outside the exact matched anchor window.
    /// </summary>
    public static bool TryApplyExactSplice(
        string chapterText,
        string? chapterHtml,
        EditorialPatchOp op,
        out string updatedText,
        out string updatedHtml,
        out string error)
    {
        updatedText = chapterText ?? string.Empty;
        updatedHtml = chapterHtml ?? string.Empty;
        error = string.Empty;

        if (op is null || string.IsNullOrWhiteSpace(op.Anchor))
        {
            error = "Suggestion anchor is empty.";
            return false;
        }

        var (matchIndex, matchLength) = FindAnchorMatch(updatedText, op.Anchor);
        if (matchIndex < 0)
        {
            error = $"Could not locate exact quote \"{op.Anchor}\" in the chapter (it may have already been edited).";
            return false;
        }

        updatedText = SpliceAt(updatedText, matchIndex, matchLength, op.Op, op.Suggestion);

        if (!string.IsNullOrWhiteSpace(updatedHtml))
        {
            // Try direct HTML splice (handles HTML-encoded quotes & entities cleanly)
            var htmlMatched = TrySpliceHtmlPreservingTags(updatedHtml, op, out var splicedHtml);
            updatedHtml = htmlMatched ? splicedHtml : RichFormatConverter.PlainTextToRichHtml(updatedText);
        }

        return true;
    }

    private static (int Index, int Length) FindAnchorMatch(string haystack, string anchor)
    {
        var exact = haystack.IndexOf(anchor, StringComparison.Ordinal);
        if (exact >= 0) return (exact, anchor.Length);

        // Fallback: normalize straight vs curly quotes and whitespace while mapping back to original indices
        var pattern = BuildFlexibleAnchorRegex(anchor);
        var m = Regex.Match(haystack, pattern, RegexOptions.None);
        if (m.Success) return (m.Index, m.Length);

        var ci = Regex.Match(haystack, pattern, RegexOptions.IgnoreCase);
        return ci.Success ? (ci.Index, ci.Length) : (-1, 0);
    }

    private static bool TrySpliceHtmlPreservingTags(string html, EditorialPatchOp op, out string spliced)
    {
        spliced = html;
        var encodedAnchor = WebUtility.HtmlEncode(op.Anchor);
        var idx = html.IndexOf(encodedAnchor, StringComparison.Ordinal);
        var matchLen = encodedAnchor.Length;

        if (idx < 0)
        {
            idx = html.IndexOf(op.Anchor, StringComparison.Ordinal);
            matchLen = op.Anchor.Length;
        }

        if (idx < 0)
        {
            var pattern = BuildFlexibleAnchorRegex(WebUtility.HtmlEncode(op.Anchor));
            var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
            if (m.Success) { idx = m.Index; matchLen = m.Length; }
        }

        if (idx < 0) return false;

        var encodedReplacement = WebUtility.HtmlEncode(op.Suggestion ?? string.Empty);
        spliced = SpliceAt(html, idx, matchLen, op.Op, encodedReplacement);
        return true;
    }

    private static string SpliceAt(string source, int index, int length, string opKind, string replacement)
    {
        var kind = (opKind ?? "REPLACE").Trim().ToUpperInvariant();
        if (kind == "DELETE")
        {
            var removed = source.Remove(index, length);
            removed = Regex.Replace(removed, @"[ \t]{2,}", " ");
            return Regex.Replace(removed, @"\n{3,}", "\n\n").Trim();
        }
        if (kind == "INSERT_AFTER")
        {
            var sep = string.IsNullOrEmpty(replacement) || char.IsWhiteSpace(replacement[0]) ? string.Empty : " ";
            return source.Insert(index + length, sep + replacement);
        }

        // REPLACE
        return source.Remove(index, length).Insert(index, replacement);
    }

    private static string BuildFlexibleAnchorRegex(string anchor)
    {
        var sb = new StringBuilder();
        var inSpace = false;
        foreach (var ch in anchor.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace) { sb.Append(@"\s+"); inSpace = true; }
                continue;
            }
            inSpace = false;
            if (ch is '"' or '“' or '”') sb.Append(@"(?:""|“|”|&quot;)");
            else if (ch is '\'' or '‘' or '’') sb.Append(@"(?:'|‘|’|&#39;|&apos;)");
            else if (ch is '-' or '–' or '—') sb.Append(@"(?:-|–|—)");
            else sb.Append(Regex.Escape(ch.ToString()));
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"(?im)^\s*(?:\*{0,2})VERDICT(?:\*{0,2})\s*:\s*(APPROVED|SUGGESTIONS|REVISE)\b")]
    private static partial Regex VerdictRx();

    [GeneratedRegex(@"(?ims)^\s*(?:\*{0,2})PATCH_OPS(?:\*{0,2})\s*:(.*?)(?=^\s*(?:\*{0,2})(?:KEEP_VERBATIM|SUMMARY|VERDICT|NOTES)(?:\*{0,2})\s*:|\z)")]
    private static partial Regex PatchSectionRx();

    [GeneratedRegex(@"(?ims)-\s*OP\s*:\s*(?<op>DELETE|REPLACE|INSERT_AFTER)\b[^\r\n]*\r?\n\s*ANCHOR\s*:\s*(?<anchor>[^\r\n]{4,280})(?:\r?\n\s*(?:SUGGESTION|INSTRUCTION)\s*:\s*(?<sug>[^\r\n]{0,600}))?(?:\r?\n\s*REASON\s*:\s*(?<reason>[^\r\n]{2,80}))?")]
    private static partial Regex PatchOpBlockRx();
}
