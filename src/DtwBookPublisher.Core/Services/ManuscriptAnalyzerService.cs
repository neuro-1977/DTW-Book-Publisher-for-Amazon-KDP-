using System.Text.RegularExpressions;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record BlurbOption(
    string Style,
    string Label,
    string BlurbHtml);

public sealed record DetectedSection(
    string Heading,
    int CharacterOffset,
    int EndOffset,
    int WordCount);

public sealed record PricingSuggestion(
    decimal SuggestedPriceGbp,
    string RoyaltyPlan,
    int EstimatedPages,
    string Rationale);

public sealed record AiDisclosureSuggestion(
    bool RequiresKdpDisclosure,
    string TextLevel,
    string ImagesLevel,
    string TranslationsLevel,
    string Rationale);

public sealed record PreFlightIssue(
    string Category, // "overlap" | "opening-stem" | "orphan-dialogue" | "stray-note" | "spelling-drift" | "continuity-gap"
    string Severity, // "warn" | "info"
    string Location,
    string Detail);

public sealed record DeterministicPreFlightReport(
    int TotalIssues,
    int OverlapCount,
    int OpeningStemCount,
    int OrphanOrStrayCount,
    int CastConsistencyCount,
    IReadOnlyList<PreFlightIssue> Issues,
    IReadOnlyList<LivingCastEntry> LivingCast);

public sealed record ManuscriptAnalysisResult(
    int WordCount,
    int EstimatedReadingMinutes,
    IReadOnlyList<DetectedSection> Sections,
    IReadOnlyList<BlurbOption> BlurbOptions,
    IReadOnlyList<string> SuggestedKeywords,
    IReadOnlyList<string> CandidateNames,
    IReadOnlyList<StoryBibleEntry> SuggestedContinuityEntries,
    bool ExplicitContentDetected = false,
    string ExplicitContentReason = "No sexually explicit adult content detected.",
    PricingSuggestion? SuggestedPricing = null,
    AiDisclosureSuggestion? SuggestedAiDisclosure = null,
    DeterministicPreFlightReport? PreFlight = null,
    string SuggestedTitle = "",
    string SuggestedSubtitle = "",
    string SuggestedAuthorFirstName = "",
    string SuggestedAuthorLastName = "",
    IReadOnlyList<string>? SuggestedCategories = null,
    IReadOnlyList<string>? UnresolvedFields = null,
    HeuristicScanReport? HeuristicScan = null,
    IReadOnlyList<string>? PresetFieldsApplied = null);

