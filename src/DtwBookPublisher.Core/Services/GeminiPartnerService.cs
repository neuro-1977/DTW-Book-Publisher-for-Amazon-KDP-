using Microsoft.Playwright;

namespace DtwBookPublisher.Core.Services;

public sealed record GeminiLaunchResult(
    bool Succeeded,
    bool PromptPrefilled,
    string Url,
    string Message);

/// <summary>
/// Opens https://gemini.google.com/ in the app's shared persistent browser session
/// and prefills a prompt into Gemini's composer box so Auntie DTW / Captain can review and send.
/// </summary>
public sealed class GeminiPartnerService
{
    private readonly PersistentBrowserSession _browserSession;

    public GeminiPartnerService(PersistentBrowserSession browserSession)
    {
        _browserSession = browserSession;
    }

    public async Task<GeminiLaunchResult> OpenPartnerAsync(
        string? promptText = null,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var page = await _browserSession.GetOrOpenTabAsync(
                "https://gemini.google.com",
                GeminiPromptCatalog.PartnerUrl,
                userDataDir,
                cancellationToken).ConfigureAwait(false);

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
    }
}
