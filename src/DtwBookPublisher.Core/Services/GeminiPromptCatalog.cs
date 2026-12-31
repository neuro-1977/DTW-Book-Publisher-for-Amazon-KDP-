using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record PromptCatalogItem(
    string Id,
    string Category,
    string Title,
    string Summary,
    string Template,
    bool RequiresExcerpt = false);

/// <summary>
/// Curated warmup, editorial suggestion, and cover-art prompt catalog for
/// Gemini (https://gemini.google.com/) as DTW Book Publisher's browser partner.
/// Strictly preserves human authorship: advisory feedback and visual asset support only.
/// </summary>
public static class GeminiPromptCatalog
{
    public const string PartnerUrl = "https://gemini.google.com/";

    public static IReadOnlyList<PromptCatalogItem> GetAll() =>
    [
        new(
            Id: "editorial-warmup",
            Category: "Warmup",
            Title: "Editorial Partner Warmup (Preserve Human Voice)",
            Summary: "Grounds a new Gemini chat as a warm, constructive continuity editor who never ghostwrites.",
            Template:
"""
You are my advisory editorial partner for my self-written book "{{TITLE}}"{{SUBTITLE_LINE}} by {{AUTHOR}} (Format: {{FORMAT}}).

STRICT AUTHORSHIP RULES:
1. I write 100% of the prose myself. Never rewrite whole chapters or replace my personal voice.
2. Focus on continuity checks, plot holes, timeline slips, character consistency, pacing notes, and clear, encouraging suggestions.
3. When you spot an issue, quote the brief phrase, explain why it feels off, and offer 1–2 concise options I can adapt in my own words.

Book summary / blurb so far:
{{BLURB}}

Keywords / themes: {{KEYWORDS}}

Please confirm you are warmed up and ready to review chapters or answer editorial questions under these rules.
"""),
        new(
            Id: "cover-art-warmup",
            Category: "Warmup",
            Title: "Cover Art Director Warmup (Amazon KDP Specs)",
            Summary: "Warms up Gemini for Amazon KDP portrait cover composition, mood, and genre alignment.",
            Template:
"""
You are my cover art director for my self-published Amazon KDP {{FORMAT}} titled "{{TITLE}}"{{SUBTITLE_LINE}} by {{AUTHOR}}.

DESIGN GUIDELINES:
- Portrait book-cover orientation (Amazon KDP eBook ratio 1:1.6, e.g., 1600x2560).
- Clear focal imagery that reads well even at small Amazon storefront thumbnail size.
- Leave clean, uncluttered breathing room near the top for the title and near the bottom for the author name.
- Match the emotional tone of the story below.

Story blurb:
{{BLURB}}

Themes / keywords: {{KEYWORDS}}

Please confirm you understand the brief and suggest 3 visual directions we can generate as cover art.
"""),
        new(
            Id: "continuity-check",
            Category: "Editorial",
            Title: "Chapter Continuity & Plot-Hole Check",
            Summary: "Checks pasted chapter text for character, timeline, location, or logic slips.",
            RequiresExcerpt: true,
            Template:
"""
Please perform a read-only continuity and logic check on this excerpt from "{{TITLE}}" by {{AUTHOR}}.

Do NOT rewrite my prose. Instead, list:
1. Any continuity or factual contradictions (characters, names, timeline, objects, locations).
2. Any moments where a reader might get confused about who is speaking or what just happened.
3. One thing that is working really well in this passage.

Excerpt / chapter notes:
{{EXCERPT}}
"""),
        new(
            Id: "pacing-clarity",
            Category: "Editorial",
            Title: "Pacing, Flow & Dialogue Suggestions",
            Summary: "Flags slow stretches or awkward dialogue with short, voice-preserving suggestions.",
            RequiresExcerpt: true,
            Template:
"""
Please review this excerpt from "{{TITLE}}" for pacing, clarity, and natural dialogue.
Keep my writing style intact — give bullet-point editorial suggestions only (no full rewrites).

Excerpt:
{{EXCERPT}}
"""),
        new(
            Id: "blurb-polish",
            Category: "Editorial",
            Title: "KDP Blurb & 7 Amazon Keywords",
            Summary: "Suggests 3 compelling Amazon KDP blurb variations and 7 high-relevance search keywords.",
            Template:
"""
Help me polish the Amazon KDP listing copy for "{{TITLE}}"{{SUBTITLE_LINE}} by {{AUTHOR}} ({{FORMAT}}).

Current draft blurb:
{{BLURB}}

Current keywords: {{KEYWORDS}}
Additional story notes:
{{EXCERPT}}

Please provide:
1. Three punchy Amazon KDP book-description options (short hook + stakes + warm closing line).
2. Seven strong Amazon KDP search keyword phrases (each under 50 characters, no trademarked names).
3. Top 3 recommended Amazon KDP categories.
"""),
        new(
            Id: "cover-concept-main",
            Category: "Cover Art",
            Title: "Generate Full KDP Cover Art Concept",
            Summary: "Creates a vertical Amazon KDP book cover image prompt from your title, blurb, and scene notes.",
            Template:
"""
Generate a vertical portrait book cover illustration (2:3 / KDP eBook proportions) for "{{TITLE}}"{{SUBTITLE_LINE}} by {{AUTHOR}}.

Story mood & blurb:
{{BLURB}}

Key themes: {{KEYWORDS}}
Visual scene / art direction notes:
{{EXCERPT}}

Style requirements:
- Rich, atmospheric, high-contrast focal artwork that looks striking at both full size and small Amazon thumbnail size.
- Crisp professional publishing quality, warm cinematic lighting.
- Keep the upper third and lower edge clean and uncluttered so book title and author typography sit legibly.
"""),
        new(
            Id: "cover-clean-artwork",
            Category: "Cover Art",
            Title: "Generate Text-Free Cover Illustration",
            Summary: "Requests pure text-free vertical artwork so you can overlay crisp typography cleanly.",
            Template:
"""
Generate a vertical portrait book cover illustration with NO text, NO letters, and NO watermarks anywhere in the image.

Book inspiration: "{{TITLE}}" — {{BLURB}}
Themes: {{KEYWORDS}}
Specific visual details to include:
{{EXCERPT}}

Composition:
- Portrait book-cover aspect ratio (2:3).
- Strong central focal subject with generous calm negative space at the top and bottom for later title and author placement.
- High-craft painted editorial illustration style.
"""),
        new(
            Id: "chapter-vignette",
            Category: "Cover Art",
            Title: "Chapter Header Vignette Illustration",
            Summary: "Generates a small tasteful ink/sepia vignette suitable for chapter headings inside the book.",
            Template:
"""
Generate a clean, minimalist black-and-white fine-line ink vignette illustration suitable for a book chapter header inside "{{TITLE}}".

Motif / scene inspiration:
{{EXCERPT}}

Requirements:
- Simple horizontal ornament on a pure white background, no text, crisp high-contrast ink lines that print cleanly on Kindle e-ink and paperback paper.
""")
    ];

