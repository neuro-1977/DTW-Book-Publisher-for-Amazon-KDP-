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

    /// <summary>
    /// Resilient Amazon KDP selector defaults using semantic ARIA/text/name fallbacks.
    /// Safe for interactive runs under StopBeforePublish=true (always stops at Save as Draft).
    /// </summary>
    public static KdpDomSelectors CreateDefaultLiveSelectors() => new()
    {
        BookshelfUrl = "https://kdp.amazon.com/en_US/bookshelf",
        CreateTitleButton = "#create-title-button, button:has-text('Create'), a:has-text('Create')",
        CreateEbookAction = "#create-digital-title-button, button:has-text('Create eBook'), a:has-text('Create eBook')",
        CreatePaperbackAction = "#create-paperback-title-button, button:has-text('Create paperback'), a:has-text('Create paperback')",

        // Tab 1: Details
        BookTitleInput = "#data-title, #data-print-book-title, input[name*='title' i], input[aria-label*='Book title' i]",
        BookSubtitleInput = "#data-subtitle, #data-print-book-subtitle, input[name*='subtitle' i]",
        AuthorFirstNameInput = "#data-primary-author-first-name, #data-print-book-primary-author-first-name, input[name*='firstName' i]",
        AuthorLastNameInput = "#data-primary-author-last-name, #data-print-book-primary-author-last-name, input[name*='lastName' i]",
        DescriptionEditor = "div[contenteditable='true'], textarea[name*='description' i]",
        SaveAndContinueTab1Button = "#save-and-continue-announce, button:has-text('Save and Continue')",

        // Tab 2: Content
        ManuscriptFileInput = "#data-assets-interior-file-upload-AjaxInput, #data-print-book-publisher-interior-file-upload-AjaxInput, input[type='file'][accept*='doc'], input[type='file']",
        CoverUploadRadio = "#data-assets-cover-choice-upload, input[type='radio'][value*='UPLOAD' i], label:has-text('Upload a cover you already have')",
        CoverFileInput = "#data-assets-cover-file-upload-AjaxInput, input[type='file'][accept*='image'], input[type='file'][accept*='jpg']",
        AiDisclosureYesRadio = "input[type='radio'][name*='ai' i][value*='YES' i], label:has-text('Yes')",
        AiDisclosureNoRadio = "input[type='radio'][name*='ai' i][value*='NO' i], label:has-text('No')",
        SaveAndContinueTab2Button = "#save-and-continue-announce, button:has-text('Save and Continue')",

        // Tab 3: Pricing & Hard-Stop Terminus
        ListPriceInput = "input[name*='price' i], input[aria-label*='List price' i], input[id*='price' i]",
        SaveAsDraftButton = "#save-announce, button:has-text('Save as Draft')",
        PublishButton = "#save-and-publish-announce, button:has-text('Publish Your Kindle eBook'), button:has-text('Publish Your Paperback')"
    };
}
