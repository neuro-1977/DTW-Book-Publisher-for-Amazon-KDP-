using Microsoft.Playwright;

namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Single owner (Law 5) of the app's persistent Chromium browser profile so
/// Gemini Partner and Amazon KDP automation share one Chrome window in separate tabs
/// without profile-lock conflicts, and the browser stays open for Captain inspection.
/// </summary>
public sealed class PersistentBrowserSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private string? _activeProfileDir;

    public async Task<IPage> GetOrOpenTabAsync(
        string urlPrefix,
        string targetUrl,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        var profileDir = string.IsNullOrWhiteSpace(userDataDir)
            ? KdpAutomationService.GetDefaultUserDataDir()
            : userDataDir;

        KdpAutomationService.ValidateUserDataDirectory(profileDir);
        Directory.CreateDirectory(profileDir);

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var needsLaunch = _context is null
                || !string.Equals(_activeProfileDir, profileDir, StringComparison.OrdinalIgnoreCase)
                || !IsContextAlive(_context);

            if (needsLaunch)
            {
                await DisposeContextNoLockAsync().ConfigureAwait(false);
                _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                _context = await LaunchContextAsync(_playwright, profileDir).ConfigureAwait(false);
                _activeProfileDir = profileDir;
            }

            var existing = _context!.Pages.FirstOrDefault(p =>
                !p.IsClosed && p.Url.StartsWith(urlPrefix, StringComparison.OrdinalIgnoreCase));

            var page = existing;
            if (page is null)
            {
                // Reuse blank initial tab if present; otherwise open a fresh tab so Gemini & KDP coexist cleanly.
                var blankTab = _context.Pages.FirstOrDefault(p =>
                    !p.IsClosed && (string.IsNullOrWhiteSpace(p.Url) || p.Url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)));
                page = blankTab ?? await _context.NewPageAsync().ConfigureAwait(false);
            }

            await page.BringToFrontAsync().ConfigureAwait(false);

            if (!page.Url.StartsWith(urlPrefix, StringComparison.OrdinalIgnoreCase))
            {
                await page.GotoAsync(targetUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30000
                }).ConfigureAwait(false);
            }

            return page;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Warms up 1, 2, or 3 tabs inside the SAME single persistent browser window
    /// according to the user's chosen workflow (never opening separate browsers).
    /// </summary>
    public async Task<(bool Succeeded, int TabsWarmed, string Summary)> WarmupWorkflowTabsAsync(
        string mode,
        string? editorialPrompt,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = (mode ?? "write-1tab").Trim().ToLowerInvariant();

        // Tab 1: Gemini Editorial / Writing Partner
        var geminiPage = await GetOrOpenTabAsync(
            "https://gemini.google.com",
            GeminiPromptCatalog.PartnerUrl,
            userDataDir,
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(editorialPrompt))
        {
            var composer = geminiPage.Locator("rich-textarea div[contenteditable='true'], div[contenteditable='true'][role='textbox'], textarea").First;
            try
            {
                await composer.WaitForAsync(new LocatorWaitForOptions { Timeout = 4500 }).ConfigureAwait(false);
                await composer.ClickAsync().ConfigureAwait(false);
                await composer.FillAsync(editorialPrompt).ConfigureAwait(false);
            }
            catch
            {
                // Sign-in may be required first; leave tab open cleanly.
            }
        }

        var tabsWarmed = 1;

        if (normalized is "publish-2tab" or "studio-3tab")
        {
            await GetOrOpenTabAsync(
                "https://kdp.amazon.com",
                "https://kdp.amazon.com/en_US/bookshelf",
                userDataDir,
                cancellationToken).ConfigureAwait(false);
            tabsWarmed++;
        }

        if (normalized == "studio-3tab" && _context is not null)
        {
            // Open a dedicated second Gemini tab for Cover Art inside the SAME browser window.
            var coverTab = await _context.NewPageAsync().ConfigureAwait(false);
            await coverTab.GotoAsync(GeminiPromptCatalog.PartnerUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30000
            }).ConfigureAwait(false);
            tabsWarmed++;
        }

        await geminiPage.BringToFrontAsync().ConfigureAwait(false);

        var summary = normalized switch
        {
            "publish-2tab" => "Warmed up 2 tabs in one browser window: Gemini Partner + Amazon KDP Bookshelf.",
            "studio-3tab" => "Warmed up 3 tabs in one browser window: Gemini Editorial + Gemini Cover Art + Amazon KDP Bookshelf.",
            _ => "Warmed up 1 tab in one browser window: Gemini Editorial Partner (ready for inline rewrites & continuity)."
        };

        return (true, tabsWarmed, summary);
    }

    private static bool IsContextAlive(IBrowserContext context)
    {
        try
        {
            return context.Pages.Any(p => !p.IsClosed);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<IBrowserContext> LaunchContextAsync(IPlaywright playwright, string profileDir)
    {
        var downloadsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DtwBookPublisher",
            "downloads");
        Directory.CreateDirectory(downloadsDir);

        string?[] channels = ["chrome", "msedge", null];
        Exception? lastError = null;

        foreach (var channel in channels)
        {
            try
            {
                var options = new BrowserTypeLaunchPersistentContextOptions
                {
                    Headless = false,
                    SlowMo = 120,
                    AcceptDownloads = true,
                    DownloadsPath = downloadsDir,
                    ViewportSize = ViewportSize.NoViewport
                };
                if (!string.IsNullOrWhiteSpace(channel))
                {
                    options.Channel = channel;
                }
                return await playwright.Chromium.LaunchPersistentContextAsync(profileDir, options).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            $"No supported Chromium browser (Chrome, Edge, or Playwright Chromium) could be launched: {lastError?.Message}",
            lastError);
    }

    private async Task DisposeContextNoLockAsync()
    {
        if (_context is not null)
        {
            try { await _context.CloseAsync().ConfigureAwait(false); } catch { }
            _context = null;
        }
        if (_playwright is not null)
        {
            try { _playwright.Dispose(); } catch { }
            _playwright = null;
        }
        _activeProfileDir = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeContextNoLockAsync().ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }
}