    public static string Render(string promptId, BookProject? project, string? excerpt = null)
    {
        var item = GetAll().FirstOrDefault(p => string.Equals(p.Id, promptId, StringComparison.OrdinalIgnoreCase))
            ?? GetAll()[0];

        var title = string.IsNullOrWhiteSpace(project?.Metadata.Title)
            ? "(Your Book Title)"
            : project!.Metadata.Title.Trim();

        var subtitle = project?.Metadata.Subtitle?.Trim();
        var subtitleLine = string.IsNullOrWhiteSpace(subtitle) ? string.Empty : $" — {subtitle}";

        var author = $"{project?.Metadata.AuthorFirstName} {project?.Metadata.AuthorLastName}".Trim();
        if (string.IsNullOrWhiteSpace(author)) author = "the author";

        var format = string.Equals(project?.Format, "paperback", StringComparison.OrdinalIgnoreCase)
            ? "Paperback"
            : "Kindle eBook";

        var blurb = string.IsNullOrWhiteSpace(project?.Metadata.DescriptionHtml)
            ? "(Add your book blurb in Tab 1 Details to personalize this automatically.)"
            : project!.Metadata.DescriptionHtml.Trim();

        var keywords = project?.Metadata.Keywords is { Count: > 0 } kw
            ? string.Join(", ", kw)
            : "(No keywords set yet)";

        var sceneText = string.IsNullOrWhiteSpace(excerpt)
            ? "(Paste a chapter excerpt or describe the cover scene here.)"
            : excerpt.Trim();

        var storyBibleBlock = BuildStoryBibleSummary(project);

        var rendered = item.Template
            .Replace("{{TITLE}}", title, StringComparison.Ordinal)
            .Replace("{{SUBTITLE_LINE}}", subtitleLine, StringComparison.Ordinal)
            .Replace("{{AUTHOR}}", author, StringComparison.Ordinal)
            .Replace("{{FORMAT}}", format, StringComparison.Ordinal)
            .Replace("{{BLURB}}", blurb, StringComparison.Ordinal)
            .Replace("{{KEYWORDS}}", keywords, StringComparison.Ordinal)
            .Replace("{{EXCERPT}}", sceneText, StringComparison.Ordinal)
            .Trim();

        return string.IsNullOrWhiteSpace(storyBibleBlock)
            ? rendered
            : $"{rendered}\n\n{storyBibleBlock}";
    }

