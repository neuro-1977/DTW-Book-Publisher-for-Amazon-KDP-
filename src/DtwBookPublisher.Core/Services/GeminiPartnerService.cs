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
    /// Escalates to the user's ALREADY-LOGGED-IN Chrome AI tab (Gemini, ChatGPT, or Claude via
    /// DTW Browser Bridge) ONLY when requested or when local scanning left unresolved fields.
    /// Captures the live reply, hardens JSON/prose parsing, and merges with local extraction.
    /// </summary>
    public async Task<GeminiAutofillProposal> AskAndCaptureAutofillAsync(
        BookProject project,
        string manuscriptText,
        string? userDataDir = null,
        CancellationToken cancellationToken = default,
        string? docTitle = null,
        string? docAuthor = null,
        string? sourceFileName = null)
    {
        var localFallback = ManuscriptAnalyzerService.Analyze(manuscriptText, project, docTitle, docAuthor, sourceFileName);
        if (string.IsNullOrWhiteSpace(manuscriptText))
        {
            return BuildFallbackProposal(
                project,
                localFallback,
                "No manuscript text was available to send to Gemini. Attach or load a readable manuscript (.doc, .docx, .rtf, .pdf, .txt, etc.) first.");
        }

        var prompt = BuildStructuredAutofillPrompt(project, manuscriptText);
        var provider = string.IsNullOrWhiteSpace(project.CraftPreferences?.PreferredAiProvider)
            ? "auto"
            : project.CraftPreferences!.PreferredAiProvider;

        if (_extensionBridge is { IsConnected: true })
        {
            var extRes = await _extensionBridge.ExecuteJobAsync(
                "ai-ask",
                prompt,
                mode: provider,
                timeout: TimeSpan.FromSeconds(90),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (extRes.Ok && !string.IsNullOrWhiteSpace(extRes.Reply))
            {
                return ParseAutofillProposal(extRes.Reply, project, localFallback);
            }

            return BuildFallbackProposal(
                project,
                localFallback,
                $"Browser AI capture returned: {extRes.Error}. Applied instant local manuscript extraction instead.");
        }

        // Never spawn a separate unauthenticated Chrome window unexpectedly.
        return BuildFallbackProposal(
            project,
            localFallback,
            "Applied instant local suggestions from your manuscript. Click 'Connect My Chrome' in the top bar if you also want optional AI Partner enhancement.");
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
        var fallbackTitle = !ManuscriptAnalyzerService.IsPlaceholderTitle(project.Metadata.Title)
            ? project.Metadata.Title
            : localFallback.SuggestedTitle;
        var fallbackSub = !string.IsNullOrWhiteSpace(project.Metadata.Subtitle)
            ? project.Metadata.Subtitle
            : localFallback.SuggestedSubtitle;
        var fallbackFirst = !string.IsNullOrWhiteSpace(project.Metadata.AuthorFirstName)
            ? project.Metadata.AuthorFirstName
            : localFallback.SuggestedAuthorFirstName;
        var fallbackLast = !string.IsNullOrWhiteSpace(project.Metadata.AuthorLastName)
            ? project.Metadata.AuthorLastName
            : localFallback.SuggestedAuthorLastName;
        var fallbackCategories = project.Metadata.Categories is { Count: > 0 }
            ? project.Metadata.Categories
            : (localFallback.SuggestedCategories?.ToList() ?? []);

        var jsonText = SanitizeCapturedJson(ExtractJsonObject(rawResponse));
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return ParseUnstructuredReply(rawResponse, fallbackTitle, fallbackSub, fallbackFirst, fallbackLast, fallbackCategories, localFallback);
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;

            string ReadAnyStr(string fallback, params string[] props)
            {
                foreach (var prop in props)
                {
                    if (TryGetPropertyIgnoreCase(root, prop, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        var val = (el.GetString() ?? string.Empty).Trim();
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }
                return fallback;
            }

            var title = ReadAnyStr(fallbackTitle, "title", "bookTitle", "book_title");
            if (ManuscriptAnalyzerService.IsPlaceholderTitle(title) && !string.IsNullOrWhiteSpace(fallbackTitle))
            {
                title = fallbackTitle;
            }
            var subtitle = ReadAnyStr(fallbackSub, "subtitle", "subTitle", "sub_title");
            var first = ReadAnyStr(string.Empty, "authorFirstName", "author_first_name", "firstName");
            var last = ReadAnyStr(string.Empty, "authorLastName", "author_last_name", "lastName");

            if (string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(last))
            {
                var fullAuthor = ReadAnyStr(string.Empty, "author", "authorName", "author_name");
                if (!string.IsNullOrWhiteSpace(fullAuthor))
                {
                    (first, last) = ManuscriptAnalyzerService.SplitAuthorName(fullAuthor);
                }
            }
            if (string.IsNullOrWhiteSpace(first)) first = fallbackFirst;
            if (string.IsNullOrWhiteSpace(last)) last = fallbackLast;

            var blurbs = new List<BlurbOption>();
            if (TryGetPropertyIgnoreCase(root, "blurbOptions", out var blurbArr) && blurbArr.ValueKind == JsonValueKind.Array
                || TryGetPropertyIgnoreCase(root, "blurbs", out blurbArr) && blurbArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in blurbArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var rawStr = (item.GetString() ?? string.Empty).Trim();
                        if (!string.IsNullOrWhiteSpace(rawStr))
                        {
                            var wrapped = rawStr.StartsWith('<') ? rawStr : $"<p>{System.Net.WebUtility.HtmlEncode(rawStr)}</p>";
                            blurbs.Add(new BlurbOption($"opt-{blurbs.Count + 1}", $"AI Blurb Option {blurbs.Count + 1}", wrapped));
                        }
                        continue;
                    }
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var style = TryGetPropertyIgnoreCase(item, "style", out var sEl) ? sEl.GetString() ?? "option" : "option";
                    var label = TryGetPropertyIgnoreCase(item, "label", out var lEl) ? lEl.GetString() ?? "Suggested Blurb" : "Suggested Blurb";
                    string html = string.Empty;
                    foreach (var k in new[] { "blurbHtml", "blurb_html", "html", "blurb", "text", "description" })
                    {
                        if (TryGetPropertyIgnoreCase(item, k, out var hEl) && hEl.ValueKind == JsonValueKind.String)
                        {
                            html = (hEl.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(html)) break;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(html))
                    {
                        if (!html.StartsWith('<')) html = $"<p>{System.Net.WebUtility.HtmlEncode(html)}</p>";
                        blurbs.Add(new BlurbOption(style, label, html));
                    }
                }
            }
            else
            {
                var singleBlurb = ReadAnyStr(string.Empty, "descriptionHtml", "description", "blurb", "bookDescription");
                if (!string.IsNullOrWhiteSpace(singleBlurb))
                {
                    var wrapped = singleBlurb.StartsWith('<') ? singleBlurb : $"<p>{System.Net.WebUtility.HtmlEncode(singleBlurb)}</p>";
                    blurbs.Add(new BlurbOption("ai", "AI Suggested Blurb", wrapped));
                }
            }
            if (blurbs.Count == 0) blurbs.AddRange(localFallback.BlurbOptions);

            var keywords = ReadFlexibleStringList(root, 7, "keywords", "tags", "kdpKeywords");
            if (keywords.Count == 0) keywords.AddRange(localFallback.SuggestedKeywords);

            var categories = ReadFlexibleStringList(root, 3, "categories", "genres", "bisacCategories");
            if (categories.Count == 0) categories.AddRange(fallbackCategories);

            var bible = new List<StoryBibleEntry>();
            if (TryGetPropertyIgnoreCase(root, "storyBible", out var sbArr) && sbArr.ValueKind == JsonValueKind.Array
                || TryGetPropertyIgnoreCase(root, "characters", out sbArr) && sbArr.ValueKind == JsonValueKind.Array
                || TryGetPropertyIgnoreCase(root, "cast", out sbArr) && sbArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sbArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var name = TryGetPropertyIgnoreCase(item, "name", out var nEl) ? (nEl.GetString() ?? "").Trim() : "";
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    bible.Add(new StoryBibleEntry
                    {
                        Id = Guid.NewGuid().ToString(),
                        Kind = TryGetPropertyIgnoreCase(item, "kind", out var kEl) ? (kEl.GetString() ?? "Character").Trim() : "Character",
                        Name = name,
                        Role = TryGetPropertyIgnoreCase(item, "role", out var rEl) ? (rEl.GetString() ?? "").Trim() : "",
                        Disposition = TryGetPropertyIgnoreCase(item, "disposition", out var dEl) ? (dEl.GetString() ?? "").Trim() : "",
                        Notes = TryGetPropertyIgnoreCase(item, "notes", out var noEl) ? (noEl.GetString() ?? "").Trim() : ""
                    });
                }
            }
            if (bible.Count == 0) bible.AddRange(BuildFallbackBibleEntries(localFallback));

            return new GeminiAutofillProposal(
                Succeeded: true,
                CapturedFromGemini: true,
                Message: $"Captured AI suggestions ({blurbs.Count} blurb options, {keywords.Count} keywords, {categories.Count} categories, {bible.Count} Cast & Continuity entries) and applied to your book details.",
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
            return ParseUnstructuredReply(rawResponse, fallbackTitle, fallbackSub, fallbackFirst, fallbackLast, fallbackCategories, localFallback);
        }
    }

    private static GeminiAutofillProposal ParseUnstructuredReply(
        string rawResponse,
        string fallbackTitle,
        string fallbackSub,
        string fallbackFirst,
        string fallbackLast,
        List<string> fallbackCategories,
        ManuscriptAnalysisResult localFallback)
    {
        var title = fallbackTitle;
        var subtitle = fallbackSub;
        var first = fallbackFirst;
        var last = fallbackLast;
        var keywords = new List<string>();
        var categories = new List<string>();

        if (!string.IsNullOrWhiteSpace(rawResponse))
        {
            var tMatch = Regex.Match(rawResponse, @"(?:^|\n)\s*\*?\*?Title\*?\*?\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (tMatch.Success) title = tMatch.Groups[1].Value.Trim('*', '"', ' ', '\r');

            var sMatch = Regex.Match(rawResponse, @"(?:^|\n)\s*\*?\*?Subtitle\*?\*?\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (sMatch.Success) subtitle = sMatch.Groups[1].Value.Trim('*', '"', ' ', '\r');

            var aMatch = Regex.Match(rawResponse, @"(?:^|\n)\s*\*?\*?Author\*?\*?\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (aMatch.Success)
            {
                var (f, l) = ManuscriptAnalyzerService.SplitAuthorName(aMatch.Groups[1].Value.Trim('*', '"', ' ', '\r'));
                if (!string.IsNullOrWhiteSpace(f)) first = f;
                if (!string.IsNullOrWhiteSpace(l)) last = l;
            }

            var kMatch = Regex.Match(rawResponse, @"(?:^|\n)\s*\*?\*?Keywords\*?\*?\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (kMatch.Success)
            {
                keywords.AddRange(kMatch.Groups[1].Value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(k => k.Trim('*', '"', ' ', '\r'))
                    .Where(k => k.Length >= 2)
                    .Take(7));
            }

            var cMatch = Regex.Match(rawResponse, @"(?:^|\n)\s*\*?\*?Categories\*?\*?\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (cMatch.Success)
            {
                categories.AddRange(cMatch.Groups[1].Value
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(c => c.Trim('*', '"', ' ', '\r'))
                    .Where(c => c.Length >= 3)
                    .Take(3));
            }
        }

        if (keywords.Count == 0) keywords.AddRange(localFallback.SuggestedKeywords);
        if (categories.Count == 0) categories.AddRange(fallbackCategories);

        return new GeminiAutofillProposal(
            Succeeded: true,
            CapturedFromGemini: !string.IsNullOrWhiteSpace(rawResponse),
            Message: "Captured AI reply (unstructured text) and merged with local manuscript extraction — review or tweak any field below.",
            SuggestedTitle: title,
            SuggestedSubtitle: subtitle,
            SuggestedAuthorFirstName: first,
            SuggestedAuthorLastName: last,
            BlurbOptions: localFallback.BlurbOptions,
            SuggestedKeywords: keywords,
            SuggestedCategories: categories,
            StoryBibleEntries: BuildFallbackBibleEntries(localFallback),
            RawResponse: rawResponse);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static List<string> ReadFlexibleStringList(JsonElement root, int max, params string[] propNames)
    {
        var list = new List<string>();
        foreach (var prop in propNames)
        {
            if (!TryGetPropertyIgnoreCase(root, prop, out var el)) continue;
            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = (item.GetString() ?? string.Empty).Trim();
                        if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
                    }
                    if (list.Count >= max) return list;
                }
            }
            else if (el.ValueKind == JsonValueKind.String)
            {
                var raw = (el.GetString() ?? string.Empty).Trim();
                var parts = raw.Split([',', '\n', ';'], StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    var val = part.Trim();
                    if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
                    if (list.Count >= max) return list;
                }
            }
            if (list.Count > 0) return list;
        }
        return list;
    }

    private static string SanitizeCapturedJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return string.Empty;
        var s = json.Trim()
            .Replace('\u201C', '"')
            .Replace('\u201D', '"')
            .Replace("\r\n", "\n");
        // Strip accidental trailing commas before } or ]
        s = Regex.Replace(s, @",\s*([}\]])", "$1");
        return s;
    }

    private static string ExtractJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var fenced = JsonFenceRegex().Match(raw);
        if (fenced.Success)
        {
            return fenced.Groups[1].Value.Trim();
        }
        // Brace-depth balanced scan so trailing commentary with braces doesn't corrupt extraction
        var firstBrace = raw.IndexOf('{');
        if (firstBrace < 0) return string.Empty;
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = firstBrace; i < raw.Length; i++)
        {
            var c = raw[i];
            if (escape) { escape = false; continue; }
            if (c == '\\' && inString) { escape = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (inString) continue;
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return raw[firstBrace..(i + 1)].Trim();
                }
            }
        }
        var lastBrace = raw.LastIndexOf('}');
        return lastBrace > firstBrace ? raw[firstBrace..(lastBrace + 1)].Trim() : string.Empty;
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
            SuggestedTitle: !ManuscriptAnalyzerService.IsPlaceholderTitle(project.Metadata.Title)
                ? project.Metadata.Title
                : local.SuggestedTitle,
            SuggestedSubtitle: !string.IsNullOrWhiteSpace(project.Metadata.Subtitle)
                ? project.Metadata.Subtitle
                : local.SuggestedSubtitle,
            SuggestedAuthorFirstName: !string.IsNullOrWhiteSpace(project.Metadata.AuthorFirstName)
                ? project.Metadata.AuthorFirstName
                : local.SuggestedAuthorFirstName,
            SuggestedAuthorLastName: !string.IsNullOrWhiteSpace(project.Metadata.AuthorLastName)
                ? project.Metadata.AuthorLastName
                : local.SuggestedAuthorLastName,
            BlurbOptions: local.BlurbOptions,
            SuggestedKeywords: local.SuggestedKeywords,
            SuggestedCategories: project.Metadata.Categories is { Count: > 0 }
                ? project.Metadata.Categories
                : (local.SuggestedCategories?.ToList() ?? []),
            StoryBibleEntries: BuildFallbackBibleEntries(local),
            RawResponse: raw);

    private static List<StoryBibleEntry> BuildFallbackBibleEntries(ManuscriptAnalysisResult local) =>
        local.SuggestedContinuityEntries.ToList();

    [GeneratedRegex(@"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex JsonFenceRegex();
}
