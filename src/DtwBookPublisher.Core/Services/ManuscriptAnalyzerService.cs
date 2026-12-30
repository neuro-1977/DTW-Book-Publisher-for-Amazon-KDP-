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
    AiDisclosureSuggestion? SuggestedAiDisclosure = null);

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

    public static ManuscriptAnalysisResult Analyze(string? content, BookProject? project = null)
    {
        var text = (content ?? string.Empty).Replace("\r\n", "\n").Trim();
        var wordCount = ManuscriptService.CountWords(text);
        var readingMinutes = wordCount == 0 ? 0 : Math.Max(1, (int)Math.Ceiling(wordCount / 225.0));

        var sections = DetectSections(text);
        var keywords = ExtractSuggestedKeywords(text, project);
        var candidateNames = ExtractCandidateProperNouns(text);
        var continuityEntries = BuildContinuityEntries(text, candidateNames);
        var blurbOptions = BuildBlurbOptions(text, project, candidateNames);
        var (explicitDetected, explicitReason) = DetectExplicitContent(text);
        var pricingSuggestion = SuggestPricing(wordCount, project?.Format);
        var aiSuggestion = SuggestAiDisclosure(project);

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
            SuggestedAiDisclosure: aiSuggestion);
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

        var offset = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length is >= 3 and <= 110 && SectionHeadingRegex().IsMatch(trimmed))
            {
                starts.Add((trimmed, offset));
            }
            offset += rawLine.Length + 1;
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

    private static List<StoryBibleEntry> BuildContinuityEntries(string text, IReadOnlyList<string> names)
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

            entries.Add(new StoryBibleEntry
            {
                Id = Guid.NewGuid().ToString(),
                Kind = isLocation ? "Location" : "Character",
                Name = name,
                Role = isLocation
                    ? $"Setting ({mentions} mention{(mentions == 1 ? "" : "s")})"
                    : $"Cast ({mentions} mention{(mentions == 1 ? "" : "s")})",
                Disposition = string.Empty,
                Notes = string.IsNullOrWhiteSpace(firstSentence)
                    ? "Auto-detected from manuscript."
                    : $"First context: \"{firstSentence}.\""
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

    [GeneratedRegex(@"^(chapter\s+\w+|prologue|epilogue|part\s+\w+|section\s+\w+|acknowledg|author'?s\s+note|dedication)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SectionHeadingRegex();

    [GeneratedRegex(@"\b[a-zA-Z]{4,}\b")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"(?<=[\s,;:\(\)])[A-Z][a-z]{2,}(?:\s+[A-Z][a-z]{2,})?")]
    private static partial Regex ProperNounRegex();

    [GeneratedRegex(@"\b(?:erotica|explicit\s+sex|pornograph|orgasm|genital|nsfw|bdsm|hentai)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitContentRegex();
}
