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
