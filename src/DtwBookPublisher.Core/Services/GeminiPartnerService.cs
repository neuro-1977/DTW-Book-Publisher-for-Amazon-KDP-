using System.Text.Json;
using System.Text.RegularExpressions;
using DtwBookPublisher.Core.Models;
using Microsoft.Playwright;

namespace DtwBookPublisher.Core.Services;

public sealed record GeminiLaunchResult(
    bool Succeeded,
    bool PromptPrefilled,
    string Url,
    string Message);

public sealed record GeminiCoverCaptureResult(
    bool Succeeded,
    string SavedCoverPath,
    long SizeBytes,
    string Message);

public sealed record GeminiAutofillProposal(
    bool Succeeded,
    bool CapturedFromGemini,
    string Message,
    string SuggestedTitle,
    string SuggestedSubtitle,
    string SuggestedAuthorFirstName,
    string SuggestedAuthorLastName,
    IReadOnlyList<BlurbOption> BlurbOptions,
    IReadOnlyList<string> SuggestedKeywords,
    IReadOnlyList<string> SuggestedCategories,
    IReadOnlyList<StoryBibleEntry> StoryBibleEntries,
    string RawResponse);

/// <summary>
/// Drives https://gemini.google.com/ inside the single shared PersistentBrowserSession:
/// - Prefills prompts on demand
/// - Sends structured manuscript autofill requests, waits for Gemini's live reply in the browser,
///   captures the response text, and parses selectable/editable options for the app UI.
/// </summary>
public sealed partial class GeminiPartnerService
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
                prefilled = await TryFillComposerAsync(page, promptText).ConfigureAwait(false);
            }

            var message = prefilled
                ? "Opened Gemini partner (https://gemini.google.com/) and prefilled your prompt in the composer."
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

    /// <summary>
    /// Sends the attached manuscript excerpts to Gemini, submits automatically, captures Gemini's live reply
    /// from the browser DOM, and parses structured book metadata + 3 selectable blurbs + Story Bible entries.
    /// Falls back cleanly to local deterministic analysis if Gemini is signed out or times out.
    /// </summary>
    public async Task<GeminiAutofillProposal> AskAndCaptureAutofillAsync(
        BookProject project,
        string manuscriptText,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        var localFallback = ManuscriptAnalyzerService.Analyze(manuscriptText, project);
        var prompt = BuildStructuredAutofillPrompt(project, manuscriptText);

        try
        {
            var page = await _browserSession.GetOrOpenTabAsync(
                "https://gemini.google.com",
                GeminiPromptCatalog.PartnerUrl,
                userDataDir,
                cancellationToken).ConfigureAwait(false);

            var responsesLocator = page.Locator("message-content, .model-response-text, model-response");
            var priorCount = await responsesLocator.CountAsync().ConfigureAwait(false);

            var filled = await TryFillComposerAsync(page, prompt).ConfigureAwait(false);
            if (!filled)
            {
                return BuildFallbackProposal(
                    project,
                    localFallback,
                    "Gemini composer was not ready (sign into Gemini once if needed). Loaded instant local manuscript suggestions instead.");
            }

            // Submit the prompt to Gemini
            var sendBtn = page.Locator("button[aria-label*='Send' i], button[data-testid='send-button'], button.send-button").First;
            if (await sendBtn.IsVisibleAsync().ConfigureAwait(false))
            {
                await sendBtn.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
            }
            else
            {
                await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
            }

            // Capture Gemini's response once it appears and stabilizes (bounded 75s timeout)
            var capturedText = await WaitForStableGeminiReplyAsync(page, responsesLocator, priorCount, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(capturedText))
            {
                return BuildFallbackProposal(
                    project,
                    localFallback,
                    "Sent prompt to Gemini, but reply did not finish within timeout. Loaded instant local manuscript suggestions instead.");
            }

            var parsed = ParseAutofillProposal(capturedText, project, localFallback);
            return parsed;
        }
        catch (Exception ex)
        {
            return BuildFallbackProposal(
                project,
                localFallback,
                $"Gemini browser capture fell back to local analysis ({ex.Message}).");
        }
    }

    public static string GetDefaultCoversDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DtwBookPublisher", "covers");
    }

    /// <summary>
    /// Optionally sends a cover-art generation prompt to Gemini, waits for the generated image
    /// to render in the browser, extracts its bytes directly from the authenticated page, and
    /// saves it into %LOCALAPPDATA%\DtwBookPublisher\covers\ — zero manual folder navigation.
    /// </summary>
    public async Task<GeminiCoverCaptureResult> GenerateOrCaptureCoverAsync(
        BookProject project,
        string? coverPrompt,
        bool captureExistingOnly = false,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        var coversDir = GetDefaultCoversDirectory();
        KdpAutomationService.ValidateUserDataDirectory(coversDir);
        Directory.CreateDirectory(coversDir);

        try
        {
            var page = await _browserSession.GetOrOpenTabAsync(
                "https://gemini.google.com",
                GeminiPromptCatalog.PartnerUrl,
                userDataDir,
                cancellationToken).ConfigureAwait(false);

            var priorImgCount = await CountGeneratedImagesAsync(page).ConfigureAwait(false);

            if (!captureExistingOnly && !string.IsNullOrWhiteSpace(coverPrompt))
            {
                var filled = await TryFillComposerAsync(page, coverPrompt).ConfigureAwait(false);
                if (!filled)
                {
                    return new GeminiCoverCaptureResult(
                        false,
                        string.Empty,
                        0,
                        "Gemini composer was not ready — sign into Google in the open Gemini tab, then retry.");
                }

                var sendBtn = page.Locator("button[aria-label*='Send' i], button[data-testid='send-button'], button.send-button").First;
                if (await sendBtn.IsVisibleAsync().ConfigureAwait(false))
                {
                    await sendBtn.ClickAsync(new LocatorClickOptions { Timeout = 5000 }).ConfigureAwait(false);
                }
                else
                {
                    await page.Keyboard.PressAsync("Enter").ConfigureAwait(false);
                }
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(captureExistingOnly ? 5 : 90);
            string? dataUrl = null;

            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentCount = await CountGeneratedImagesAsync(page).ConfigureAwait(false);
                if (captureExistingOnly ? currentCount > 0 : currentCount > priorImgCount)
                {
                    dataUrl = await ExtractLatestGeneratedImageDataUrlAsync(page).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(dataUrl))
                    {
                        break;
                    }
                }
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(dataUrl))
            {
                return new GeminiCoverCaptureResult(
                    false,
                    string.Empty,
                    0,
                    captureExistingOnly
                        ? "No generated image found in the open Gemini tab yet. Generate an image first, then click Capture."
                        : "Sent cover prompt to Gemini, but no generated image finished within 90s. Once it appears, click 'Capture Latest Image from Gemini'.");
            }

            var (bytes, ext) = DecodeDataUrl(dataUrl);
            if (bytes.Length < 1024)
            {
                return new GeminiCoverCaptureResult(false, string.Empty, 0, "Captured image was too small or incomplete.");
            }

            var safeId = Guid.TryParse(project.ProjectId, out var parsed) ? parsed.ToString("N")[..8] : "book";
            var fileName = $"cover-{safeId}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.{ext}";
            var outPath = Path.Combine(coversDir, fileName);
            await File.WriteAllBytesAsync(outPath, bytes, cancellationToken).ConfigureAwait(false);

            return new GeminiCoverCaptureResult(
                true,
                outPath,
                bytes.Length,
                $"Captured cover image from Gemini ({Math.Max(1, bytes.Length / 1024)} KB) and attached automatically.");
        }
        catch (Exception ex)
        {
            return new GeminiCoverCaptureResult(false, string.Empty, 0, $"Cover capture failed: {ex.Message}");
        }
    }

    private static async Task<int> CountGeneratedImagesAsync(IPage page)
    {
        return await page.EvaluateAsync<int>(
            """
            () => {
              const imgs = Array.from(document.querySelectorAll('message-content img, model-response img, .model-response-text img, img'));
              return imgs.filter(img => {
                const src = img.currentSrc || img.src || '';
                const bigEnough = (img.naturalWidth >= 256 && img.naturalHeight >= 256);
                const validSrc = src.includes('googleusercontent') || src.startsWith('blob:') || src.startsWith('data:image');
                return bigEnough && validSrc && img.complete;
              }).length;
            }
            """).ConfigureAwait(false);
    }

    private static async Task<string?> ExtractLatestGeneratedImageDataUrlAsync(IPage page)
    {
        return await page.EvaluateAsync<string?>(
            """
            async () => {
              const imgs = Array.from(document.querySelectorAll('message-content img, model-response img, .model-response-text img, img'))
                .filter(img => {
                  const src = img.currentSrc || img.src || '';
                  const bigEnough = (img.naturalWidth >= 256 && img.naturalHeight >= 256);
                  const validSrc = src.includes('googleusercontent') || src.startsWith('blob:') || src.startsWith('data:image');
                  return bigEnough && validSrc && img.complete;
                });
              if (imgs.length === 0) return null;
              const img = imgs[imgs.length - 1];
              const src = img.currentSrc || img.src || '';
              if (src.startsWith('data:image')) return src;
              try {
                const res = await fetch(src, { credentials: 'include' });
                if (res.ok) {
                  const blob = await res.blob();
                  return await new Promise((resolve) => {
                    const reader = new FileReader();
                    reader.onloadend = () => resolve(typeof reader.result === 'string' ? reader.result : null);
                    reader.readAsDataURL(blob);
                  });
                }
              } catch {}
              try {
                const canvas = document.createElement('canvas');
                canvas.width = img.naturalWidth;
                canvas.height = img.naturalHeight;
                const ctx = canvas.getContext('2d');
                ctx.drawImage(img, 0, 0);
                return canvas.toDataURL('image/png');
              } catch {
                return null;
              }
            }
            """).ConfigureAwait(false);
    }

    private static (byte[] Bytes, string Ext) DecodeDataUrl(string dataUrl)
    {
        var comma = dataUrl.IndexOf(',');
        if (comma <= 0) return (Array.Empty<byte>(), "png");
        var header = dataUrl[..comma].ToLowerInvariant();
        var ext = header.Contains("jpeg") || header.Contains("jpg") ? "jpg"
            : header.Contains("webp") ? "webp"
            : "png";
        var b64 = dataUrl[(comma + 1)..];
        return (Convert.FromBase64String(b64), ext);
    }

    public static string BuildStructuredAutofillPrompt(BookProject project, string manuscriptText)
    {
        var text = (manuscriptText ?? string.Empty).Trim();
        string excerpt;
        if (text.Length <= 5500)
        {
            excerpt = text;
        }
        else
        {
            var mid = text.Length / 2;
            excerpt =
                "=== OPENING ===\n" + text[..2400].Trim() +
                "\n\n=== MIDDLE ===\n" + text.Substring(Math.Max(0, mid - 800), Math.Min(1600, text.Length - Math.Max(0, mid - 800))).Trim() +
                "\n\n=== CLOSING ===\n" + text[^1400..].Trim();
        }

        return
$$"""
Analyze the attached self-written manuscript excerpts below and fill in the Amazon KDP publishing metadata.
Return ONLY a single valid ```json code block with this exact schema (no extra commentary outside the JSON):

```json
{
  "title": "Suggested clean book title",
  "subtitle": "Compelling optional subtitle",
  "authorFirstName": "Author first name if found in text, else empty string",
  "authorLastName": "Author last name if found in text, else empty string",
  "blurbOptions": [
    { "style": "warm", "label": "Warm & Engaging", "blurbHtml": "<p>...</p>" },
    { "style": "hook", "label": "Dramatic Hook", "blurbHtml": "<p>...</p>" },
    { "style": "concise", "label": "Crisp KDP Blurb", "blurbHtml": "<p>...</p>" }
  ],
  "keywords": ["keyword 1", "keyword 2", "keyword 3", "keyword 4", "keyword 5", "keyword 6", "keyword 7"],
  "categories": ["Category 1", "Category 2", "Category 3"],
  "storyBible": [
    { "kind": "Character", "name": "Name", "role": "Role", "disposition": "Short traits", "notes": "Key continuity fact" }
  ]
}
```

Current draft title: {{project.Metadata.Title}}
Current format: {{project.Format}}

MANUSCRIPT EXCERPTS:
{{excerpt}}
""";
    }

    public static GeminiAutofillProposal ParseAutofillProposal(
        string rawResponse,
        BookProject project,
        ManuscriptAnalysisResult localFallback)
    {
        var jsonText = ExtractJsonObject(rawResponse);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return new GeminiAutofillProposal(
                Succeeded: true,
                CapturedFromGemini: true,
                Message: "Captured Gemini response (unstructured text) — combined with local suggestions for editing.",
                SuggestedTitle: project.Metadata.Title,
                SuggestedSubtitle: project.Metadata.Subtitle,
                SuggestedAuthorFirstName: project.Metadata.AuthorFirstName,
                SuggestedAuthorLastName: project.Metadata.AuthorLastName,
                BlurbOptions: localFallback.BlurbOptions,
                SuggestedKeywords: localFallback.SuggestedKeywords,
                SuggestedCategories: project.Metadata.Categories,
                StoryBibleEntries: BuildFallbackBibleEntries(localFallback),
                RawResponse: rawResponse);
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;

            string ReadStr(string prop, string fallback = "") =>
                root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
                    ? (el.GetString() ?? fallback).Trim()
                    : fallback;

            var title = ReadStr("title", project.Metadata.Title);
            var subtitle = ReadStr("subtitle", project.Metadata.Subtitle);
            var first = ReadStr("authorFirstName", project.Metadata.AuthorFirstName);
            var last = ReadStr("authorLastName", project.Metadata.AuthorLastName);

            var blurbs = new List<BlurbOption>();
            if (root.TryGetProperty("blurbOptions", out var blurbArr) && blurbArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in blurbArr.EnumerateArray())
                {
                    var style = item.TryGetProperty("style", out var sEl) ? sEl.GetString() ?? "option" : "option";
                    var label = item.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? "Suggested Blurb" : "Suggested Blurb";
                    var html = item.TryGetProperty("blurbHtml", out var hEl)
                        ? hEl.GetString() ?? string.Empty
                        : (item.TryGetProperty("html", out var h2) ? h2.GetString() ?? string.Empty : string.Empty);
                    if (!string.IsNullOrWhiteSpace(html))
                    {
                        blurbs.Add(new BlurbOption(style, label, html.Trim()));
                    }
                }
            }
            if (blurbs.Count == 0) blurbs.AddRange(localFallback.BlurbOptions);

            var keywords = ReadStringArray(root, "keywords", 7);
            if (keywords.Count == 0) keywords.AddRange(localFallback.SuggestedKeywords);

            var categories = ReadStringArray(root, "categories", 3);

            var bible = new List<StoryBibleEntry>();
            if (root.TryGetProperty("storyBible", out var sbArr) && sbArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sbArr.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "").Trim() : "";
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    bible.Add(new StoryBibleEntry
                    {
                        Id = Guid.NewGuid().ToString(),
                        Kind = item.TryGetProperty("kind", out var kEl) ? (kEl.GetString() ?? "Character").Trim() : "Character",
                        Name = name,
                        Role = item.TryGetProperty("role", out var rEl) ? (rEl.GetString() ?? "").Trim() : "",
                        Disposition = item.TryGetProperty("disposition", out var dEl) ? (dEl.GetString() ?? "").Trim() : "",
                        Notes = item.TryGetProperty("notes", out var noEl) ? (noEl.GetString() ?? "").Trim() : ""
                    });
                }
            }

            return new GeminiAutofillProposal(
                Succeeded: true,
                CapturedFromGemini: true,
                Message: $"Captured Gemini suggestions ({blurbs.Count} blurb options, {keywords.Count} keywords, {categories.Count} categories, {bible.Count} Story Bible entries). Pick, edit & apply below.",
                SuggestedTitle: title,
                SuggestedSubtitle: subtitle,
                SuggestedAuthorFirstName: first,
                SuggestedAuthorLastName: last,
                BlurbOptions: blurbs,
                SuggestedKeywords: keywords,
                SuggestedCategories: categories,
                StoryBibleEntries: bible,
                RawResponse: rawResponse);
        }
        catch
        {
            return BuildFallbackProposal(
                project,
                localFallback,
                "Captured Gemini response but JSON was partial — loaded local suggestions + raw Gemini reply for review.",
                rawResponse);
        }
    }

    private static List<string> ReadStringArray(JsonElement root, string prop, int max)
    {
        var list = new List<string>();
        if (root.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var val = (el.GetString() ?? string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
                }
                if (list.Count >= max) break;
            }
        }
        return list;
    }

    private static string ExtractJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var fenced = JsonFenceRegex().Match(raw);
        if (fenced.Success)
        {
            return fenced.Groups[1].Value.Trim();
        }
        var firstBrace = raw.IndexOf('{');
        var lastBrace = raw.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            return raw[firstBrace..(lastBrace + 1)].Trim();
        }
        return string.Empty;
    }

    private static GeminiAutofillProposal BuildFallbackProposal(
        BookProject project,
        ManuscriptAnalysisResult local,
        string message,
        string raw = "") =>
        new(
            Succeeded: true,
            CapturedFromGemini: false,
            Message: message,
            SuggestedTitle: project.Metadata.Title,
            SuggestedSubtitle: project.Metadata.Subtitle,
            SuggestedAuthorFirstName: project.Metadata.AuthorFirstName,
            SuggestedAuthorLastName: project.Metadata.AuthorLastName,
            BlurbOptions: local.BlurbOptions,
            SuggestedKeywords: local.SuggestedKeywords,
            SuggestedCategories: project.Metadata.Categories,
            StoryBibleEntries: BuildFallbackBibleEntries(local),
            RawResponse: raw);

    private static List<StoryBibleEntry> BuildFallbackBibleEntries(ManuscriptAnalysisResult local) =>
        local.CandidateNames.Select(n => new StoryBibleEntry
        {
            Id = Guid.NewGuid().ToString(),
            Kind = "Character",
            Name = n,
            Role = "Detected from manuscript"
        }).ToList();

    private static async Task<bool> TryFillComposerAsync(IPage page, string promptText)
    {
        var composer = page.Locator("rich-textarea div[contenteditable='true'], div[contenteditable='true'][role='textbox'], textarea").First;
        try
        {
            await composer.WaitForAsync(new LocatorWaitForOptions { Timeout = 7000 }).ConfigureAwait(false);
            await composer.ClickAsync().ConfigureAwait(false);
            await composer.FillAsync(promptText).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> WaitForStableGeminiReplyAsync(
        IPage page,
        ILocator responsesLocator,
        int priorCount,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(75);
        var lastText = string.Empty;
        var stableSince = DateTimeOffset.MinValue;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(700, ct).ConfigureAwait(false);

            var count = await responsesLocator.CountAsync().ConfigureAwait(false);
            if (count <= priorCount) continue;

            var latest = await responsesLocator.Last.InnerTextAsync().ConfigureAwait(false);
            latest = (latest ?? string.Empty).Trim();
            if (latest.Length < 40) continue;

            var stopVisible = false;
            try
            {
                stopVisible = await page.Locator("button[aria-label*='Stop' i]").First.IsVisibleAsync().ConfigureAwait(false);
            }
            catch { }

            if (string.Equals(latest, lastText, StringComparison.Ordinal) && !stopVisible)
            {
                if (stableSince == DateTimeOffset.MinValue)
                {
                    stableSince = DateTimeOffset.UtcNow;
                }
                else if (DateTimeOffset.UtcNow - stableSince >= TimeSpan.FromSeconds(2.2))
                {
                    return latest;
                }
            }
            else
            {
                lastText = latest;
                stableSince = DateTimeOffset.MinValue;
            }
        }

        return lastText;
    }

    [GeneratedRegex(@"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex JsonFenceRegex();
}
