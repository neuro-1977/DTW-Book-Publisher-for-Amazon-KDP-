using Microsoft.Playwright;

namespace DtwBookPublisher.Core.Services;

public sealed record GeminiLaunchResult(
    bool Succeeded,
    bool PromptPrefilled,
    string Url,
    string Message);

/// <summary>
/// Opens https://gemini.google.com/ in the app's persistent local browser profile
/// (outside any Git repo) and prefills a prompt into Gemini's composer box so
/// Auntie DTW / Captain can review and hit Send for cover art or editorial advice.
/// </summary>
public sealed class GeminiPartnerService : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowserContext? _context;

    public async Task<GeminiLaunchResult> OpenPartnerAsync(
        string? promptText = null,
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
            if (_context is null || _context.Pages.Count == 0)
            {
                await DisposeContextNoLockAsync().ConfigureAwait(false);
                _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                _context = await _playwright.Chromium.LaunchPersistentContextAsync(
                    profileDir,
                    new BrowserTypeLaunchPersistentContextOptions
                    {
                        Headless = false,
                        Channel = "chrome",
                        ViewportSize = ViewportSize.NoViewport
                    }).ConfigureAwait(false);
            }

            var page = _context.Pages.FirstOrDefault(p =>
                           p.Url.StartsWith("https://gemini.google.com", StringComparison.OrdinalIgnoreCase))
                       ?? _context.Pages.FirstOrDefault()
                       ?? await _context.NewPageAsync().ConfigureAwait(false);

            await page.BringToFrontAsync().ConfigureAwait(false);

            if (!page.Url.StartsWith("https://gemini.google.com", StringComparison.OrdinalIgnoreCase))
            {
                await page.GotoAsync(GeminiPromptCatalog.PartnerUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30000
                }).ConfigureAwait(false);
            }

            var prefilled = false;
            if (!string.IsNullOrWhiteSpace(promptText))
            {
                var composer = page.Locator("rich-textarea div[contenteditable='true'], div[contenteditable='true'][role='textbox'], textarea").First;
                try
                {
                    await composer.WaitForAsync(new LocatorWaitForOptions { Timeout = 6000 }).ConfigureAwait(false);
                    await composer.ClickAsync().ConfigureAwait(false);
                    await composer.FillAsync(promptText).ConfigureAwait(false);
                    prefilled = true;
                }
                catch
                {
                    // User may need to sign into Google first; prompt is also copied to clipboard on the UI side.
                    prefilled = false;
                }
            }

            var message = prefilled
                ? "Opened Gemini partner (https://gemini.google.com/) and prefilled your prompt in the composer. Review and click Send."
                : "Opened Gemini partner (https://gemini.google.com/). Sign in if prompted, then paste your prompt (copied to clipboard).";

            return new GeminiLaunchResult(true, prefilled, page.Url, message);
        }
        catch (Exception ex)
        {
            return new GeminiLaunchResult(
                false,
                false,
                GeminiPromptCatalog.PartnerUrl,
                $"Could not launch Chromium partner window ({ex.Message}). Prompt is copied to clipboard — open https://gemini.google.com/ directly.");
        }
        finally
        {
            _lock.Release();
        }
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