    private static string BuildStoryBibleSummary(BookProject? project)
    {
        if (project?.StoryBible is not { Count: > 0 } entries) return string.Empty;
        var lines = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Name))
            .Take(20)
            .Select(e =>
                $"- [{e.Kind}] {e.Name.Trim()}" +
                (string.IsNullOrWhiteSpace(e.Role) ? "" : $" ({e.Role.Trim()})") +
                (string.IsNullOrWhiteSpace(e.Disposition) ? "" : $" — {e.Disposition.Trim()}") +
                (string.IsNullOrWhiteSpace(e.Notes) ? "" : $": {e.Notes.Trim()}"));
        var joined = string.Join("\n", lines);
        return string.IsNullOrWhiteSpace(joined) ? string.Empty : $"CAST & CONTINUITY (Backstory Reference):\n{joined}";
    }

    /// <summary>
    /// Builds a focused inline editorial prompt for a highlighted passage inside the Manuscript Editor.
    /// </summary>
    public static string RenderInlineEditPrompt(
        string mode,
        string selectedText,
        BookProject? project,
        string? surroundingContext = null)
    {
        var title = string.IsNullOrWhiteSpace(project?.Metadata.Title)
            ? "my manuscript"
            : $"\"{project!.Metadata.Title.Trim()}\"";

        var author = $"{project?.Metadata.AuthorFirstName} {project?.Metadata.AuthorLastName}".Trim();
        var authorClause = string.IsNullOrWhiteSpace(author) ? string.Empty : $" by {author}";
        var snippet = (selectedText ?? string.Empty).Trim();
        var contextBlock = string.IsNullOrWhiteSpace(surroundingContext)
            ? string.Empty
            : $"\n\nSurrounding context (for continuity only — do not rewrite this part):\n{surroundingContext.Trim()}";
        var bibleSummary = BuildStoryBibleSummary(project);
        var bibleBlock = string.IsNullOrWhiteSpace(bibleSummary) ? string.Empty : $"\n\n{bibleSummary}";

        return (mode ?? "rewrite").Trim().ToLowerInvariant() switch
        {
            "continuity" =>
$"""
Please run a quick continuity and clarity check on this highlighted passage from {title}{authorClause}.
Keep my personal voice intact. Flag any contradictions, unclear pronouns, or awkward transitions, and suggest brief fixes.

Highlighted passage:
{snippet}{contextBlock}{bibleBlock}
""".Trim(),

            "flow" =>
$"""
Please help tighten the pacing, rhythm, and dialogue flow of this highlighted passage from {title}{authorClause}.
Preserve my voice and meaning — offer 2 concise polished options and explain briefly what improved.

Highlighted passage:
{snippet}{contextBlock}{bibleBlock}
""".Trim(),

            _ =>
$"""
Help me rewrite this highlighted passage from {title}{authorClause}.
Keep my personal voice and intent intact — give me 3 distinct alternative phrasings (one subtle polish, one clearer/tighter, one slightly more vivid) so I can choose or adapt my favourite.

Highlighted passage:
{snippet}{contextBlock}{bibleBlock}
""".Trim()
        };
    }

    /// <summary>
    /// Builds an author-respecting, structured PATCH_OPS review prompt for a single chapter,
    /// injecting AuthorCraftMemory (UK/US spelling, intentional dialect/names) and Cast & Continuity
    /// so the browser AI returns calm, surgical, one-click suggestion cards instead of essays.
    /// </summary>
    public static string RenderStructuredPatchReviewPrompt(
        BookProject? project,
        string chapterHeading,
        string chapterText)
    {
        var title = string.IsNullOrWhiteSpace(project?.Metadata.Title)
            ? "(Untitled Book)"
            : project!.Metadata.Title.Trim();
        var craft = project?.CraftPreferences ?? new AuthorCraftMemory();
        var spellingRule = string.Equals(craft.SpellingVariant, "US", StringComparison.OrdinalIgnoreCase)
            ? "Use American English spelling (color, organize, traveled)."
            : "Use British English spelling (colour, organise, travelled). NEVER flag UK spelling as a typo.";
        var intentionalBlock = craft.IntentionalWords is { Count: > 0 }
            ? $"Intentional words / dialect / character names NEVER to 'correct': {string.Join(", ", craft.IntentionalWords)}."
            : string.Empty;
        var styleBlock = string.IsNullOrWhiteSpace(craft.StyleNotes)
            ? string.Empty
            : $"Author style preferences: {craft.StyleNotes.Trim()}";
        var bibleSummary = BuildStoryBibleSummary(project);
        var excerpt = (chapterText ?? string.Empty).Trim();
        if (excerpt.Length > 12000) excerpt = excerpt[..12000] + "\n...[chapter continues]";

        return
$$"""
You are a calm, respectful copy-editor reviewing "{{chapterHeading}}" from the self-written book "{{title}}".

NON-NEGOTIABLE AUTHORSHIP RULES:
1. The human author owns 100% of the prose and voice. NEVER rewrite whole paragraphs or invent plot changes.
2. {{spellingRule}}
{{intentionalBlock}}
{{styleBlock}}
3. Emit ONLY high-value, surgical suggestions (typos, continuity slips, unclear pronouns, awkward phrasing). Maximum 8 items. If the chapter reads cleanly, emit VERDICT: APPROVED and zero PATCH_OPS.

OUTPUT FORMAT (REQUIRED — follow this exact structure):
VERDICT: APPROVED | SUGGESTIONS
PATCH_OPS:
- OP: REPLACE | DELETE | INSERT_AFTER
  ANCHOR: "<exact verbatim 6-12 word quote copied from the chapter>"
  SUGGESTION: "<exact suggested replacement wording, or leave empty for DELETE>"
  REASON: "<typo | continuity | clarity | pacing>"

{{bibleSummary}}

CHAPTER TEXT ({{chapterHeading}}):
{{excerpt}}
""".Trim();
    }

    /// <summary>
    /// Builds a comprehensive Final Editorial Pass prompt before Amazon KDP draft submission.
    /// </summary>
    public static string RenderFinalEditorialPassPrompt(BookProject? project, string? manuscriptText)
    {
        var title = string.IsNullOrWhiteSpace(project?.Metadata.Title)
            ? "(Untitled Book)"
            : project!.Metadata.Title.Trim();
        var author = $"{project?.Metadata.AuthorFirstName} {project?.Metadata.AuthorLastName}".Trim();
        var authorLine = string.IsNullOrWhiteSpace(author) ? "the author" : author;
        var blurb = string.IsNullOrWhiteSpace(project?.Metadata.DescriptionHtml)
            ? "(No blurb drafted yet)"
            : project!.Metadata.DescriptionHtml.Trim();
        var keywords = project?.Metadata.Keywords is { Count: > 0 } kw
            ? string.Join(", ", kw)
            : "(None)";

        var text = (manuscriptText ?? string.Empty).Trim();
        var wordCount = ManuscriptService.CountWords(text);
        var opening = text.Length > 1800 ? text[..1800].Trim() + "..." : text;
        var closing = text.Length > 3000 ? text[^1200..].Trim() : string.Empty;
        var bibleSummary = BuildStoryBibleSummary(project);
        var bibleSection = string.IsNullOrWhiteSpace(bibleSummary) ? string.Empty : $"\n\n{bibleSummary}";

        return
$"""
FINAL PRE-SUBMISSION EDITORIAL PASS — "{title}" by {authorLine}

Before I upload this book as a draft to Amazon KDP, please perform a final editorial check (advisory only — keep my personal voice intact):
1. Does the KDP blurb accurately match the tone and promise of the opening? Suggest any quick polish.
2. Are there any continuity, naming, or pacing issues between the opening, closing, and Cast & Continuity notes?
3. Are the 7 keywords and format/pricing ready for Amazon KDP?
4. Give me a clear GO / POLISH FIRST verdict with at most 5 concrete bullet points.

Book Summary:
- Format: {project?.Format ?? "ebook"} | Word Count: {wordCount:N0}
- Keywords: {keywords}
- Blurb:
{blurb}{bibleSection}

Opening Excerpt:
{(string.IsNullOrWhiteSpace(opening) ? "(No manuscript text loaded in editor yet.)" : opening)}
{(string.IsNullOrWhiteSpace(closing) ? string.Empty : $"\n\nClosing Excerpt:\n{closing}")}
""".Trim();
    }
}
