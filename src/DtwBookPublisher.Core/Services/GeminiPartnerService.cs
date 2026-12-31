using System.Text.Json;
using System.Text.RegularExpressions;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record ChapterReviewResult(
    bool Succeeded,
    bool FromCache,
    string ChapterKey,
    string SectionSha256,
    string Verdict,
    string Provider,
    string Message,
    IReadOnlyList<EditorialPatchOp> PatchOps,
    string RawResponse);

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
    private readonly BrowserExtensionBridgeService? _extensionBridge;

    public GeminiPartnerService(BrowserExtensionBridgeService? extensionBridge = null)
    {
        _extensionBridge = extensionBridge;
    }

    public async Task<GeminiLaunchResult> OpenPartnerAsync(
        string? promptText = null,
        string? userDataDir = null,
        CancellationToken cancellationToken = default,
        string provider = "auto")
    {
        // Tier 1: Always prefer the user's ALREADY-LOGGED-IN Chrome via DTW Browser Bridge
        if (_extensionBridge is { IsConnected: true })
        {
            var extRes = await _extensionBridge.ExecuteJobAsync(
                "ai-prefill",
                promptText ?? string.Empty,
                mode: string.IsNullOrWhiteSpace(provider) ? "auto" : provider,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (extRes.Ok)
            {
                return new GeminiLaunchResult(
                    true,
                    extRes.Prefilled,
                    GeminiPromptCatalog.PartnerUrl,
                    string.IsNullOrWhiteSpace(extRes.Reply)
                        ? "Prefilled prompt directly inside your already-logged-in Chrome AI tab."
                        : extRes.Reply);
            }
        }

        return new GeminiLaunchResult(
            false,
            false,
            GeminiPromptCatalog.PartnerUrl,
            "Your Chrome browser is not connected yet. Click 'Connect My Chrome' in the top bar (1-time setup) so DTW uses your already-logged-in Chrome without opening a separate window.");
    }

    /// <summary>
    /// SHA-256 gated structured PATCH_OPS chapter review across any logged-in Chrome AI tab
    /// (Gemini, ChatGPT, or Claude). Returns instant cached suggestions if the chapter text
    /// has not changed since the last review, saving free daily browser turns.
    /// </summary>
    public async Task<ChapterReviewResult> ReviewChapterWithCacheAsync(
        BookProject project,
        string chapterKey,
        string chapterHeading,
        string chapterText,
        string provider,
        bool forceRefresh,
        ProjectStore store,
        CancellationToken cancellationToken = default)
    {
        var key = string.IsNullOrWhiteSpace(chapterKey) ? "full" : chapterKey.Trim();
        var sha = EditorialPatchService.ComputeSectionSha256(chapterText);
        var cacheKey = $"{key}:{sha}";
        project.ReviewCache ??= new Dictionary<string, CachedChapterReview>(StringComparer.OrdinalIgnoreCase);

        if (!forceRefresh && project.ReviewCache.TryGetValue(cacheKey, out var cached))
        {
            var pendingCount = cached.PatchOps.Count(o => o.Status == "pending");
            return new ChapterReviewResult(
                Succeeded: true,
                FromCache: true,
                ChapterKey: key,
                SectionSha256: sha,
                Verdict: cached.Verdict,
                Provider: cached.Provider,
                Message: $"Loaded instant cached review from {cached.Provider} (chapter unchanged since {cached.ReviewedAtUtc:HH:mm} UTC — 0 browser turns used; {pendingCount} pending suggestion(s)).",
                PatchOps: cached.PatchOps,
                RawResponse: cached.RawReply);
        }

        if (_extensionBridge is not { IsConnected: true })
        {
            return new ChapterReviewResult(
                Succeeded: false,
                FromCache: false,
                ChapterKey: key,
                SectionSha256: sha,
                Verdict: "UNAVAILABLE",
                Provider: provider,
                Message: "Click 'Connect My Chrome' in the top bar first so DTW can send this chapter to your already-logged-in Gemini, ChatGPT, or Claude tab.",
                PatchOps: [],
                RawResponse: string.Empty);
        }

        var chosenProvider = string.IsNullOrWhiteSpace(provider)
            ? (project.CraftPreferences?.PreferredAiProvider ?? "auto")
            : provider.Trim().ToLowerInvariant();
        var prompt = GeminiPromptCatalog.RenderStructuredPatchReviewPrompt(project, chapterHeading, chapterText);

        var extRes = await _extensionBridge.ExecuteJobAsync(
            "ai-ask",
            prompt,
            mode: chosenProvider,
            timeout: TimeSpan.FromSeconds(90),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!extRes.Ok || string.IsNullOrWhiteSpace(extRes.Reply))
        {
            return new ChapterReviewResult(
                Succeeded: false,
                FromCache: false,
                ChapterKey: key,
                SectionSha256: sha,
                Verdict: "ERROR",
                Provider: chosenProvider,
                Message: string.IsNullOrWhiteSpace(extRes.Error)
                    ? "Could not capture editorial review from Chrome (if one AI provider hit its daily free cap, switch provider to ChatGPT or Claude)."
                    : extRes.Error,
                PatchOps: [],
                RawResponse: string.Empty);
        }

        var ops = EditorialPatchService.ParsePatchOps(extRes.Reply, out var verdict);
        var usedProvider = !string.IsNullOrWhiteSpace(extRes.Error) && extRes.Error.StartsWith("provider:", StringComparison.OrdinalIgnoreCase)
            ? extRes.Error["provider:".Length..]
            : chosenProvider;

        var entry = new CachedChapterReview
        {
            ChapterKey = key,
            SectionSha256 = sha,
            Verdict = verdict,
            Provider = usedProvider,
            ReviewedAtUtc = DateTimeOffset.UtcNow,
            RawReply = extRes.Reply,
            PatchOps = ops
        };
        project.ReviewCache[cacheKey] = entry;
        store.SaveProject(project);

        var summaryMsg = ops.Count > 0
            ? $"Received {ops.Count} surgical suggestion card(s) via {usedProvider} (Verdict: {verdict}). Review each card below — nothing is changed without your click."
            : $"Verdict: {verdict} via {usedProvider} — no issues flagged in this chapter!";

        return new ChapterReviewResult(
            Succeeded: true,
            FromCache: false,
            ChapterKey: key,
            SectionSha256: sha,
            Verdict: verdict,
            Provider: usedProvider,
            Message: summaryMsg,
            PatchOps: ops,
            RawResponse: extRes.Reply);
    }

    /// <summary>
    /// Sends the attached manuscript excerpts to Gemini inside the user's ALREADY-LOGGED-IN Chrome
    /// (via DTW Browser Bridge), captures Gemini's live reply, and parses structured book metadata.
    /// Never opens a separate unauthenticated Chrome window; falls back cleanly to local analysis.
    /// </summary>
    public async Task<GeminiAutofillProposal> AskAndCaptureAutofillAsync(
        BookProject project,
        string manuscriptText,
        string? userDataDir = null,
        CancellationToken cancellationToken = default)
    {
        var localFallback = ManuscriptAnalyzerService.Analyze(manuscriptText, project);
        var prompt = BuildStructuredAutofillPrompt(project, manuscriptText);

        if (_extensionBridge is { IsConnected: true })
        {
            var extRes = await _extensionBridge.ExecuteJobAsync(
                "gemini-ask",
                prompt,
                timeout: TimeSpan.FromSeconds(85),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (extRes.Ok && !string.IsNullOrWhiteSpace(extRes.Reply))
            {
                return ParseAutofillProposal(extRes.Reply, project, localFallback);
            }

            return BuildFallbackProposal(
                project,
                localFallback,
                $"Chrome Gemini capture returned: {extRes.Error}. Loaded instant local manuscript suggestions instead.");
        }

        // Never spawn a separate unauthenticated Chrome window unexpectedly.
        return BuildFallbackProposal(
            project,
            localFallback,
            "Loaded instant local suggestions from your manuscript. Click 'Connect My Chrome' in the top bar to capture live Gemini replies directly from your already-logged-in Chrome.");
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

        // Tier 1: Capture directly inside the user's already-logged-in Chrome via DTW Browser Bridge
        if (_extensionBridge is { IsConnected: true })
        {
            var action = captureExistingOnly ? "gemini-capture-existing-cover" : "gemini-generate-cover";
            var extRes = await _extensionBridge.ExecuteJobAsync(
                action,
                coverPrompt ?? string.Empty,
                timeout: TimeSpan.FromSeconds(captureExistingOnly ? 15 : 95),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!extRes.Ok || string.IsNullOrWhiteSpace(extRes.DataUrl))
            {
                return new GeminiCoverCaptureResult(
                    false,
                    string.Empty,
                    0,
                    string.IsNullOrWhiteSpace(extRes.Error)
                        ? "Could not capture cover image from your Chrome Gemini tab."
                        : extRes.Error);
            }

            var (extBytes, imgExt) = DecodeDataUrl(extRes.DataUrl);
            if (extBytes.Length < 1024)
            {
                return new GeminiCoverCaptureResult(false, string.Empty, 0, "Captured image was incomplete.");
            }

            var sid = Guid.TryParse(project.ProjectId, out var pid) ? pid.ToString("N")[..8] : "book";
            var fname = $"cover-{sid}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.{imgExt}";
            var dest = Path.Combine(coversDir, fname);
            await File.WriteAllBytesAsync(dest, extBytes, cancellationToken).ConfigureAwait(false);

            return new GeminiCoverCaptureResult(
                true,
                dest,
                extBytes.Length,
                $"Captured cover image from your Chrome Gemini tab ({Math.Max(1, extBytes.Length / 1024)} KB) and attached automatically.");
        }

        return new GeminiCoverCaptureResult(
            false,
            string.Empty,
            0,
            "Your Chrome browser is not connected yet. Click 'Connect My Chrome' in the top bar so DTW captures covers from your already-logged-in Chrome.");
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
                Message: $"Captured Gemini suggestions ({blurbs.Count} blurb options, {keywords.Count} keywords, {categories.Count} categories, {bible.Count} Cast & Continuity entries). Pick, edit & apply below.",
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
        local.SuggestedContinuityEntries.ToList();

    [GeneratedRegex(@"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex JsonFenceRegex();
}
