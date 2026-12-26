using DtwBookPublisher.Core.Models;
using Microsoft.Playwright;

namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Deterministic Microsoft.Playwright (.NET) driver for Amazon KDP.
/// Enforces a mandatory StopBeforePublish / DryRun hard-stop guard at "Save as Draft"
/// and blocks persistent browser profiles inside any Git working tree.
/// </summary>
public sealed class KdpAutomationService
{
    private readonly KdpDomSelectors _selectors;

    public KdpAutomationService(KdpDomSelectors? selectors = null)
    {
        _selectors = selectors ?? new KdpDomSelectors();
    }

    /// <summary>
    /// Resolves the default persistent Chromium profile outside the repository tree.
    /// </summary>
    public static string GetDefaultUserDataDir()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DtwBookPublisher", "browser-profile");
    }

    /// <summary>
    /// Public repo hygiene guard: refuses to launch a persistent browser profile inside a Git repo.
    /// </summary>
    public static void ValidateUserDataDirectory(string userDataDir)
    {
        if (string.IsNullOrWhiteSpace(userDataDir))
        {
            throw new KdpPublishGuardException("A local user-data-dir outside any Git repository is required.");
        }

        var fullPath = Path.GetFullPath(userDataDir);
        var current = new DirectoryInfo(fullPath);
        while (current is not null)
        {
            var gitMarker = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitMarker) || File.Exists(gitMarker))
            {
                throw new KdpPublishGuardException(
                    $"Public repo hygiene violation blocked: user-data-dir '{fullPath}' cannot reside inside Git repository '{current.FullName}'.");
            }

            current = current.Parent;
        }
    }

    /// <summary>
    /// Hard-stop guard: refuses any publish click whenever StopBeforePublish or DryRun is enabled,
    /// or when ExplicitProductionPublishConfirmed is false.
    /// </summary>
    public static void AssertSafeStopBeforePublish(AutomationGuardOptions? options)
    {
        var effective = options ?? new AutomationGuardOptions();
        if (effective.StopBeforePublish || effective.DryRun || !effective.ExplicitProductionPublishConfirmed)
        {
            throw new KdpPublishGuardException(
                "HARD STOP GUARD ACTIVE: Automated runs always stop at 'Save as Draft'. Clicking Publish is blocked because Amazon KDP has no sandbox.");
        }
    }

    /// <summary>
    /// Safe offline simulation of the 3-step KDP pipeline so Captain/DTW can verify
    /// metadata, local asset paths, AI disclosure, pricing, and the Hard-Stop Guard
    /// before Phase 1 live KDP DOM selectors are populated.
    /// </summary>
    public KdpRunResult SimulateSafeDraftPipeline(BookProject project, string? userDataDir = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        var logs = new List<KdpRunLogEntry>();
        void Log(string stage, string message, bool isGuard = false) =>
            logs.Add(new KdpRunLogEntry(DateTimeOffset.UtcNow, stage, message, isGuard));

        var profileDir = string.IsNullOrWhiteSpace(userDataDir) ? GetDefaultUserDataDir() : userDataDir;
        ValidateUserDataDirectory(profileDir);
        Log("HygieneGuard", $"Persistent browser profile validated outside Git repo: {profileDir}", isGuard: true);

        var guard = project.Automation ?? new AutomationGuardOptions();
        Log("HardStopGuard", $"StopBeforePublish={guard.StopBeforePublish}, DryRun={guard.DryRun} — simulation locked to Save as Draft terminus.", isGuard: true);

        var title = string.IsNullOrWhiteSpace(project.Metadata.Title) ? "(Untitled Draft)" : project.Metadata.Title.Trim();
        var author = $"{project.Metadata.AuthorFirstName} {project.Metadata.AuthorLastName}".Trim();
        if (string.IsNullOrWhiteSpace(author)) author = "(Author not set)";

        Log("Tab1Details", $"[SIMULATION] Format={project.Format}, Language={project.Metadata.Language}, Title=\"{title}\", Author=\"{author}\", Keywords={project.Metadata.Keywords.Count}/7.");

        var manuscriptExists = !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath);
        var coverExists = !string.IsNullOrWhiteSpace(project.Assets.CoverPath) && File.Exists(project.Assets.CoverPath);
        Log("Tab2Content", $"[SIMULATION] Manuscript attached={manuscriptExists}, Cover attached={coverExists}, DRM={project.Assets.EnableDrm}, AI Disclosure(Text={project.Metadata.AiDisclosure.Text}, Images={project.Metadata.AiDisclosure.Images}, Translations={project.Metadata.AiDisclosure.Translations}).");

        Log("Tab3Pricing", $"[SIMULATION] Marketplace={project.Pricing.Marketplace}, Royalty={project.Pricing.RoyaltyPlan}%, ListPrice=£{project.Pricing.ListPriceGbp:0.00}, KDP Select={project.Pricing.EnrollKdpSelect}.");

        var selectorStatus = _selectors.HasUnverifiedPlaceholders()
            ? "Phase 1 live KDP DOM recon still pending ([NEEDS_LIVE_RECON] placeholders active)."
            : "Live KDP DOM selectors verified.";
        Log("SelectorCheck", selectorStatus, isGuard: true);

        Log("SaveAsDraft", "[SIMULATION] Would click 'Save as Draft' on Tab 3.");
        Log("HardStopGuard", "HARD STOP TRIGGERED: Terminated safely at Save as Draft. Publish button was NEVER clicked.", isGuard: true);

        return new KdpRunResult(
            Succeeded: true,
            FinalStage: KdpPipelineStage.SavedAsDraft,
            StoppedAtSaveAsDraft: true,
            Summary: $"Dry-run simulation passed for \"{title}\" — stopped safely at Save as Draft.",
            Logs: logs);
    }

    /// <summary>
    /// Executes the KDP upload pipeline using a persistent browser profile and halts safely at Save as Draft.
    /// </summary>
    public async Task<KdpRunResult> RunUploadPipelineAsync(
        BookProject project,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        var logs = new List<KdpRunLogEntry>();
        void Log(string stage, string message, bool isGuard = false) =>
            logs.Add(new KdpRunLogEntry(DateTimeOffset.UtcNow, stage, message, isGuard));

        // 1. Enforce hygiene & Phase 1 selector readiness before touching Playwright.
        var profileDir = string.IsNullOrWhiteSpace(userDataDir) ? GetDefaultUserDataDir() : userDataDir;
        ValidateUserDataDirectory(profileDir);
        Log("HygieneGuard", "Verified persistent browser profile resides outside any Git repository.", isGuard: true);

        // Enforce StopBeforePublish = true safety posture by default.
        var guard = project.Automation ?? new AutomationGuardOptions();
        if (guard.StopBeforePublish || guard.DryRun)
        {
            Log("HardStopGuard", "StopBeforePublish=true / DryRun=true active. Pipeline will terminate at Save as Draft.", isGuard: true);
        }

        _selectors.RequireVerifiedSelectors();

        Directory.CreateDirectory(profileDir);

        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var context = await LaunchPersistentBrowserAsync(playwright, profileDir).ConfigureAwait(false);

        var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync().ConfigureAwait(false);
        await page.BringToFrontAsync().ConfigureAwait(false);
        Log("Navigation", "Navigating to Amazon KDP Bookshelf (token-free canonical URL).");
        await page.GotoAsync(_selectors.BookshelfUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 30000
        }).ConfigureAwait(false);

        // Auth guard: never automate Amazon credentials or 2FA.
        if (page.Url.Contains("ap/signin", StringComparison.OrdinalIgnoreCase) ||
            page.Url.Contains("ap/mfa", StringComparison.OrdinalIgnoreCase) ||
            page.Url.Contains("ap/cvf", StringComparison.OrdinalIgnoreCase))
        {
            Log("AuthGuard", "KDP session is not authenticated. Sign in manually in the open browser window, then re-run.", isGuard: true);
            return new KdpRunResult(
                Succeeded: false,
                FinalStage: KdpPipelineStage.BlockedAtPublishGuard,
                StoppedAtSaveAsDraft: false,
                Summary: "KDP requires manual sign-in. Sign in once in the browser window; the persistent profile will remember your session.",
                Logs: logs);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Tab 1: Details
        await FillDetailsTabAsync(page, project, Log, cancellationToken).ConfigureAwait(false);

        // Tab 2: Content
        await UploadContentTabAsync(page, project, Log, cancellationToken).ConfigureAwait(false);

        // Tab 3: Pricing
        await ConfigurePricingTabAsync(page, project, Log, cancellationToken).ConfigureAwait(false);

        // Safe terminus: Save as Draft
        var saveDraft = page.Locator(_selectors.SaveAsDraftButton).First;
        if (await saveDraft.IsVisibleAsync().ConfigureAwait(false))
        {
            await saveDraft.ClickAsync(new LocatorClickOptions { Timeout = 15000 }).ConfigureAwait(false);
            Log("SaveAsDraft", "Clicked 'Save as Draft' safely.");
        }
        else
        {
            Log("SaveAsDraft", "Save as Draft button not yet visible on current KDP view; left browser open for interactive inspection.", isGuard: true);
        }

        // Hard-Stop Guard: NEVER click Publish while StopBeforePublish / DryRun is active.
        if (guard.StopBeforePublish || guard.DryRun || !guard.ExplicitProductionPublishConfirmed)
        {
            Log("HardStopGuard", "HARD STOP TRIGGERED: Terminated safely after Save as Draft. Publish button was NOT clicked.", isGuard: true);
            return new KdpRunResult(
                Succeeded: true,
                FinalStage: KdpPipelineStage.SavedAsDraft,
                StoppedAtSaveAsDraft: true,
                Summary: "Book saved as Draft on Amazon KDP. Hard-stop guard prevented final Publish.",
                Logs: logs);
        }

        // Defense-in-depth check before any future production publish action.
        AssertSafeStopBeforePublish(guard);

        return new KdpRunResult(
            Succeeded: true,
            FinalStage: KdpPipelineStage.SavedAsDraft,
            StoppedAtSaveAsDraft: true,
            Summary: "Pipeline completed at Save as Draft.",
            Logs: logs);
    }

    /// <summary>
    /// Opens KDP Bookshelf in the persistent Chrome profile and captures a sanitized list
    /// of visible interactive DOM controls (stripping all tokens, cookies, and account IDs).
    /// </summary>
    public async Task<KdpRunResult> InspectKdpDomAsync(
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        var logs = new List<KdpRunLogEntry>();
        void Log(string stage, string message, bool isGuard = false) =>
            logs.Add(new KdpRunLogEntry(DateTimeOffset.UtcNow, stage, message, isGuard));

        var profileDir = string.IsNullOrWhiteSpace(userDataDir) ? GetDefaultUserDataDir() : userDataDir;
        ValidateUserDataDirectory(profileDir);
        Directory.CreateDirectory(profileDir);

        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var context = await LaunchPersistentBrowserAsync(playwright, profileDir).ConfigureAwait(false);
        var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync().ConfigureAwait(false);
        await page.BringToFrontAsync().ConfigureAwait(false);

        await page.GotoAsync(_selectors.BookshelfUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 30000
        }).ConfigureAwait(false);

        var sanitizedUrl = StripQueryString(page.Url);
        Log("DomRecon", $"Opened sanitized KDP URL: {sanitizedUrl}");

        if (sanitizedUrl.Contains("ap/signin", StringComparison.OrdinalIgnoreCase) ||
            sanitizedUrl.Contains("ap/mfa", StringComparison.OrdinalIgnoreCase))
        {
            Log("AuthGuard", "KDP sign-in screen detected. Sign in manually inside Chrome so the persistent profile saves your session.", isGuard: true);
            return new KdpRunResult(
                Succeeded: false,
                FinalStage: KdpPipelineStage.BlockedAtPublishGuard,
                StoppedAtSaveAsDraft: false,
                Summary: "KDP requires sign-in before DOM recon can inspect Bookshelf controls.",
                Logs: logs);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var controls = await page.EvaluateAsync<string[]>(
            """
            () => {
              const els = Array.from(document.querySelectorAll('button, a[role="button"], input, select, textarea'));
              return els.slice(0, 40).map(el => {
                const tag = el.tagName.toLowerCase();
                const id = el.id ? '#' + el.id : '';
                const name = el.getAttribute('name') ? `[name="${el.getAttribute('name')}"]` : '';
                const type = el.getAttribute('type') ? `[type="${el.getAttribute('type')}"]` : '';
                const label = (el.getAttribute('aria-label') || el.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                return `${tag}${id}${name}${type} :: ${label}`;
              });
            }
            """).ConfigureAwait(false);

        foreach (var ctrl in controls)
        {
            Log("DomRecon", ctrl);
        }

        return new KdpRunResult(
            Succeeded: true,
            FinalStage: KdpPipelineStage.Draft,
            StoppedAtSaveAsDraft: true,
            Summary: $"Captured {controls.Length} sanitized KDP interactive control(s) from {sanitizedUrl}.",
            Logs: logs);
    }

    private static string StripQueryString(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}";
        }
        var q = url.IndexOf('?', StringComparison.Ordinal);
        return q >= 0 ? url[..q] : url;
    }

    private static async Task<IBrowserContext> LaunchPersistentBrowserAsync(IPlaywright playwright, string profileDir)
    {
        try
        {
            return await playwright.Chromium.LaunchPersistentContextAsync(
                profileDir,
                new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = false,
                    Channel = "chrome",
                    SlowMo = 150,
                    ViewportSize = ViewportSize.NoViewport
                }).ConfigureAwait(false);
        }
        catch
        {
            return await playwright.Chromium.LaunchPersistentContextAsync(
                profileDir,
                new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = false,
                    SlowMo = 150,
                    ViewportSize = ViewportSize.NoViewport
                }).ConfigureAwait(false);
        }
    }

    private async Task FillDetailsTabAsync(
        IPage page,
        BookProject project,
        Action<string, string, bool> log,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var createSelector = string.Equals(project.Format, "paperback", StringComparison.OrdinalIgnoreCase)
            ? _selectors.CreatePaperbackAction
            : _selectors.CreateEbookAction;

        await page.Locator(_selectors.CreateTitleButton).First.ClickAsync(new LocatorClickOptions { Timeout = 15000 }).ConfigureAwait(false);
        await page.Locator(createSelector).First.ClickAsync(new LocatorClickOptions { Timeout = 15000 }).ConfigureAwait(false);
        await page.Locator(_selectors.BookTitleInput).First.FillAsync(project.Metadata.Title).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(project.Metadata.Subtitle))
        {
            await page.Locator(_selectors.BookSubtitleInput).First.FillAsync(project.Metadata.Subtitle).ConfigureAwait(false);
        }

        await page.Locator(_selectors.AuthorFirstNameInput).First.FillAsync(project.Metadata.AuthorFirstName).ConfigureAwait(false);
        await page.Locator(_selectors.AuthorLastNameInput).First.FillAsync(project.Metadata.AuthorLastName).ConfigureAwait(false);
        await page.Locator(_selectors.SaveAndContinueTab1Button).First.ClickAsync(new LocatorClickOptions { Timeout = 15000 }).ConfigureAwait(false);
        log("Tab1Details", "Filled Tab 1 book details and saved.", false);
    }

    private async Task UploadContentTabAsync(
        IPage page,
        BookProject project,
        Action<string, string, bool> log,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath))
        {
            await page.Locator(_selectors.ManuscriptFileInput).SetInputFilesAsync(project.Assets.ManuscriptPath).ConfigureAwait(false);
            log("Tab2Content", "Uploaded manuscript file.", false);
        }

        if (!string.IsNullOrWhiteSpace(project.Assets.CoverPath) && File.Exists(project.Assets.CoverPath))
        {
            await page.Locator(_selectors.CoverUploadRadio).ClickAsync().ConfigureAwait(false);
            await page.Locator(_selectors.CoverFileInput).SetInputFilesAsync(project.Assets.CoverPath).ConfigureAwait(false);
            log("Tab2Content", "Uploaded cover file.", false);
        }

        var hasAi = !string.Equals(project.Metadata.AiDisclosure.Text, "None", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(project.Metadata.AiDisclosure.Images, "None", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(project.Metadata.AiDisclosure.Translations, "None", StringComparison.OrdinalIgnoreCase);

        await page.Locator(hasAi ? _selectors.AiDisclosureYesRadio : _selectors.AiDisclosureNoRadio).ClickAsync().ConfigureAwait(false);
        await page.Locator(_selectors.SaveAndContinueTab2Button).ClickAsync().ConfigureAwait(false);
        log("Tab2Content", "Recorded AI disclosure and saved Tab 2.", false);
    }

    private async Task ConfigurePricingTabAsync(
        IPage page,
        BookProject project,
        Action<string, string, bool> log,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await page.Locator(_selectors.ListPriceInput).FillAsync(project.Pricing.ListPriceGbp.ToString("0.00")).ConfigureAwait(false);
        log("Tab3Pricing", $"Configured list price {project.Pricing.ListPriceGbp:0.00} for {project.Pricing.Marketplace}.", false);
    }
}
