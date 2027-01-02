using System.Text.Json.Serialization;

namespace DtwBookPublisher.Core.Models;

/// <summary>
/// Canonical local book project payload driving the KDP upload pipeline.
/// </summary>
public sealed class BookProject
{
    public string ProjectId { get; set; } = Guid.NewGuid().ToString();
    public string Format { get; set; } = "paperback";
    public BookMetadata Metadata { get; set; } = new();
    public BookAssets Assets { get; set; } = new();
    public PaperbackOptions Paperback { get; set; } = new();
    public BookPricing Pricing { get; set; } = new();
    public AutomationGuardOptions Automation { get; set; } = new();
    public List<StoryBibleEntry> StoryBible { get; set; } = [];
    public List<LivingCastEntry> LivingCast { get; set; } = [];
    public AuthorCraftMemory CraftPreferences { get; set; } = new();
    public List<ChapterRevisionSnapshot> RevisionSnapshots { get; set; } = [];
    public Dictionary<string, CachedChapterReview> ReviewCache { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One-way override sovereignty lock (flat JSON persistence):
    /// Field keys (e.g. "title", "subtitle", "authorFirstName", "authorLastName",
    /// "descriptionHtml", "keywords", "categories") edited or saved by the author
    /// so subsequent re-scans or imports NEVER overwrite manual overrides.
    /// </summary>
    public List<string> UserLockedFields { get; set; } = [];

    /// <summary>
    /// Custom author-edited chapter headings keyed by 0-based section index ("0", "1", ...),
    /// preserved across re-scans when formal chapter markers were absent.
    /// </summary>
    public Dictionary<string, string> CustomChapterHeadings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the manuscript was absorbed via the unstructured draft fallback container.
    /// </summary>
    public bool UnstructuredFallbackActive { get; set; }

    public bool FinalEditorialPassCompleted { get; set; }
    public KdpPipelineStage Stage { get; set; } = KdpPipelineStage.Draft;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AuthorCraftMemory
{
    public string SpellingVariant { get; set; } = "UK"; // "UK" | "US"
    public List<string> IntentionalWords { get; set; } = [];
    public string StyleNotes { get; set; } = string.Empty;
    public string PreferredAiProvider { get; set; } = "auto"; // "auto" | "gemini" | "chatgpt" | "claude"
}

public sealed class LivingCastEntry
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "Character";
    public int TotalMentions { get; set; }
    public List<int> Chapters { get; set; } = [];
    public string PossibleDuplicateOf { get; set; } = string.Empty;
    public string FirstContext { get; set; } = string.Empty;
}

public sealed class ChapterRevisionSnapshot
{
    public string SnapshotId { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string ChapterHeading { get; set; } = "Full Manuscript";
    public string Note { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string ContentHtml { get; set; } = string.Empty;
    public int WordCount { get; set; }
}

public sealed class EditorialPatchOp
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Op { get; set; } = "REPLACE"; // "DELETE" | "REPLACE" | "INSERT_AFTER"
    public string Anchor { get; set; } = string.Empty;
    public string Suggestion { get; set; } = string.Empty;
    public string Reason { get; set; } = "clarity";
    public string Status { get; set; } = "pending"; // "pending" | "applied" | "dismissed"
}

public sealed class CachedChapterReview
{
    public string ChapterKey { get; set; } = string.Empty;
    public string SectionSha256 { get; set; } = string.Empty;
    public string Verdict { get; set; } = "SUGGESTIONS";
    public string Provider { get; set; } = "gemini";
    public DateTimeOffset ReviewedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string RawReply { get; set; } = string.Empty;
    public List<EditorialPatchOp> PatchOps { get; set; } = [];
}

public sealed class PaperbackOptions
{
    public bool UseFreeKdpIsbn { get; set; } = true;
    public string InkAndPaperType { get; set; } = "Black & white interior with cream paper";
    public string TrimSize { get; set; } = "6 x 9 in";
    public string Bleed { get; set; } = "No Bleed";
    public string CoverFinish { get; set; } = "Matte";
}

public sealed class StoryBibleEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Kind { get; set; } = "Character";
    public string Name { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Disposition { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
}

public sealed class BookMetadata
{
    public string Language { get; set; } = "English";
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string AuthorFirstName { get; set; } = string.Empty;
    public string AuthorLastName { get; set; } = string.Empty;
    public string DescriptionHtml { get; set; } = string.Empty;
    public List<string> Keywords { get; set; } = [];
    public List<string> Categories { get; set; } = [];
    public bool AdultContent { get; set; }
    public AiDisclosureSettings AiDisclosure { get; set; } = new();
}

/// <summary>
/// Models Amazon KDP's mandatory AI-generated content declaration.
/// </summary>
public sealed class AiDisclosureSettings
{
    public string Text { get; set; } = "None";
    public string Images { get; set; } = "None";
    public string Translations { get; set; } = "None";
}

public sealed class BookAssets
{
    public string ManuscriptPath { get; set; } = string.Empty;
    public string CoverPath { get; set; } = string.Empty;
    public bool EnableDrm { get; set; }
}

public sealed class BookPricing
{
    public string Marketplace { get; set; } = "amazon.co.uk";
    public string RoyaltyPlan { get; set; } = "70";
    public decimal ListPriceGbp { get; set; } = 8.99m;
    public bool EnrollKdpSelect { get; set; }
}

/// <summary>
/// Safety interlocks ensuring automated test runs never publish live to Amazon KDP.
/// </summary>
public sealed class AutomationGuardOptions
{
    /// <summary>
    /// Hard-stop guard: MUST remain true for all automated test runs.
    /// Pipeline terminates at "Save as Draft" and refuses to click Publish.
    /// </summary>
    public bool StopBeforePublish { get; set; } = true;

    /// <summary>
    /// Dry-run mode flag: defaults to true so no final submission can occur.
    /// </summary>
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// Explicit second-factor confirmation required before Publish could ever be unlocked.
    /// </summary>
    public bool ExplicitProductionPublishConfirmed { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum KdpPipelineStage
{
    Draft,
    AssetsReady,
    DetailsFilled,
    ContentUploaded,
    PricingConfigured,
    SavedAsDraft,
    BlockedAtPublishGuard
}

public sealed record KdpRunLogEntry(
    DateTimeOffset TimestampUtc,
    string Stage,
    string Message,
    bool IsGuardEvent = false);

public sealed record KdpRunResult(
    bool Succeeded,
    KdpPipelineStage FinalStage,
    bool StoppedAtSaveAsDraft,
    string Summary,
    IReadOnlyList<KdpRunLogEntry> Logs);
