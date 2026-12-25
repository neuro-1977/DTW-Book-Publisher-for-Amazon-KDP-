namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Selector contract mapped 1:1 to docs/KDP_DOM_MAP.md.
/// Phase 1 live DOM recon replaces [NEEDS_LIVE_RECON] placeholders with verified selectors.
/// </summary>
public sealed class KdpDomSelectors
{
    public const string NeedsLiveRecon = "[NEEDS_LIVE_RECON]";

    public string BookshelfUrl { get; set; } = "https://kdp.amazon.com/en_US/bookshelf";
    public string CreateTitleButton { get; set; } = NeedsLiveRecon;
    public string CreateEbookAction { get; set; } = NeedsLiveRecon;
    public string CreatePaperbackAction { get; set; } = NeedsLiveRecon;

    // Tab 1: Details
    public string BookTitleInput { get; set; } = NeedsLiveRecon;
    public string BookSubtitleInput { get; set; } = NeedsLiveRecon;
    public string AuthorFirstNameInput { get; set; } = NeedsLiveRecon;
    public string AuthorLastNameInput { get; set; } = NeedsLiveRecon;
    public string DescriptionEditor { get; set; } = NeedsLiveRecon;
    public string SaveAndContinueTab1Button { get; set; } = NeedsLiveRecon;

    // Tab 2: Content
    public string ManuscriptFileInput { get; set; } = NeedsLiveRecon;
    public string CoverUploadRadio { get; set; } = NeedsLiveRecon;
    public string CoverFileInput { get; set; } = NeedsLiveRecon;
    public string AiDisclosureYesRadio { get; set; } = NeedsLiveRecon;
    public string AiDisclosureNoRadio { get; set; } = NeedsLiveRecon;
    public string SaveAndContinueTab2Button { get; set; } = NeedsLiveRecon;

    // Tab 3: Pricing & Hard-Stop Terminus
    public string ListPriceInput { get; set; } = NeedsLiveRecon;
    public string SaveAsDraftButton { get; set; } = NeedsLiveRecon;
    public string PublishButton { get; set; } = NeedsLiveRecon;

    public bool HasUnverifiedPlaceholders()
    {
        string[] requiredForDraftRun =
        [
            CreateTitleButton,
            CreateEbookAction,
            BookTitleInput,
            AuthorFirstNameInput,
            AuthorLastNameInput,
            SaveAndContinueTab1Button,
            ManuscriptFileInput,
            CoverFileInput,
            SaveAndContinueTab2Button,
            ListPriceInput,
            SaveAsDraftButton
        ];

        return requiredForDraftRun.Any(selector =>
            string.IsNullOrWhiteSpace(selector) ||
            selector.Contains(NeedsLiveRecon, StringComparison.OrdinalIgnoreCase));
    }

    public void RequireVerifiedSelectors()
    {
        if (HasUnverifiedPlaceholders())
        {
            throw new KdpPublishGuardException(
                "Phase 1 live KDP DOM recon is incomplete. Populate verified selectors in docs/KDP_DOM_MAP.md and KdpDomSelectors before running browser automation.");
        }
    }
}