/// <summary>
/// Deterministic local C# manuscript analyzer.
/// Extracts chapters/sections, candidate character/place names, suggested KDP keywords,
/// and 3 blurb style options directly from the author's manuscript so metadata can be
/// autofilled in one click before touching any web form.
/// </summary>
public static partial class ManuscriptAnalyzerService
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "that", "have", "for", "not", "with", "you", "this", "but", "his", "from",
        "they", "say", "her", "she", "will", "one", "all", "would", "there", "their", "what",
        "out", "about", "who", "get", "which", "when", "make", "can", "like", "time", "just",
        "him", "know", "take", "into", "year", "your", "good", "some", "could", "them", "see",
        "other", "than", "then", "now", "look", "only", "come", "its", "over", "think", "also",
        "back", "after", "use", "two", "how", "our", "work", "first", "well", "way", "even",
        "new", "want", "because", "any", "these", "give", "day", "most", "was", "were", "been",
        "had", "are", "said", "chapter", "prologue", "epilogue", "part", "section", "into",
        "through", "still", "where", "before", "under", "around", "again", "never", "every"
    };

    public static ManuscriptAnalysisResult Analyze(
        string? content,
        BookProject? project = null,
        string? docTitle = null,
        string? docAuthor = null,
        string? sourceFileName = null)
    {
        var text = (content ?? string.Empty).Replace("\r\n", "\n").Trim();
        var wordCount = ManuscriptService.CountWords(text);
        var readingMinutes = wordCount == 0 ? 0 : Math.Max(1, (int)Math.Ceiling(wordCount / 225.0));

        var formalSections = DetectSections(text);
        var (heuristicScan, fallbackSections) = ManuscriptHeuristicScanner.Scan(text, formalSections);
        var sections = formalSections.Count > 0 ? formalSections : fallbackSections;

        // Preserve any author-customized chapter headings (one-way override sovereignty for chapter buckets)
        if (project?.CustomChapterHeadings is { Count: > 0 } && sections.Count > 0)
        {
            var merged = new List<DetectedSection>(sections.Count);
            for (var i = 0; i < sections.Count; i++)
            {
                var key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (project.CustomChapterHeadings.TryGetValue(key, out var customHeading) &&
                    !string.IsNullOrWhiteSpace(customHeading))
                {
                    merged.Add(sections[i] with { Heading = customHeading.Trim() });
                }
                else
                {
                    merged.Add(sections[i]);
                }
            }
            sections = merged;
        }

        var (detectedTitle, suggestedSubtitle, detectedAuthorFirst, detectedAuthorLast) =
            ExtractLocalMetadata(text, project, docTitle, docAuthor, sourceFileName);

        var presetsApplied = new List<string>();
        var suggestedTitle = detectedTitle;
        if (string.IsNullOrWhiteSpace(suggestedTitle) && wordCount > 0)
        {
            suggestedTitle = ManuscriptHeuristicScanner.PresetTitle;
            presetsApplied.Add("Title");
        }

        var suggestedAuthorFirst = detectedAuthorFirst;
        var suggestedAuthorLast = detectedAuthorLast;
        if (string.IsNullOrWhiteSpace(suggestedAuthorFirst) && string.IsNullOrWhiteSpace(suggestedAuthorLast) && wordCount > 0)
        {
            suggestedAuthorFirst = ManuscriptHeuristicScanner.PresetAuthorFirst;
            suggestedAuthorLast = ManuscriptHeuristicScanner.PresetAuthorLast;
            presetsApplied.Add("Author Name");
        }

        if (heuristicScan.UsedUnstructuredFallback)
        {
            presetsApplied.Add("Chapter 1 Heading");
        }

        // Temporarily project real (non-preset) suggested title into blurb generation when current title is blank/placeholder
        var blurbProject = project;
        if (!string.IsNullOrWhiteSpace(suggestedTitle)
            && !ManuscriptHeuristicScanner.IsPresetPlaceholder(suggestedTitle)
            && IsPlaceholderTitle(project?.Metadata?.Title))
        {
            blurbProject = new BookProject
            {
                Format = project?.Format ?? "paperback",
                Metadata = new BookMetadata { Title = suggestedTitle }
            };
        }

        var keywords = ExtractSuggestedKeywords(text, project);
        var candidateNames = ExtractCandidateProperNouns(text);
        var continuityEntries = BuildContinuityEntries(text, candidateNames, heuristicScan.BackstoryCues);
        var blurbOptions = BuildBlurbOptions(text, blurbProject, candidateNames);
        var suggestedCategories = InferLocalCategories(text, keywords);
        var (explicitDetected, explicitReason) = DetectExplicitContent(text);
        var pricingSuggestion = SuggestPricing(wordCount, project?.Format);
        var aiSuggestion = SuggestAiDisclosure(project);
        var preFlight = RunDeterministicPreFlight(text, sections, project?.CraftPreferences);

        var unresolved = new List<string>();
        if ((string.IsNullOrWhiteSpace(detectedTitle) || ManuscriptHeuristicScanner.IsPresetPlaceholder(suggestedTitle))
            && IsPlaceholderTitle(project?.Metadata?.Title))
            unresolved.Add("Title");
        if (string.IsNullOrWhiteSpace(detectedAuthorFirst) && string.IsNullOrWhiteSpace(detectedAuthorLast) &&
            IsBlankOrPreset(project?.Metadata?.AuthorFirstName) && IsBlankOrPreset(project?.Metadata?.AuthorLastName))
            unresolved.Add("Author Name");
        if (string.IsNullOrWhiteSpace(suggestedSubtitle) && string.IsNullOrWhiteSpace(project?.Metadata?.Subtitle))
            unresolved.Add("Subtitle");

        return new ManuscriptAnalysisResult(
            WordCount: wordCount,
            EstimatedReadingMinutes: readingMinutes,
            Sections: sections,
            BlurbOptions: blurbOptions,
            SuggestedKeywords: keywords,
            CandidateNames: candidateNames,
            SuggestedContinuityEntries: continuityEntries,
            ExplicitContentDetected: explicitDetected,
            ExplicitContentReason: explicitReason,
            SuggestedPricing: pricingSuggestion,
            SuggestedAiDisclosure: aiSuggestion,
            PreFlight: preFlight,
            SuggestedTitle: suggestedTitle,
            SuggestedSubtitle: suggestedSubtitle,
            SuggestedAuthorFirstName: suggestedAuthorFirst,
            SuggestedAuthorLastName: suggestedAuthorLast,
            SuggestedCategories: suggestedCategories,
            UnresolvedFields: unresolved,
            HeuristicScan: heuristicScan,
            PresetFieldsApplied: presetsApplied);
    }

    public static bool IsBlankOrPreset(string? value)
    {
        var t = (value ?? string.Empty).Trim();
        return t.Length == 0 || ManuscriptHeuristicScanner.IsPresetPlaceholder(t);
    }

    public static bool IsPlaceholderTitle(string? title)
    {
        var t = (title ?? string.Empty).Trim();
        return t.Length == 0
            || ManuscriptHeuristicScanner.IsPresetPlaceholder(t)
            || t.Equals("Untitled Book Draft", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Untitled", StringComparison.OrdinalIgnoreCase)
            || t.Equals("New Book", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Title, string Subtitle, string AuthorFirst, string AuthorLast) ExtractLocalMetadata(
        string text,
        BookProject? project,
        string? docTitle,
        string? docAuthor,
        string? sourceFileName)
    {
        var title = string.Empty;
        var subtitle = string.Empty;
        var authorFirst = string.Empty;
        var authorLast = string.Empty;

        var openingLines = text
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(22)
            .ToList();

        // 1. Author extraction from explicit opening "by First Last" / "Author: ..." / "Copyright © 202x First Last"
        foreach (var line in openingLines)
        {
            var byMatch = AuthorByLineRx().Match(line);
            if (byMatch.Success)
            {
                (authorFirst, authorLast) = SplitAuthorName(byMatch.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(authorLast)) break;
            }
            var copyMatch = CopyrightAuthorRx().Match(line);
            if (copyMatch.Success)
            {
                (authorFirst, authorLast) = SplitAuthorName(copyMatch.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(authorLast)) break;
            }
        }

        // Fallback to embedded Word OLE / DOCX Author property (ignore generic machine usernames like "User", "Admin", "Owner")
        if (string.IsNullOrWhiteSpace(authorFirst) && string.IsNullOrWhiteSpace(authorLast) && !string.IsNullOrWhiteSpace(docAuthor))
        {
            var cleanedDocAuthor = docAuthor.Trim();
            if (!GenericAuthorNoiseRx().IsMatch(cleanedDocAuthor))
            {
                (authorFirst, authorLast) = SplitAuthorName(cleanedDocAuthor);
            }
        }

        // 2. Title & Subtitle extraction: distinguish real title-page lines from unformatted freestyle prose
        var preChapterLines = new List<string>();
        for (var i = 0; i < Math.Min(openingLines.Count, 8); i++)
        {
            var line = openingLines[i];
            if (SectionHeadingRegex().IsMatch(line) || AuthorByLineRx().IsMatch(line) || CopyrightAuthorRx().IsMatch(line))
                break;

            var looksLikeTitleLine = LooksLikeTitlePageLine(line, i + 1 < openingLines.Count ? openingLines[i + 1] : null);
            if (looksLikeTitleLine)
            {
                preChapterLines.Add(line);
            }
            else
            {
                break;
            }
        }

        if (preChapterLines.Count > 0)
        {
            title = preChapterLines[0].Trim('#', '*', ' ');
            if (preChapterLines.Count > 1 && preChapterLines[1].Length <= 85)
            {
                subtitle = preChapterLines[1].Trim('#', '*', ' ');
            }
        }

        // Fallback to Word OLE / DOCX Document Title property
        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(docTitle))
        {
            var dt = docTitle.Trim();
            if (dt.Length >= 2 && !dt.Equals("Document", StringComparison.OrdinalIgnoreCase) && !dt.StartsWith("Microsoft Word", StringComparison.OrdinalIgnoreCase))
            {
                title = dt;
            }
        }

        // Fallback to cleaned source filename (e.g. "the_lantern_at_moors_edge_final.doc" -> "The Lantern At Moors Edge")
        var fileHint = !string.IsNullOrWhiteSpace(sourceFileName)
            ? sourceFileName
            : (!string.IsNullOrWhiteSpace(project?.Assets?.ManuscriptPath) ? Path.GetFileName(project!.Assets.ManuscriptPath) : string.Empty);

        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(fileHint))
        {
            title = CleanFileNameToBookTitle(fileHint);
        }

        // Split "Title: Subtitle" cleanly if subtitle is still blank
        if (string.IsNullOrWhiteSpace(subtitle) && title.Contains(": ", StringComparison.Ordinal))
        {
            var colonIdx = title.IndexOf(": ", StringComparison.Ordinal);
            if (colonIdx >= 3 && colonIdx < title.Length - 4)
            {
                subtitle = title[(colonIdx + 2)..].Trim();
                title = title[..colonIdx].Trim();
            }
        }

        return (title, subtitle, authorFirst, authorLast);
    }

    private static bool LooksLikeTitlePageLine(string line, string? nextLine)
    {
        var trimmed = line.Trim('#', '*', ' ');
        if (trimmed.Length is < 2 or > 78) return false;
        if (trimmed.StartsWith('"') || trimmed.StartsWith('“') || trimmed.StartsWith('\'')) return false;
        if (trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?') || trimmed.EndsWith(',') || trimmed.EndsWith(';'))
            return false;

        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 10) return false;

        // Explicit markdown heading or immediately followed by "by ..." / "Chapter ..." / "Copyright"
        if (line.StartsWith('#')) return true;
        if (!string.IsNullOrWhiteSpace(nextLine) &&
            (AuthorByLineRx().IsMatch(nextLine) || SectionHeadingRegex().IsMatch(nextLine) || CopyrightAuthorRx().IsMatch(nextLine)))
            return true;

        // Check Title Case / ALL CAPS ratio so freestyle prose sentences without periods aren't mistaken for book titles
        var small = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "a", "an", "and", "at", "by", "for", "from", "in", "of", "on", "or", "the", "to", "with" };
        var contentWords = words.Where((w, idx) => idx == 0 || !small.Contains(w)).ToList();
        var capitalized = contentWords.Count(w => w.Length > 0 && char.IsUpper(w[0]));
        return contentWords.Count > 0 && capitalized >= Math.Ceiling(contentWords.Count * 0.65);
    }

    public static (string First, string Last) SplitAuthorName(string raw)
    {
        var cleaned = Regex.Replace((raw ?? string.Empty).Trim(), @"\s+", " ").Trim(',', '.', ';', ':');
        if (string.IsNullOrWhiteSpace(cleaned)) return (string.Empty, string.Empty);
        var parts = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return (parts[0], string.Empty);
        return (string.Join(" ", parts[..^1]), parts[^1]);
    }

    private static string CleanFileNameToBookTitle(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(stem)) return string.Empty;
        // Never turn a raw GUID filename into a book title
        if (Guid.TryParse(stem, out _)) return string.Empty;

        stem = Regex.Replace(stem, @"[_\-]+", " ");
        stem = Regex.Replace(stem, @"\b(final|draft|edited|revised|copy|v\d+|rev\d+|kdp|manuscript|ms)\b", " ", RegexOptions.IgnoreCase);
        stem = Regex.Replace(stem, @"\s+", " ").Trim();
        if (stem.Length < 2) return string.Empty;

        var small = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a", "an", "and", "at", "by", "for", "in", "of", "on", "or", "the", "to", "with" };
        var words = stem.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (i > 0 && small.Contains(w))
                words[i] = w.ToLowerInvariant();
            else
                words[i] = char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..].ToLowerInvariant() : string.Empty);
        }
        return string.Join(" ", words);
    }

    private static List<string> InferLocalCategories(string text, IReadOnlyList<string> keywords)
    {
        var sample = ((text.Length > 16000 ? text[..16000] : text) + " " + string.Join(" ", keywords)).ToLowerInvariant();
        var scored = new List<(string Category, int Score)>();

        void Score(string cat, params string[] terms)
        {
            var hits = 0;
            foreach (var term in terms)
            {
                if (Regex.IsMatch(sample, $@"\b{Regex.Escape(term)}\b")) hits++;
            }
            if (hits >= 2) scored.Add((cat, hits));
        }

        Score("Fiction > Mystery & Detective > Cozy", "detective", "inspector", "clue", "murder", "suspect", "village", "harbour", "cottage", "secret", "alibi");
        Score("Fiction > Mystery & Detective > General", "detective", "murder", "investigation", "police", "crime", "witness", "forensic", "killer");
        Score("Fiction > Romance > Contemporary", "kissed", "heartbeat", "romance", "wedding", "darling", "beloved", "embrace", "love");
        Score("Fiction > Historical > General", "century", "carriage", "war", "regiment", "victorian", "king", "queen", "empire", "parlour");
        Score("Fiction > Fantasy > General", "magic", "sword", "kingdom", "dragon", "spell", "wizard", "elf", "prophecy", "throne");
        Score("Fiction > Science Fiction > General", "starship", "orbit", "android", "cyber", "planet", "laser", "station", "galaxy", "protocol");
        Score("Fiction > Thrillers > Suspense", "ransom", "agent", "ambush", "conspiracy", "escape", "target", "vault", "assassin", "hostage");
        Score("Biography & Autobiography > Personal Memoirs", "childhood", "remembered", "growing up", "memoir", "family", "mother", "father", "school", "memories");
        Score("Juvenile Fiction > Bedtime & Dreams", "bedtime", "bunny", "teddy", "sleepy", "giggled", "meadow", "adventure", "magical");
        Score("Fiction > Literary", "memory", "autumn", "silence", "window", "solitude", "letter", "seasons", "afternoon");

        var top = scored
            .OrderByDescending(x => x.Score)
            .Select(x => x.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        if (top.Count == 0 && !string.IsNullOrWhiteSpace(text))
        {
            top.Add("Fiction > General");
        }
        return top;
    }

    /// <summary>
    /// 100% offline deterministic C# pre-flight audit ported from Serenity's Rev editorial QA pipeline:
    /// 1. Chapter-Boundary Overlap Detector (~150w tail of Ch N-1 vs ~150w head of Ch N + doubled endings)
    /// 2. Repeated Opening-Stem Detector (consecutive 4-word openers + overused 2-word opening frames)
    /// 3. Orphaned Dialogue & Stray Author-Note Detector ([TODO], Note to self, orphan replies)
    /// 4. Living Cast & Spelling Consistency Sheet (chapter appearances + Levenshtein<=1 spelling pairs like Sarah/Sara)
    /// </summary>
    public static DeterministicPreFlightReport RunDeterministicPreFlight(
        string text,
        IReadOnlyList<DetectedSection>? sections = null,
        AuthorCraftMemory? craft = null)
    {
        var issues = new List<PreFlightIssue>();
        var normalized = (text ?? string.Empty).Replace("\r\n", "\n").Trim();
        var secList = sections is { Count: > 0 } ? sections : DetectSections(normalized);

        var chapterTexts = new List<(string Heading, string Body)>();
        if (secList.Count > 0)
        {
            foreach (var sec in secList)
            {
                var start = Math.Clamp(sec.CharacterOffset, 0, normalized.Length);
                var end = Math.Clamp(sec.EndOffset, start, normalized.Length);
                chapterTexts.Add((sec.Heading, normalized[start..end].Trim()));
            }
        }
        else if (!string.IsNullOrWhiteSpace(normalized))
        {
            chapterTexts.Add(("Manuscript", normalized));
        }

        // 1. Chapter-Boundary Overlap Detector (last ~150 words of Ch N-1 vs first ~150 words of Ch N)
        var overlapCount = 0;
        for (var i = 1; i < chapterTexts.Count; i++)
        {
            var prevWords = ExtractProseWords(StripHeadingLine(chapterTexts[i - 1].Body));
            var currWords = ExtractProseWords(StripHeadingLine(chapterTexts[i].Body));
            if (prevWords.Length < 12 || currWords.Length < 12) continue;

            var tail = prevWords.Length > 150 ? prevWords[^150..] : prevWords;
            var head = currWords.Length > 150 ? currWords[..150] : currWords;

            var tailShingles = BuildWordShingles(tail, 5);
            var headShingles = BuildWordShingles(head, 5);
            var shared = headShingles.Where(tailShingles.Contains).ToList();
            if (shared.Count >= 2)
            {
                overlapCount++;
                issues.Add(new PreFlightIssue(
                    "overlap",
                    "warn",
                    $"{chapterTexts[i - 1].Heading} → {chapterTexts[i].Heading}",
                    $"Possible accidental copy-paste overlap between chapters ({shared.Count} shared 5-word phrases, e.g. \"{shared[0]}\")."));
            }
        }

        // 2. Repeated Opening-Stem Detector (consecutive 4-word openers + 2-word frames appearing 4+ times)
        var stemCount = 0;
        var frameMap = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        string? prevPrefix4 = null;
        for (var i = 0; i < chapterTexts.Count; i++)
        {
            var firstProse = StripHeadingLine(chapterTexts[i].Body)
                .Split('\n')
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length >= 15 && !l.StartsWith('*') && !l.StartsWith('-'));

            if (string.IsNullOrWhiteSpace(firstProse))
            {
                prevPrefix4 = null;
                continue;
            }

            var words = ExtractProseWords(firstProse);
            if (words.Length >= 4)
            {
                var p4 = string.Join(" ", words.Take(4));
                if (prevPrefix4 is not null && string.Equals(prevPrefix4, p4, StringComparison.OrdinalIgnoreCase))
                {
                    stemCount++;
                    issues.Add(new PreFlightIssue(
                        "opening-stem",
                        "warn",
                        $"{chapterTexts[i - 1].Heading} & {chapterTexts[i].Heading}",
                        $"Consecutive chapters start with the exact same opening stem: \"{p4}…\"."));
                }
                prevPrefix4 = p4;
            }
            else
            {
                prevPrefix4 = null;
            }

            if (words.Length >= 2)
            {
                var f2 = $"{words[0]} {words[1]}";
                if (!frameMap.TryGetValue(f2, out var list))
                {
                    list = [];
                    frameMap[f2] = list;
                }
                list.Add(i + 1);
            }
        }

        foreach (var kv in frameMap.Where(kv => kv.Value.Count >= 4).OrderByDescending(kv => kv.Value.Count))
        {
            stemCount++;
            issues.Add(new PreFlightIssue(
                "opening-stem",
                "info",
                $"Chapters {string.Join(", ", kv.Value)}",
                $"Repeated opening phrase \"{kv.Key}…\" starts {kv.Value.Count} chapters — consider varying a couple of openings."));
        }

        // 3. Orphaned Dialogue & Stray Author-Note Detector
        var orphanStrayCount = 0;
        for (var i = 0; i < chapterTexts.Count; i++)
        {
            var bodyOnly = StripHeadingLine(chapterTexts[i].Body);
            var firstLine = bodyOnly.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;
            if (OrphanDialogueStartRx().IsMatch(firstLine))
            {
                orphanStrayCount++;
                var snippet = firstLine.Length > 60 ? firstLine[..60] + "…" : firstLine;
                issues.Add(new PreFlightIssue(
                    "orphan-dialogue",
                    "warn",
                    chapterTexts[i].Heading,
                    $"Chapter opens with an orphaned reply (\"{snippet}\") — check whether the preceding line stayed in the previous chapter."));
            }

            foreach (Match noteMatch in StrayAuthorNoteRx().Matches(bodyOnly))
            {
                orphanStrayCount++;
                issues.Add(new PreFlightIssue(
                    "stray-note",
                    "warn",
                    chapterTexts[i].Heading,
                    $"Stray draft note detected: \"{noteMatch.Value.Trim()}\" — remove before publishing."));
            }
        }

        // 4. Living Cast & Spelling Consistency Sheet (chapter map + Levenshtein <= 1 spelling pairs)
        var livingCast = BuildLivingCastSheet(chapterTexts, craft, out var castIssues);
        issues.AddRange(castIssues);

        return new DeterministicPreFlightReport(
            TotalIssues: issues.Count,
            OverlapCount: overlapCount,
            OpeningStemCount: stemCount,
            OrphanOrStrayCount: orphanStrayCount,
            CastConsistencyCount: castIssues.Count,
            Issues: issues,
            LivingCast: livingCast);
    }

    private static List<LivingCastEntry> BuildLivingCastSheet(
        List<(string Heading, string Body)> chapters,
        AuthorCraftMemory? craft,
        out List<PreFlightIssue> castIssues)
    {
        castIssues = [];
        var intentional = new HashSet<string>(craft?.IntentionalWords ?? [], StringComparer.OrdinalIgnoreCase);
        var noise = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
            "January", "February", "March", "April", "May", "June", "July", "August",
            "September", "October", "November", "December", "English", "Kindle", "Amazon",
            "Chapter", "Prologue", "Epilogue", "Part", "Copyright", "Dedication", "London", "Britain"
        };
        var locationHints = new[]
        {
            "harbour", "harbor", "skyplex", "station", "market", "library", "vault", "tower",
            "village", "cove", "street", "road", "manor", "house", "hall", "bridge", "island",
            "bay", "port", "deck", "city", "town", "quay", "inn", "abbey", "castle"
        };

        var stats = new Dictionary<string, (int Mentions, HashSet<int> Chapters, string FirstContext)>(StringComparer.Ordinal);
        for (var i = 0; i < chapters.Count; i++)
        {
            var body = StripHeadingLine(chapters[i].Body);
            foreach (Match m in ProperNounRegex().Matches(body))
            {
                var name = m.Value.Trim();
                if (name.Length < 3 || StopWords.Contains(name) || noise.Contains(name)) continue;

                if (!stats.TryGetValue(name, out var s))
                {
                    var ctxStart = Math.Max(0, m.Index - 40);
                    var ctxLen = Math.Min(130, body.Length - ctxStart);
                    var snippet = body.Substring(ctxStart, ctxLen).Replace('\n', ' ').Trim();
                    s = (0, new HashSet<int>(), snippet);
                }
                s.Mentions++;
                s.Chapters.Add(i + 1);
                stats[name] = s;
            }
        }

        // Keep top recurring cast/locations (or any single-word name that looks like a near-duplicate of a major cast member)
        var ordered = stats
            .OrderByDescending(kv => kv.Value.Mentions)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(35)
            .ToList();

        var duplicateMap = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var a = 0; a < ordered.Count; a++)
        {
            var majorName = ordered[a].Key;
            if (majorName.Length < 4) continue;
            var majorIsFullName = majorName.Contains(' ');
            if (!majorIsFullName && ordered[a].Value.Mentions < 2) continue;

            for (var b = a + 1; b < ordered.Count; b++)
            {
                var minorName = ordered[b].Key;
                if (minorName.Length < 4) continue;
                if (majorIsFullName != minorName.Contains(' ')) continue;
                if (intentional.Contains(minorName) && intentional.Contains(majorName)) continue;
                if (string.Equals(majorName, minorName, StringComparison.OrdinalIgnoreCase)) continue;
                if (Math.Abs(majorName.Length - minorName.Length) > 1) continue;
                if (char.ToLowerInvariant(majorName[0]) != char.ToLowerInvariant(minorName[0])) continue;

                if (ComputeLevenshtein(majorName.ToLowerInvariant(), minorName.ToLowerInvariant()) == 1)
                {
                    duplicateMap[minorName] = majorName;
                    castIssues.Add(new PreFlightIssue(
                        "spelling-drift",
                        "warn",
                        $"Chapters {string.Join(", ", ordered[b].Value.Chapters.OrderBy(x => x))}",
                        $"Possible character name spelling drift: \"{minorName}\" ({ordered[b].Value.Mentions}×) vs \"{majorName}\" ({ordered[a].Value.Mentions}×). Add to Intentional Words if both are separate characters."));
                }
            }
        }

        var entries = new List<LivingCastEntry>();
        foreach (var kv in ordered.Take(24))
        {
            var lower = kv.Key.ToLowerInvariant();
            var isLoc = locationHints.Any(h => lower.Contains(h, StringComparison.Ordinal));
            var chList = kv.Value.Chapters.OrderBy(x => x).ToList();
            entries.Add(new LivingCastEntry
            {
                Name = kv.Key,
                Kind = isLoc ? "Location" : "Character",
                TotalMentions = kv.Value.Mentions,
                Chapters = chList,
                PossibleDuplicateOf = duplicateMap.TryGetValue(kv.Key, out var dup) ? dup : string.Empty,
                FirstContext = kv.Value.FirstContext
            });

            // Continuity gap: character appearing 3+ times in Ch 1-3 who vanishes completely in a 6+ chapter book
            if (!isLoc && chapters.Count >= 6 && kv.Value.Mentions >= 3 && chList.Max() <= 3 && !duplicateMap.ContainsKey(kv.Key))
            {
                castIssues.Add(new PreFlightIssue(
                    "continuity-gap",
                    "info",
                    $"Chapters {string.Join(", ", chList)}",
                    $"Character \"{kv.Key}\" appears {kv.Value.Mentions}× in early chapters (Ch {string.Join(", ", chList)}) and does not reappear later — confirm if intentional."));
            }
        }

        return entries;
    }

    private static string StripHeadingLine(string chapterText)
    {
        var idx = chapterText.IndexOf('\n');
        if (idx <= 0) return chapterText;
        var first = chapterText[..idx].Trim();
        return SectionHeadingRegex().IsMatch(first) ? chapterText[(idx + 1)..].Trim() : chapterText;
    }

    private static string[] ExtractProseWords(string text) =>
        Regex.Matches((text ?? string.Empty).ToLowerInvariant(), @"[a-z0-9']+").Select(m => m.Value).ToArray();

    private static HashSet<string> BuildWordShingles(string[] words, int n)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + n <= words.Length; i++)
            set.Add(string.Join(" ", words, i, n));
        return set;
    }

    private static int ComputeLevenshtein(string a, string b)
    {
        var dp = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) dp[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) dp[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1), dp[i - 1, j - 1] + cost);
            }
        }
        return dp[a.Length, b.Length];
    }

    public static PricingSuggestion SuggestPricing(int wordCount, string? format)
    {
        var estPages = Math.Max(24, (int)Math.Ceiling(wordCount / 275.0));
        var isPaperback = !string.IsNullOrWhiteSpace(format) && format.Contains("paperback", StringComparison.OrdinalIgnoreCase);
        if (isPaperback)
        {
            var price = estPages <= 150 ? 7.99m : estPages <= 280 ? 9.99m : estPages <= 420 ? 11.99m : 13.99m;
            return new PricingSuggestion(
                price,
                "60",
                estPages,
                $"Suggested £{price:0.00} (60% paperback royalty) based on ~{estPages}-page (~{wordCount:N0} words) Amazon UK indie paperback comps.");
        }

        // Kindle eBook: target Amazon KDP's 70% royalty band (£1.99 - £9.99)
        var ebookPrice = wordCount < 25000 ? 1.99m : wordCount < 65000 ? 2.99m : wordCount < 110000 ? 3.99m : 4.99m;
        return new PricingSuggestion(
            ebookPrice,
            "70",
            estPages,
            $"Suggested £{ebookPrice:0.00} (70% eBook royalty) based on ~{wordCount:N0}-word (~{estPages} pages) Amazon UK indie eBook comps.");
    }

    public static AiDisclosureSuggestion SuggestAiDisclosure(BookProject? project)
    {
        var coverPath = project?.Assets?.CoverPath ?? string.Empty;
        var coverFileName = string.IsNullOrWhiteSpace(coverPath) ? string.Empty : Path.GetFileName(coverPath);
        // Only infer AI-generated cover from explicit Gemini/AI cover capture paths — NEVER match generic substrings like "ai" inside "MainCover.jpg" or "Paintings".
        var coverLooksAi = !string.IsNullOrWhiteSpace(coverFileName)
            && (coverFileName.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                || coverFileName.Contains("cover-gen", StringComparison.OrdinalIgnoreCase)
                || coverFileName.Contains("ai-generated", StringComparison.OrdinalIgnoreCase)
                || coverFileName.Contains("ai_generated", StringComparison.OrdinalIgnoreCase)
                || (coverPath.Contains(@"DtwBookPublisher\covers", StringComparison.OrdinalIgnoreCase)
                    && coverFileName.StartsWith("cover-", StringComparison.OrdinalIgnoreCase)));

        var textLevel = string.IsNullOrWhiteSpace(project?.Metadata?.AiDisclosure?.Text)
            ? "None"
            : project!.Metadata.AiDisclosure.Text;
        var imagesLevel = string.IsNullOrWhiteSpace(project?.Metadata?.AiDisclosure?.Images) || project!.Metadata.AiDisclosure.Images == "None"
            ? (coverLooksAi ? "One or a few AI-generated images, with minimal or no editing" : "None")
            : project.Metadata.AiDisclosure.Images;
        var translationsLevel = string.IsNullOrWhiteSpace(project?.Metadata?.AiDisclosure?.Translations)
            ? "None"
            : project!.Metadata.AiDisclosure.Translations;

        var requiresDisclosure = !textLevel.Equals("None", StringComparison.OrdinalIgnoreCase)
            || !imagesLevel.Equals("None", StringComparison.OrdinalIgnoreCase)
            || !translationsLevel.Equals("None", StringComparison.OrdinalIgnoreCase);

        var rationale = requiresDisclosure
            ? $"KDP AI disclosure auto-set to YES (Text: {textLevel}; Images: {imagesLevel}; Translations: {translationsLevel}). Human-written prose with AI-assisted editing does not require Text disclosure."
            : "KDP AI disclosure auto-set to NO (human-written prose; AI-assisted editorial suggestions do not require KDP disclosure).";

        return new AiDisclosureSuggestion(requiresDisclosure, textLevel, imagesLevel, translationsLevel, rationale);
    }

    public static (bool Detected, string Reason) DetectExplicitContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return (false, "No sexually explicit adult content detected.");
        var matches = ExplicitContentRegex().Matches(content);
        if (matches.Count >= 3)
            return (true, $"Detected {matches.Count} explicit adult-content markers — please confirm KDP's Adult Content setting.");
        return (false, "No sexually explicit adult content detected (KDP Adult Content auto-set to No).");
    }

    private static List<DetectedSection> DetectSections(string text)
    {
        var starts = new List<(string Heading, int Start)>();
        if (string.IsNullOrWhiteSpace(text)) return [];

        var lines = text.Split('\n');
        var offset = 0;
        for (var idx = 0; idx < lines.Length; idx++)
        {
            var rawLine = lines[idx];
            var trimmed = rawLine.Trim();
            var prevBlank = idx == 0 || string.IsNullOrWhiteSpace(lines[idx - 1]);
            var nextBlank = idx + 1 >= lines.Length || string.IsNullOrWhiteSpace(lines[idx + 1]);

            var isHeading = trimmed.Length is >= 2 and <= 110 && SectionHeadingRegex().IsMatch(trimmed);
            // Also catch standalone Roman numerals ("I", "II", "III") or numbered chapter headers ("1. The Harbour") surrounded by blank lines
            if (!isHeading && prevBlank && nextBlank && trimmed.Length is >= 1 and <= 80)
            {
                if (StandaloneRomanOrNumberedHeadingRx().IsMatch(trimmed))
                {
                    isHeading = true;
                }
            }

            if (isHeading && !trimmed.Equals("[PAGE BREAK]", StringComparison.OrdinalIgnoreCase))
            {
                starts.Add((trimmed, offset));
            }
            offset += rawLine.Length + 1;
        }

        // If no standard headings were found, check for standalone sequential numeric headings ("1", "2", "3")
        if (starts.Count == 0)
        {
            var numStarts = new List<(string Heading, int Start, int Num)>();
            var pos = 0;
            for (var idx = 0; idx < lines.Length; idx++)
            {
                var rawLine = lines[idx];
                var trimmed = rawLine.Trim();
                var prevBlank = idx == 0 || string.IsNullOrWhiteSpace(lines[idx - 1]);
                var nextBlank = idx + 1 >= lines.Length || string.IsNullOrWhiteSpace(lines[idx + 1]);
                if (prevBlank && nextBlank && int.TryParse(trimmed, out var num) && num is >= 1 and <= 150)
                {
                    numStarts.Add(($"Chapter {num}", pos, num));
                }
                pos += rawLine.Length + 1;
            }
            if (numStarts.Count >= 2 && numStarts[0].Num == 1)
            {
                starts.AddRange(numStarts.Select(n => (n.Heading, n.Start)));
            }
        }

        var results = new List<DetectedSection>(starts.Count);
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i].Start;
            var end = i + 1 < starts.Count ? starts[i + 1].Start : text.Length;
            var slice = text.Substring(start, Math.Max(0, end - start));
            results.Add(new DetectedSection(starts[i].Heading, start, end, ManuscriptService.CountWords(slice)));
        }
        return results;
    }

    private static List<string> ExtractSuggestedKeywords(string text, BookProject? project)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in WordRegex().Matches(text))
        {
            var word = match.Value.ToLowerInvariant();
            if (word.Length < 4 || StopWords.Contains(word)) continue;
            counts[word] = counts.TryGetValue(word, out var c) ? c + 1 : 1;
        }

        var existing = project?.Metadata.Keywords ?? [];
        var topWords = counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .Where(w => !existing.Contains(w, StringComparer.OrdinalIgnoreCase))
            .Take(7)
            .ToList();

        return topWords;
    }

    private static List<string> ExtractCandidateProperNouns(string text)
    {
        var noise = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
            "January", "February", "March", "April", "May", "June", "July", "August",
            "September", "October", "November", "December", "English", "Kindle", "Amazon"
        };

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match match in ProperNounRegex().Matches(text))
        {
            var name = match.Value.Trim();
            if (name.Length < 3 || StopWords.Contains(name) || noise.Contains(name)) continue;
            counts[name] = counts.TryGetValue(name, out var c) ? c + 1 : 1;
        }

        return counts
            .Where(kv => kv.Value >= 1)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .Take(12)
            .ToList();
    }

    private static List<StoryBibleEntry> BuildContinuityEntries(
        string text,
        IReadOnlyList<string> names,
        IReadOnlyList<HeuristicBackstoryCue>? backstoryCues = null)
    {
        var locationHints = new[]
        {
            "harbour", "harbor", "skyplex", "station", "market", "library", "vault", "tower",
            "village", "cove", "street", "road", "manor", "house", "hall", "bridge", "island",
            "bay", "port", "deck", "city", "town", "quay", "inn", "abbey", "castle"
        };

        var sentences = text
            .Split(['.', '!', '?'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Replace('\n', ' ').Trim())
            .Where(s => s.Length >= 20)
            .ToList();

        var cueLookup = (backstoryCues ?? [])
            .GroupBy(c => c.EntityName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var entries = new List<StoryBibleEntry>();
        foreach (var name in names)
        {
            var lowerName = name.ToLowerInvariant();
            var isLocation = locationHints.Any(h => lowerName.Contains(h, StringComparison.Ordinal));
            var mentions = Regex.Matches(text, $@"\b{Regex.Escape(name)}\b").Count;
            var firstSentence = sentences.FirstOrDefault(s => s.Contains(name, StringComparison.Ordinal)) ?? string.Empty;
            if (firstSentence.Length > 170)
            {
                firstSentence = firstSentence[..167].TrimEnd() + "...";
            }

            var cueNote = string.Empty;
            if (cueLookup.TryGetValue(name, out var matchedCues) && matchedCues.Count > 0)
            {
                cueNote = $" Backstory cue ({matchedCues[0].CueKind}): \"{matchedCues[0].Excerpt}\"";
            }

            entries.Add(new StoryBibleEntry
            {
                Id = Guid.NewGuid().ToString(),
                Kind = isLocation ? "Location" : "Character",
                Name = name,
                Role = isLocation
                    ? $"Setting ({mentions} mention{(mentions == 1 ? "" : "s")})"
                    : $"Cast ({mentions} mention{(mentions == 1 ? "" : "s")})",
                Disposition = string.Empty,
                Notes = (string.IsNullOrWhiteSpace(firstSentence)
                    ? "Auto-detected from manuscript."
                    : $"First context: \"{firstSentence}.\"") + cueNote
            });
        }

        // Also surface any named backstory entity caught by relationship/history cues that wasn't already in top names
        foreach (var cue in backstoryCues ?? [])
        {
            if (entries.Any(e => e.Name.Equals(cue.EntityName, StringComparison.OrdinalIgnoreCase))) continue;
            entries.Add(new StoryBibleEntry
            {
                Id = Guid.NewGuid().ToString(),
                Kind = "Character",
                Name = cue.EntityName,
                Role = $"Backstory cue ({cue.CueKind})",
                Disposition = string.Empty,
                Notes = $"\"{cue.Excerpt}\""
            });
        }

        return entries;
    }

    private static List<BlurbOption> BuildBlurbOptions(string text, BookProject? project, IReadOnlyList<string> names)
    {
        var title = string.IsNullOrWhiteSpace(project?.Metadata.Title)
            ? "this story"
            : project!.Metadata.Title.Trim();

        var paragraphs = text
            .Split(["\n\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Replace('\n', ' ').Trim())
            .Where(p =>
                p.Length >= 50 &&
                !SectionHeadingRegex().IsMatch(p) &&
                !p.Contains("PROVENANCE", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains("Doctrine Export", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains("{\"", StringComparison.Ordinal) &&
                (p.Contains('.') || p.Contains('?') || p.Contains('!')))
            .ToList();

        var openingHook = paragraphs.FirstOrDefault() ?? "Every quiet place keeps a secret waiting for the right person to notice.";
        if (openingHook.Length > 210)
        {
            openingHook = openingHook[..207].TrimEnd() + "...";
        }

        var secondBeat = paragraphs.Count > 1 ? paragraphs[1] : string.Empty;
        if (secondBeat.Length > 180)
        {
            secondBeat = secondBeat[..177].TrimEnd() + "...";
        }

        var castMention = names.Count > 0
            ? $"Following {string.Join(" and ", names.Take(2))}, "
            : string.Empty;

        var warm = $"<p><strong>{openingHook}</strong></p><p>{castMention}<em>{title}</em> invites readers into a richly drawn, human-written tale full of heart, atmosphere, and unforgettable moments.</p>";
        var hook = $"<p><em>{openingHook}</em></p><p>{(string.IsNullOrWhiteSpace(secondBeat) ? "Nothing is quite as settled as it seems — and once the first thread pulls loose, there is no turning back." : secondBeat)}</p><p>Discover <strong>{title}</strong> today.</p>";
        var concise = $"<p><strong>{title}</strong>: {openingHook}</p><p>A compelling, independently crafted read built for readers who love vivid character work and a satisfying finish.</p>";

        return
        [
            new("warm", "Warm & Reader-Friendly", warm),
            new("hook", "Dramatic Story Hook", hook),
            new("concise", "Crisp & Direct KDP Blurb", concise)
        ];
    }

    [GeneratedRegex(@"^(?:chapter\s+(?:\d+|[ivxlcdm]+|\w+)|prologue|epilogue|foreword|introduction|afterword|part\s+(?:\d+|[ivxlcdm]+|\w+)|section\s+\w+|acknowledg\w*|author'?s\s+note|dedication|about\s+the\s+author|[IVXLCDM]{1,5}\.\s+\S|\[PAGE BREAK\])\b", RegexOptions.IgnoreCase)]
    private static partial Regex SectionHeadingRegex();

    [GeneratedRegex(@"^(?:[IVXLCDM]{1,6}|\d{1,3}\.\s+[A-Z][^\n]{2,70})$")]
    private static partial Regex StandaloneRomanOrNumberedHeadingRx();

    [GeneratedRegex(@"^(?:written\s+by|by|author\s*:)\s+([A-Z][a-zA-Z'\.\-]+(?:\s+[A-Z][a-zA-Z'\.\-]+){0,3})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorByLineRx();

    [GeneratedRegex(@"^copyright\s*(?:©|\(c\))?\s*\d{4}\s+(?:by\s+)?([A-Z][a-zA-Z'\.\-]+(?:\s+[A-Z][a-zA-Z'\.\-]+){1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyrightAuthorRx();

    [GeneratedRegex(@"^(?:user|admin|administrator|owner|hp|dell|asus|lenovo|acer|microsoft|windows|author|pc|laptop)$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericAuthorNoiseRx();

    [GeneratedRegex(@"^[""“‘']?\s*(?:No|Yes|Wait|Well|Because|But|And\s+then|Sure|Fine|Right)\s*[,\.!\?]", RegexOptions.IgnoreCase)]
    private static partial Regex OrphanDialogueStartRx();

    [GeneratedRegex(@"(?:\[\s*(?:TODO|FIXME|NOTE|EDIT|CHECK|TK|COMMENT)[^\]]*\]|\b(?:TODO|FIXME|NOTE\s+TO\s+SELF)\s*:[^\n]{0,80}|\[\[[^\]]{2,80}\]\]|\bTK\b)", RegexOptions.IgnoreCase)]
    private static partial Regex StrayAuthorNoteRx();

    [GeneratedRegex(@"\b[a-zA-Z]{4,}\b")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"(?<=[ \t,;:\(\)])[A-Z][a-z]{2,}(?:[ \t]+[A-Z][a-z]{2,})?")]
    private static partial Regex ProperNounRegex();

    [GeneratedRegex(@"\b(?:erotica|explicit\s+sex|pornograph|orgasm|genital|nsfw|bdsm|hentai)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitContentRegex();
}
