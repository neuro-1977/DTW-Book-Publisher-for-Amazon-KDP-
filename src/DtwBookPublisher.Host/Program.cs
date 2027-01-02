using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using DtwBookPublisher.Core.Models;
using DtwBookPublisher.Core.Services;
using Microsoft.Extensions.FileProviders;

namespace DtwBookPublisher.Host;

public static class Program
{
    private const int DefaultPort = 5215;

    [STAThread]
    public static void Main(string[] args)
    {
        var serverOnly = args.Any(a =>
            string.Equals(a, "--server-only", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));

        // Single-instance guard for interactive desktop launches:
        // If DTW Book Publisher is already running on port 5215, bring the existing window forward
        // rather than launching a second window on an ephemeral port where the Chrome extension cannot bridge.
        var createdNew = true;
        using var singleInstanceMutex = serverOnly
            ? null
            : new Mutex(initiallyOwned: true, name: @"Local\DtwBookPublisherSingleInstanceMutex", out createdNew);

        if (!serverOnly && singleInstanceMutex is not null && !createdNew)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                _ = http.PostAsync($"http://127.0.0.1:{DefaultPort}/api/window/focus", null).GetAwaiter().GetResult();
            }
            catch { }
            return;
        }

        var port = ResolveAvailableLoopbackPort(DefaultPort);
        var serverUrl = $"http://127.0.0.1:{port}";

        MainWindow? activeWindow = null;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
        });

        builder.WebHost.UseUrls(serverUrl);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        const string appVersion = "1.2.0";

        builder.Services.AddSingleton(_ => new ProjectStore());
        builder.Services.AddSingleton(_ => KdpDomSelectors.CreateDefaultLiveSelectors());
        builder.Services.AddSingleton<PersistentBrowserSession>();
        builder.Services.AddSingleton<BrowserExtensionBridgeService>();
        builder.Services.AddSingleton<KdpSalesService>();
        builder.Services.AddSingleton(_ => new AppUpdateService(appVersion));
        builder.Services.AddSingleton<PortableMediaService>();
        builder.Services.AddSingleton<KdpAutomationService>();
        builder.Services.AddSingleton<GeminiPartnerService>();

        var app = builder.Build();

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(wwwroot))
        {
            var provider = new PhysicalFileProvider(wwwroot);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
        }

        app.MapGet("/api/health", () => Results.Ok(new
        {
            ok = true,
            service = "DtwBookPublisher",
            version = appVersion,
            loopbackOnly = true,
            url = serverUrl,
            geminiPartnerUrl = GeminiPromptCatalog.PartnerUrl,
            timestampUtc = DateTimeOffset.UtcNow
        }));

        app.MapGet("/api/updates/check", async (AppUpdateService updater, CancellationToken ct) =>
        {
            var result = await updater.CheckForUpdateAsync(ct).ConfigureAwait(false);
            return Results.Ok(result);
        });

        app.MapPost("/api/updates/download", async (UpdateDownloadRequest request, AppUpdateService updater, CancellationToken ct) =>
        {
            var dest = string.IsNullOrWhiteSpace(request.Destination) ? "downloads" : request.Destination;
            var result = await updater.DownloadInstallerAsync(dest, request.DownloadUrl, request.Version, ct).ConfigureAwait(false);
            return result.Ok ? Results.Ok(result) : Results.BadRequest(result);
        });

        app.MapGet("/api/portable/drives", (PortableMediaService portable) =>
            Results.Ok(new { drives = portable.ListRemovableDrives() }));

        app.MapPost("/api/portable/export", (PortableExportRequest req, PortableMediaService portable, ProjectStore store, KdpSalesService sales) =>
        {
            var settings = new PortableStudioSettings(
                Theme: string.IsNullOrWhiteSpace(req.Theme) ? "dark" : req.Theme.Trim(),
                LastExportedUtc: DateTimeOffset.UtcNow.ToString("O"),
                AppVersion: appVersion);
            var res = portable.ExportToPortableRoot(req.TargetRoot ?? string.Empty, store, sales, settings, req.IncludeInstaller);
            return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
        });

        app.MapPost("/api/portable/import", (PortableImportRequest req, PortableMediaService portable, ProjectStore store, KdpSalesService sales) =>
        {
            var res = portable.ImportFromPortableRoot(req.SourceRoot ?? string.Empty, store, sales);
            return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
        });

        app.MapPost("/api/kdp/preflight", (PreflightRequest req) =>
        {
            var project = req.Project ?? new BookProject();
            var report = KdpPrintMathService.RunPreflight(project, req.WordCount);
            return Results.Ok(report);
        });

        app.MapPost("/api/manuscript/export-epub", (ExportEpubRequest req) =>
        {
            var project = req.Project ?? new BookProject();
            var safeTitle = string.Concat((project.Metadata.Title ?? "book").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = project.ProjectId;
            var outPath = Path.Combine(ManuscriptService.GetDefaultManuscriptsDirectory(), $"{safeTitle}.epub");
            var res = EpubExporterService.Export(project, req.Content ?? string.Empty, outPath, req.Theme ?? "classic", req.ContentHtml);
            return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
        });

        app.MapPost("/api/manuscript/export-rtf", (ExportRichRequest req) =>
        {
            var project = req.Project ?? new BookProject();
            var safeTitle = string.Concat((project.Metadata.Title ?? "book").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = project.ProjectId;
            var outPath = Path.Combine(ManuscriptService.GetDefaultManuscriptsDirectory(), $"{safeTitle}.rtf");
            try
            {
                var saved = ManuscriptService.Save(outPath, req.Content ?? string.Empty, req.ContentHtml, project.ProjectId);
                return Results.Ok(new
                {
                    ok = true,
                    outputPath = saved.FilePath,
                    wordCount = saved.WordCount,
                    message = $"Exported format-preserving Rich Text (.rtf) to {saved.FilePath}"
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/manuscript/export-pdf", (ExportRichRequest req) =>
        {
            var project = req.Project ?? new BookProject();
            var safeTitle = string.Concat((project.Metadata.Title ?? "book").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = project.ProjectId;
            var outPath = Path.Combine(ManuscriptService.GetDefaultManuscriptsDirectory(), $"{safeTitle}-print.pdf");
            var source = !string.IsNullOrWhiteSpace(req.ContentHtml) ? req.ContentHtml! : (req.Content ?? string.Empty);
            var res = PrintPdfExporterService.Export(project, source, outPath);
            return res.Ok ? Results.Ok(res) : Results.BadRequest(res);
        });

        app.MapPost("/api/manuscript/export-html", (ExportRichRequest req) =>
        {
            var project = req.Project ?? new BookProject();
            var safeTitle = string.Concat((project.Metadata.Title ?? "book").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = project.ProjectId;
            var dir = ManuscriptService.GetDefaultManuscriptsDirectory();
            KdpAutomationService.ValidateUserDataDirectory(dir);
            Directory.CreateDirectory(dir);
            var outPath = Path.Combine(dir, $"{safeTitle}.html");
            var author = $"{project.Metadata.AuthorFirstName} {project.Metadata.AuthorLastName}".Trim();
            var bodyHtml = !string.IsNullOrWhiteSpace(req.ContentHtml)
                ? req.ContentHtml!
                : RichFormatConverter.PlainTextToRichHtml(req.Content);
            var htmlDoc = RichFormatConverter.BuildStandaloneHtmlDocument(project.Metadata.Title ?? "Untitled Manuscript", author, bodyHtml);
            File.WriteAllText(outPath, htmlDoc, new System.Text.UTF8Encoding(false));
            return Results.Ok(new
            {
                ok = true,
                outputPath = outPath,
                message = $"Exported standalone HTML book to {outPath}"
            });
        });

        app.MapPost("/api/manuscript/export-md", (ExportRichRequest req) =>
        {
            var project = req.Project ?? new BookProject();
            var safeTitle = string.Concat((project.Metadata.Title ?? "book").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = project.ProjectId;
            var dir = ManuscriptService.GetDefaultManuscriptsDirectory();
            KdpAutomationService.ValidateUserDataDirectory(dir);
            Directory.CreateDirectory(dir);
            var outPath = Path.Combine(dir, $"{safeTitle}.md");
            var blocks = !string.IsNullOrWhiteSpace(req.ContentHtml)
                ? RichFormatConverter.ParseHtmlToBlocks(req.ContentHtml!)
                : RichFormatConverter.ParsePlainTextToBlocks(req.Content ?? string.Empty);
            var md = RichFormatConverter.BlocksToMarkdown(blocks);
            File.WriteAllText(outPath, md, new System.Text.UTF8Encoding(false));
            return Results.Ok(new
            {
                ok = true,
                outputPath = outPath,
                message = $"Exported Markdown (.md) manuscript to {outPath}"
            });
        });

        app.MapPost("/api/manuscript/clean-paste", (CleanPasteRequest req) =>
        {
            var cleanedHtml = !string.IsNullOrWhiteSpace(req.Html)
                ? RichFormatConverter.SanitizeRichHtml(req.Html)
                : RichFormatConverter.PlainTextToRichHtml(req.Plain);
            var plain = RichFormatConverter.RichHtmlToPlainText(cleanedHtml);
            return Results.Ok(new { ok = true, html = cleanedHtml, plain });
        });

        app.MapPost("/api/editorial/review-chapter", async (ChapterReviewRequest req, GeminiPartnerService partner, ProjectStore store, CancellationToken ct) =>
        {
            var proj = !string.IsNullOrWhiteSpace(req.Project?.ProjectId)
                ? (store.GetProject(req.Project.ProjectId) ?? req.Project)
                : (req.Project ?? new BookProject());
            if (req.Project?.CraftPreferences is not null)
                proj.CraftPreferences = req.Project.CraftPreferences;

            var res = await partner.ReviewChapterWithCacheAsync(
                proj,
                req.ChapterKey ?? "full",
                req.ChapterHeading ?? "Chapter",
                req.ChapterText ?? string.Empty,
                req.Provider ?? proj.CraftPreferences?.PreferredAiProvider ?? "auto",
                req.ForceRefresh,
                store,
                ct).ConfigureAwait(false);
            return Results.Ok(res);
        });

        app.MapPost("/api/editorial/apply-patch", (ApplyPatchRequest req, ProjectStore store) =>
        {
            var proj = !string.IsNullOrWhiteSpace(req.ProjectId) ? store.GetProject(req.ProjectId) : null;
            if (proj is null)
                return Results.NotFound(new { ok = false, error = "Project not found." });

            var cacheKey = $"{(string.IsNullOrWhiteSpace(req.ChapterKey) ? "full" : req.ChapterKey)}:{req.SectionSha256}";
            EditorialPatchOp? op = null;
            if (proj.ReviewCache.TryGetValue(cacheKey, out var cached))
            {
                op = cached.PatchOps.FirstOrDefault(o => string.Equals(o.Id, req.PatchOpId, StringComparison.OrdinalIgnoreCase));
            }
            op ??= req.Op;
            if (op is null)
                return Results.BadRequest(new { ok = false, error = "Suggestion op not found." });

            // Always archive a non-destructive Time Machine snapshot BEFORE applying any splice!
            var snap = store.ArchiveRevisionSnapshot(
                proj,
                req.ChapterHeading ?? "Chapter",
                $"Before applying suggestion ({op.Reason}): \"{op.Anchor[..Math.Min(42, op.Anchor.Length)]}\"",
                req.ChapterText ?? string.Empty,
                req.ChapterHtml);

            if (!EditorialPatchService.TryApplyExactSplice(
                    req.ChapterText ?? string.Empty,
                    req.ChapterHtml,
                    op,
                    out var updatedText,
                    out var updatedHtml,
                    out var err))
            {
                return Results.BadRequest(new { ok = false, error = err, snapshot = snap });
            }

            if (proj.ReviewCache.TryGetValue(cacheKey, out var entry))
            {
                var target = entry.PatchOps.FirstOrDefault(o => string.Equals(o.Id, op.Id, StringComparison.OrdinalIgnoreCase));
                if (target is not null) target.Status = "applied";
                store.SaveProject(proj);
            }

            return Results.Ok(new
            {
                ok = true,
                updatedText,
                updatedHtml,
                snapshot = snap,
                message = "Applied suggestion cleanly (previous wording saved to Revision Time Machine)."
            });
        });

        app.MapPost("/api/editorial/dismiss-patch", (DismissPatchRequest req, ProjectStore store) =>
        {
            var proj = !string.IsNullOrWhiteSpace(req.ProjectId) ? store.GetProject(req.ProjectId) : null;
            if (proj is null) return Results.NotFound(new { ok = false });

            var cacheKey = $"{(string.IsNullOrWhiteSpace(req.ChapterKey) ? "full" : req.ChapterKey)}:{req.SectionSha256}";
            if (proj.ReviewCache.TryGetValue(cacheKey, out var entry))
            {
                var target = entry.PatchOps.FirstOrDefault(o => string.Equals(o.Id, req.PatchOpId, StringComparison.OrdinalIgnoreCase));
                if (target is not null) target.Status = "dismissed";
                store.SaveProject(proj);
            }
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/revisions/snapshot", (CreateSnapshotRequest req, ProjectStore store) =>
        {
            var proj = !string.IsNullOrWhiteSpace(req.ProjectId) ? store.GetProject(req.ProjectId) : null;
            if (proj is null) return Results.NotFound(new { ok = false, error = "Project not found." });
            var snap = store.ArchiveRevisionSnapshot(proj, req.ChapterHeading ?? "Full Manuscript", req.Note ?? "Manual checkpoint", req.Content ?? string.Empty, req.ContentHtml);
            return Results.Ok(new { ok = true, snapshot = snap, snapshots = proj.RevisionSnapshots });
        });

        app.MapPost("/api/revisions/restore", (RestoreSnapshotRequest req, ProjectStore store) =>
        {
            var proj = !string.IsNullOrWhiteSpace(req.ProjectId) ? store.GetProject(req.ProjectId) : null;
            if (proj is null) return Results.NotFound(new { ok = false, error = "Project not found." });
            var snap = store.FindRevisionSnapshot(proj, req.SnapshotId ?? string.Empty);
            if (snap is null) return Results.NotFound(new { ok = false, error = "Revision snapshot not found." });
            return Results.Ok(new { ok = true, snapshot = snap });
        });

        app.MapGet("/api/kdp/guard-status", (KdpDomSelectors selectors, ProjectStore store) => Results.Ok(new
        {
            stopBeforePublish = true,
            dryRun = true,
            phase1DomVerified = !selectors.HasUnverifiedPlaceholders(),
            userDataDir = KdpAutomationService.GetDefaultUserDataDir(),
            projectsDir = store.StoreDirectory,
            safeTerminus = "Save as Draft"
        }));

        app.MapGet("/api/projects", (ProjectStore store) => Results.Ok(store.ListProjects()));

        app.MapGet("/api/projects/{id}", (string id, ProjectStore store) =>
        {
            var project = store.GetProject(id);
            return project is null ? Results.NotFound(new { ok = false, error = "Project not found." }) : Results.Ok(project);
        });

        app.MapPost("/api/projects", (BookProject project, ProjectStore store) =>
        {
            var saved = store.SaveProject(project);
            return Results.Ok(saved);
        });

        app.MapPut("/api/projects/{id}", (string id, bool? lockManualEdits, BookProject project, ProjectStore store) =>
        {
            project.ProjectId = id;
            if (lockManualEdits == true)
            {
                ProjectStore.ApplyOneWayOverrideLock(project);
            }
            var saved = store.SaveProject(project);
            return Results.Ok(saved);
        });

        app.MapDelete("/api/projects/{id}", (string id, ProjectStore store) =>
        {
            var deleted = store.DeleteProject(id);
            return deleted
                ? Results.Ok(new { ok = true, projectId = id })
                : Results.NotFound(new { ok = false, error = "Project not found." });
        });

        app.MapGet("/api/system/file-info", (string? path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.Ok(new { exists = false, fileName = string.Empty, sizeBytes = 0L });
            }

            try
            {
                var info = new FileInfo(path.Trim());
                return Results.Ok(new
                {
                    exists = info.Exists,
                    fileName = info.Exists ? info.Name : Path.GetFileName(path.Trim()),
                    sizeBytes = info.Exists ? info.Length : 0L
                });
            }
            catch
            {
                return Results.Ok(new { exists = false, fileName = string.Empty, sizeBytes = 0L });
            }
        });

        app.MapGet("/api/system/image-preview", (string? path) =>
        {
            var trimmed = path?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || !File.Exists(trimmed))
            {
                return Results.NotFound();
            }

            var ext = Path.GetExtension(trimmed).ToLowerInvariant();
            var contentType = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".gif" => "image/gif",
                _ => null
            };

            return contentType is null ? Results.BadRequest() : Results.File(trimmed, contentType);
        });

        app.MapGet("/api/gemini/catalog", () => Results.Ok(new
        {
            partnerUrl = GeminiPromptCatalog.PartnerUrl,
            items = GeminiPromptCatalog.GetAll()
        }));

        app.MapPost("/api/gemini/render-prompt", (RenderPromptRequest request) =>
        {
            var rendered = GeminiPromptCatalog.Render(request.PromptId, request.Project, request.Excerpt);
            return Results.Ok(new
            {
                promptId = request.PromptId,
                partnerUrl = GeminiPromptCatalog.PartnerUrl,
                renderedPrompt = rendered
            });
        });

        app.MapPost("/api/gemini/open-partner", async (OpenGeminiRequest request, GeminiPartnerService partner, CancellationToken ct) =>
        {
            var result = await partner.OpenPartnerAsync(request.Prompt, cancellationToken: ct).ConfigureAwait(false);
            return Results.Ok(result);
        });

        app.MapGet("/api/manuscript", (string? path) =>
        {
            try
            {
                var doc = ManuscriptService.Load(path ?? string.Empty);
                return Results.Ok(doc);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/manuscript/save", (SaveManuscriptRequest request, ProjectStore store) =>
        {
            try
            {
                var targetPath = string.IsNullOrWhiteSpace(request.FilePath)
                    ? ManuscriptService.GetDefaultManuscriptPath(request.ProjectId ?? string.Empty)
                    : request.FilePath.Trim();

                if (request.CreateSnapshot && !string.IsNullOrWhiteSpace(request.ProjectId))
                {
                    var proj = store.GetProject(request.ProjectId);
                    if (proj is not null && !string.IsNullOrWhiteSpace(request.PreviousContent))
                    {
                        store.ArchiveRevisionSnapshot(proj, request.ChapterHeading ?? "Full Manuscript", "Before manual save", request.PreviousContent, request.PreviousContentHtml);
                    }
                }

                var saved = ManuscriptService.Save(targetPath, request.Content ?? string.Empty, request.ContentHtml, request.ProjectId);
                return Results.Ok(saved);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/gemini/inline-assist", async (InlineAssistRequest request, GeminiPartnerService partner, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.SelectedText))
            {
                return Results.BadRequest(new { ok = false, error = "Highlight a sentence or paragraph first." });
            }

            var prompt = GeminiPromptCatalog.RenderInlineEditPrompt(
                request.Mode ?? "rewrite",
                request.SelectedText,
                request.Project,
                request.SurroundingContext);

            var launch = await partner.OpenPartnerAsync(prompt, cancellationToken: ct).ConfigureAwait(false);
            return Results.Ok(new
            {
                launch.Succeeded,
                launch.PromptPrefilled,
                launch.Url,
                launch.Message,
                renderedPrompt = prompt
            });
        });

        app.MapPost("/api/manuscript/analyze", (AnalyzeManuscriptRequest request) =>
        {
            var result = ManuscriptAnalyzerService.Analyze(
                request.Content,
                request.Project,
                request.DocTitle,
                request.DocAuthor,
                request.SourceFileName);
            return Results.Ok(result);
        });

        app.MapPost("/api/manuscript/local-autofill", (LocalAutofillRequest request) =>
        {
            var project = request.Project ?? new BookProject();
            var text = request.ManuscriptText ?? string.Empty;
            var html = request.ManuscriptHtml ?? string.Empty;
            var format = string.Empty;
            var detectedVariant = string.Empty;
            var docTitle = string.Empty;
            var docAuthor = string.Empty;
            var sourceFileName = !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath)
                ? Path.GetFileName(project.Assets.ManuscriptPath)
                : string.Empty;

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath))
            {
                if (!File.Exists(project.Assets.ManuscriptPath))
                {
                    return Results.BadRequest(new
                    {
                        ok = false,
                        error = $"Attached manuscript file was not found on disk: {project.Assets.ManuscriptPath}"
                    });
                }

                try
                {
                    var loaded = ManuscriptService.Load(project.Assets.ManuscriptPath);
                    text = loaded.Content;
                    html = loaded.ContentHtml;
                    format = loaded.Format;
                    detectedVariant = loaded.DetectedVariant;
                    docTitle = loaded.DocTitle;
                    docAuthor = loaded.DocAuthor;
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        ok = false,
                        error = $"Could not read manuscript locally: {ex.Message}"
                    });
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    error = "No readable text found in the manuscript yet. Attach a .doc, .docx, .rtf, .pdf, .odt, .html, .md, or .txt manuscript (or write directly in Tab 2)."
                });
            }

            var analysis = ManuscriptAnalyzerService.Analyze(text, project, docTitle, docAuthor, sourceFileName);
            var unresolved = analysis.UnresolvedFields ?? [];
            var presetsApplied = analysis.PresetFieldsApplied ?? [];
            var unstructuredUsed = analysis.HeuristicScan?.UsedUnstructuredFallback ?? false;
            var formatLabel = string.IsNullOrWhiteSpace(format) ? "manuscript" : $".{format}" + (!string.IsNullOrWhiteSpace(detectedVariant) && detectedVariant != format ? $" ({detectedVariant})" : string.Empty);

            var msg = unstructuredUsed
                ? $"Absorbed unstructured {formatLabel} ({analysis.WordCount:N0} words) into {analysis.Sections.Count} editable draft bucket(s) — zero errors; replace any highlighted [CHANGE ME] presets whenever you're ready."
                : $"Local scan read {formatLabel} ({analysis.WordCount:N0} words, {analysis.Sections.Count} chapter(s)) offline — populated book details & chapters directly.";

            return Results.Ok(new
            {
                ok = true,
                source = "local",
                format,
                detectedVariant,
                wordCount = analysis.WordCount,
                manuscriptText = text,
                manuscriptHtml = html,
                analysis,
                unstructuredFallbackUsed = unstructuredUsed,
                heuristicScan = analysis.HeuristicScan,
                presetFieldsApplied = presetsApplied,
                suggestedTitle = analysis.SuggestedTitle,
                suggestedSubtitle = analysis.SuggestedSubtitle,
                suggestedAuthorFirstName = analysis.SuggestedAuthorFirstName,
                suggestedAuthorLastName = analysis.SuggestedAuthorLastName,
                blurbOptions = analysis.BlurbOptions,
                suggestedKeywords = analysis.SuggestedKeywords,
                suggestedCategories = analysis.SuggestedCategories ?? [],
                storyBibleEntries = analysis.SuggestedContinuityEntries,
                unresolvedFields = unresolved,
                message = msg
            });
        });

        var extensionFolder = Path.Combine(AppContext.BaseDirectory, "extension");

        app.MapGet("/api/extension/status", (BrowserExtensionBridgeService bridge) =>
            Results.Ok(bridge.GetStatusSnapshot(extensionFolder)));

        app.MapPost("/api/extension/heartbeat", (ExtensionHeartbeatRequest req, BrowserExtensionBridgeService bridge) =>
        {
            bridge.RecordHeartbeat(req.Version, req.Tabs);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/extension/next", (BrowserExtensionBridgeService bridge) =>
        {
            var job = bridge.DequeueNextJob();
            return job is null ? Results.Ok(new { id = 0 }) : Results.Ok(job);
        });

        app.MapPost("/api/extension/jobs/{id:long}", (long id, ExtensionJobResult result, BrowserExtensionBridgeService bridge) =>
        {
            var ok = bridge.CompleteJob(id, result);
            return Results.Ok(new { ok });
        });

        app.MapPost("/api/extension/copy-path", () =>
        {
            activeWindow?.CopyTextToClipboardSafe(extensionFolder);
            return Results.Ok(new { ok = true, extensionFolder });
        });

        app.MapPost("/api/extension/open-folder", () =>
        {
            // Explicitly triggered by user clicking "Show Extension Folder" in the Chrome Setup Assistant (Law 22 compliant).
            activeWindow?.CopyTextToClipboardSafe(extensionFolder);
            var opened = false;
            try
            {
                if (Directory.Exists(extensionFolder))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{extensionFolder}\"",
                        UseShellExecute = true
                    });
                    opened = true;
                }
            }
            catch { }

            return Results.Ok(new
            {
                ok = opened,
                extensionFolder,
                message = opened
                    ? $"Opened {extensionFolder} in File Explorer and copied its path to your clipboard."
                    : $"Extension folder not found at {extensionFolder}."
            });
        });

        app.MapPost("/api/extension/install-helper", (BrowserExtensionBridgeService bridge) =>
        {
            activeWindow?.CopyTextToClipboardSafe(extensionFolder);
            if (bridge.IsConnected)
            {
                return Results.Ok(new
                {
                    ok = true,
                    alreadyConnected = true,
                    extensionFolder,
                    message = "Your real Chrome is already connected via DTW Browser Bridge — no extra window needed."
                });
            }

            var (userDataDir, profileDirectory) = ResolveActiveChromeProfile();
            var opened = false;
            try
            {
                var chromeCandidates = new[]
                {
                    @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
                };
                var chromeExe = chromeCandidates.FirstOrDefault(File.Exists);
                if (!string.IsNullOrWhiteSpace(chromeExe))
                {
                    var args = new List<string>();
                    if (!string.IsNullOrWhiteSpace(userDataDir))
                        args.Add($"--user-data-dir=\"{userDataDir}\"");
                    if (!string.IsNullOrWhiteSpace(profileDirectory))
                        args.Add($"--profile-directory=\"{profileDirectory}\"");
                    args.Add("--new-tab");
                    args.Add("chrome://extensions");

                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = chromeExe,
                        Arguments = string.Join(" ", args),
                        UseShellExecute = true
                    });
                    opened = true;
                }
            }
            catch { }

            return Results.Ok(new
            {
                ok = true,
                opened,
                profileDirectory,
                extensionFolder,
                message = opened
                    ? $"Opened chrome://extensions as a new tab in your active Chrome ({profileDirectory}) and copied the extension folder to clipboard. Click Developer mode → Load unpacked → paste: {extensionFolder}"
                    : $"Copied extension folder to clipboard. Open chrome://extensions in your existing Chrome, enable Developer mode → Load unpacked → paste: {extensionFolder}"
            });
        });

        app.MapGet("/api/kdp/sales", (KdpSalesService sales) => Results.Ok(new
        {
            latest = sales.GetHistory().FirstOrDefault(),
            history = sales.GetHistory()
        }));

        app.MapPost("/api/kdp/sales/capture", async (BrowserExtensionBridgeService bridge, KdpSalesService sales, CancellationToken ct) =>
        {
            if (!bridge.IsConnected)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    error = "Connect your Chrome browser in the top bar first so DTW can read your already-logged-in KDP Reports dashboard."
                });
            }

            var res = await bridge.ExecuteJobAsync("kdp-capture-sales", timeout: TimeSpan.FromSeconds(30), cancellationToken: ct).ConfigureAwait(false);
            if (!res.Ok || string.IsNullOrWhiteSpace(res.Reply))
            {
                return Results.BadRequest(new { ok = false, error = string.IsNullOrWhiteSpace(res.Error) ? "Could not capture KDP Reports dashboard." : res.Error });
            }

            var snapshot = sales.SaveSnapshot(KdpSalesService.ParseDashboardText(res.Reply));
            return Results.Ok(new { ok = true, snapshot, history = sales.GetHistory() });
        });

        app.MapPost("/api/kdp/sales/import-csv", async (KdpSalesService sales) =>
        {
            if (activeWindow is null || activeWindow.IsDisposed)
            {
                return Results.BadRequest(new { ok = false, error = "Desktop file picker unavailable in headless mode." });
            }

            var selected = await activeWindow.PickLocalFileAsync(
                "Select Amazon KDP Sales / Royalty CSV Report",
                "KDP CSV Reports (*.csv)|*.csv|All Files (*.*)|*.*").ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(selected) || !File.Exists(selected))
            {
                return Results.Ok(new { ok = false, cancelled = true });
            }

            var csv = await File.ReadAllTextAsync(selected).ConfigureAwait(false);
            var snapshot = sales.SaveSnapshot(KdpSalesService.ParseCsv(csv, Path.GetFileName(selected)));
            return Results.Ok(new { ok = true, snapshot, history = sales.GetHistory() });
        });

        app.MapPost("/api/session/warmup", async (WarmupSessionRequest request, BrowserExtensionBridgeService bridge, CancellationToken ct) =>
        {
            if (!bridge.IsConnected)
            {
                return Results.BadRequest(new
                {
                    succeeded = false,
                    tabsWarmed = 0,
                    summary = "Click 'Connect My Chrome' in the top bar first so DTW warms up tabs inside your existing, already-logged-in Chrome window."
                });
            }

            var warmupPrompt = GeminiPromptCatalog.Render("editorial-warmup", request.Project);
            var res = await bridge.ExecuteJobAsync("warmup-tabs", warmupPrompt, request.Mode ?? "write-1tab", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return Results.Ok(new
            {
                succeeded = res.Ok,
                tabsWarmed = res.TabsWarmed,
                summary = res.Ok ? res.Reply : (string.IsNullOrWhiteSpace(res.Error) ? "Warmup failed." : res.Error)
            });
        });

        app.MapPost("/api/window/drag", () =>
        {
            activeWindow?.BeginNativeDrag();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/window/minimize", () =>
        {
            activeWindow?.MinimizeWindow();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/window/maximize", () =>
        {
            activeWindow?.ToggleMaximizeWindow();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/window/close", () =>
        {
            activeWindow?.CloseWindow();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/window/focus", () =>
        {
            activeWindow?.BringToFrontSafe();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/gemini/capture-cover", async (CaptureCoverRequest request, GeminiPartnerService partner, ProjectStore store, CancellationToken ct) =>
        {
            var project = request.Project ?? new BookProject();
            var prompt = request.CaptureExistingOnly
                ? null
                : (string.IsNullOrWhiteSpace(request.Prompt)
                    ? GeminiPromptCatalog.Render("cover-concept-main", project)
                    : request.Prompt);

            var result = await partner.GenerateOrCaptureCoverAsync(
                project,
                prompt,
                request.CaptureExistingOnly,
                cancellationToken: ct).ConfigureAwait(false);

            if (result.Succeeded && !string.IsNullOrWhiteSpace(result.SavedCoverPath) && !string.IsNullOrWhiteSpace(project.ProjectId))
            {
                project.Assets.CoverPath = result.SavedCoverPath;
                store.SaveProject(project);
            }

            return Results.Ok(result);
        });

        app.MapPost("/api/gemini/autofill-from-manuscript", async (FinalPassRequest request, GeminiPartnerService partner, CancellationToken ct) =>
        {
            var project = request.Project ?? new BookProject();
            var text = request.ManuscriptText;
            var docTitle = string.Empty;
            var docAuthor = string.Empty;
            var sourceFileName = !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath)
                ? Path.GetFileName(project.Assets.ManuscriptPath)
                : string.Empty;

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath))
            {
                try
                {
                    var loaded = ManuscriptService.Load(project.Assets.ManuscriptPath);
                    text = loaded.Content;
                    docTitle = loaded.DocTitle;
                    docAuthor = loaded.DocAuthor;
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        succeeded = false,
                        capturedFromGemini = false,
                        message = $"Could not read attached manuscript before sending to AI Partner: {ex.Message}"
                    });
                }
            }

            var proposal = await partner.AskAndCaptureAutofillAsync(
                project,
                text ?? string.Empty,
                cancellationToken: ct,
                docTitle: docTitle,
                docAuthor: docAuthor,
                sourceFileName: sourceFileName).ConfigureAwait(false);
            return Results.Ok(proposal);
        });

        app.MapPost("/api/gemini/final-editorial-pass", async (FinalPassRequest request, GeminiPartnerService partner, CancellationToken ct) =>
        {
            var prompt = GeminiPromptCatalog.RenderFinalEditorialPassPrompt(request.Project, request.ManuscriptText);
            var launch = await partner.OpenPartnerAsync(prompt, cancellationToken: ct).ConfigureAwait(false);
            return Results.Ok(new
            {
                launch.Succeeded,
                launch.PromptPrefilled,
                launch.Url,
                launch.Message,
                renderedPrompt = prompt
            });
        });

        app.MapGet("/api/projects/{id}/cover-preview", (string id, ProjectStore store) =>
        {
            var project = store.GetProject(id);
            var coverPath = project?.Assets.CoverPath?.Trim();
            if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
            {
                return Results.NotFound();
            }

            var ext = Path.GetExtension(coverPath).ToLowerInvariant();
            var contentType = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => null
            };

            return contentType is null ? Results.BadRequest() : Results.File(coverPath, contentType);
        });

        app.MapPost("/api/system/pick-file", async (PickFileRequest request) =>
        {
            if (activeWindow is null || activeWindow.IsDisposed)
            {
                return Results.Ok(new { cancelled = true, path = string.Empty, reason = "Desktop file dialog unavailable in headless mode." });
            }

            var isCover = string.Equals(request.Kind, "cover", StringComparison.OrdinalIgnoreCase);
            var title = isCover ? "Select Book Cover Image" : "Select Book Manuscript";
            var filter = isCover
                ? "Cover Files (*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.pdf)|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.pdf|All Files (*.*)|*.*"
                : "Manuscript Files (*.doc;*.docx;*.pdf;*.epub;*.odt;*.rtf;*.txt;*.md;*.html;*.htm)|*.doc;*.docx;*.pdf;*.epub;*.odt;*.rtf;*.txt;*.md;*.html;*.htm|All Files (*.*)|*.*";

            var selectedPath = await activeWindow.PickLocalFileAsync(title, filter).ConfigureAwait(false);
            return Results.Ok(new
            {
                cancelled = string.IsNullOrWhiteSpace(selectedPath),
                path = selectedPath ?? string.Empty
            });
        });

        app.MapPost("/api/kdp/simulate-draft", (BookProject project, KdpAutomationService automation) =>
        {
            project.Automation ??= new AutomationGuardOptions();
            project.Automation.StopBeforePublish = true;
            project.Automation.DryRun = true;
            project.Automation.ExplicitProductionPublishConfirmed = false;

            try
            {
                var result = automation.SimulateSafeDraftPipeline(project);
                return Results.Ok(result);
            }
            catch (KdpPublishGuardException ex)
            {
                return Results.BadRequest(new { ok = false, guarded = true, error = ex.Message });
            }
        });

        app.MapPost("/api/kdp/inspect-dom", async (BrowserExtensionBridgeService bridge, CancellationToken ct) =>
        {
            if (!bridge.IsConnected)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    error = "Click 'Connect My Chrome' in the top bar first so DTW inspects your already-open, logged-in Chrome KDP tab (no separate Chrome window)."
                });
            }

            var res = await bridge.ExecuteJobAsync("kdp-inspect-dom", timeout: TimeSpan.FromSeconds(25), cancellationToken: ct).ConfigureAwait(false);
            return res.Ok
                ? Results.Ok(new { ok = true, message = res.Reply })
                : Results.BadRequest(new { ok = false, error = res.Error });
        });

        app.MapGet("/api/projects/{id}/manuscript-bytes", (string id, ProjectStore store) =>
        {
            var proj = store.GetProject(id);
            if (proj is null || string.IsNullOrWhiteSpace(proj.Assets.ManuscriptPath) || !File.Exists(proj.Assets.ManuscriptPath))
                return Results.NotFound(new { ok = false, error = "Manuscript file not found on disk." });

            var full = Path.GetFullPath(proj.Assets.ManuscriptPath);
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var isPaperback = string.Equals(proj.Format, "paperback", StringComparison.OrdinalIgnoreCase);
            var uploadPath = full;
            // KDP warns against PDF for reflowable Kindle eBooks ("Do you have another format?").
            // Auto-export cleaned, chapter-structured .docx for eBooks while keeping .pdf for Paperback print layouts.
            var needsDocxConversion = isPaperback
                ? (ext != ".docx" && ext != ".pdf")
                : (ext != ".docx" && ext != ".epub");
            if (needsDocxConversion)
            {
                var doc = ManuscriptService.Load(full);
                var docxPath = Path.Combine(ManuscriptService.GetDefaultManuscriptsDirectory(), $"{proj.ProjectId}.docx");
                ManuscriptService.Save(docxPath, doc.Content, doc.ContentHtml, proj.ProjectId);
                uploadPath = docxPath;
                ext = ".docx";
            }

            var bytes = File.ReadAllBytes(uploadPath);
            var mime = ext switch
            {
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ".epub" => "application/epub+zip",
                ".pdf" => "application/pdf",
                _ => "application/octet-stream"
            };
            return Results.Ok(new { ok = true, fileName = Path.GetFileName(uploadPath), mimeType = mime, base64 = Convert.ToBase64String(bytes) });
        });

        app.MapGet("/api/projects/{id}/cover-bytes", (string id, ProjectStore store) =>
        {
            var proj = store.GetProject(id);
            if (proj is null || string.IsNullOrWhiteSpace(proj.Assets.CoverPath) || !File.Exists(proj.Assets.CoverPath))
                return Results.NotFound(new { ok = false, error = "Cover image not found on disk." });

            var full = Path.GetFullPath(proj.Assets.CoverPath);
            var ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext is ".png" or ".webp" or ".bmp" or ".gif")
            {
                try
                {
                    using var img = System.Drawing.Image.FromFile(full);
                    using var ms = new MemoryStream();
                    img.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                    var jpgName = Path.GetFileNameWithoutExtension(full) + ".jpg";
                    return Results.Ok(new { ok = true, fileName = jpgName, mimeType = "image/jpeg", base64 = Convert.ToBase64String(ms.ToArray()) });
                }
                catch
                {
                    // Fall back to raw bytes if GDI+ cannot decode this image format.
                }
            }

            var bytes = File.ReadAllBytes(full);
            var mime = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".tif" or ".tiff" => "image/tiff",
                ".pdf" => "application/pdf",
                _ => "application/octet-stream"
            };
            return Results.Ok(new { ok = true, fileName = Path.GetFileName(full), mimeType = mime, isPdf = ext == ".pdf", base64 = Convert.ToBase64String(bytes) });
        });

        app.MapPost("/api/kdp/run-draft", async (BookProject project, BrowserExtensionBridgeService bridge, ProjectStore store, CancellationToken ct) =>
        {
            // Always enforce StopBeforePublish = true on the local draft-run endpoint.
            project.Automation ??= new AutomationGuardOptions();
            project.Automation.StopBeforePublish = true;
            project.Automation.DryRun = true;
            project.Automation.ExplicitProductionPublishConfirmed = false;

            if (!bridge.IsConnected)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    guarded = true,
                    error = "Click 'Connect My Chrome' in the top bar first so DTW uses your ALREADY-OPEN, ALREADY-LOGGED-IN Chrome KDP tab (never opens a second Chrome window)."
                });
            }

            // Zero-multi-click enrichment: auto-fill missing keywords, blurb, explicit-content, Amazon-comp price, and AI provenance before filling KDP
            var explicitReason = "No sexually explicit adult content detected.";
            var pricingRationale = string.Empty;
            var aiRationale = string.Empty;
            if (!string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath))
            {
                try
                {
                    var doc = ManuscriptService.Load(project.Assets.ManuscriptPath);
                    var analysis = ManuscriptAnalyzerService.Analyze(doc.Content, project);
                    if (project.Metadata.Keywords.Count == 0 && analysis.SuggestedKeywords.Count > 0)
                        project.Metadata.Keywords = analysis.SuggestedKeywords.Take(7).ToList();
                    if (string.IsNullOrWhiteSpace(project.Metadata.DescriptionHtml) && analysis.BlurbOptions.Count > 0)
                        project.Metadata.DescriptionHtml = analysis.BlurbOptions[0].BlurbHtml;
                    if (!project.Metadata.AdultContent && analysis.ExplicitContentDetected)
                        project.Metadata.AdultContent = true;
                    explicitReason = analysis.ExplicitContentReason;

                    if (analysis.SuggestedPricing is not null)
                    {
                        project.Pricing ??= new BookPricing();
                        if (project.Pricing.ListPriceGbp <= 0)
                            project.Pricing.ListPriceGbp = analysis.SuggestedPricing.SuggestedPriceGbp;
                        if (string.IsNullOrWhiteSpace(project.Pricing.RoyaltyPlan))
                            project.Pricing.RoyaltyPlan = analysis.SuggestedPricing.RoyaltyPlan;
                        pricingRationale = analysis.SuggestedPricing.Rationale;
                    }

                    if (analysis.SuggestedAiDisclosure is not null)
                    {
                        project.Metadata.AiDisclosure ??= new AiDisclosureSettings();
                        if (string.IsNullOrWhiteSpace(project.Metadata.AiDisclosure.Text))
                            project.Metadata.AiDisclosure.Text = analysis.SuggestedAiDisclosure.TextLevel;
                        if (string.IsNullOrWhiteSpace(project.Metadata.AiDisclosure.Images) || project.Metadata.AiDisclosure.Images == "None")
                            project.Metadata.AiDisclosure.Images = analysis.SuggestedAiDisclosure.ImagesLevel;
                        if (string.IsNullOrWhiteSpace(project.Metadata.AiDisclosure.Translations))
                            project.Metadata.AiDisclosure.Translations = analysis.SuggestedAiDisclosure.TranslationsLevel;
                        aiRationale = analysis.SuggestedAiDisclosure.Rationale;
                    }

                    store.SaveProject(project);
                }
                catch { /* proceed with existing project metadata */ }
            }

            var hasManuscript = !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath);
            var hasCover = !string.IsNullOrWhiteSpace(project.Assets.CoverPath) && File.Exists(project.Assets.CoverPath);

            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                projectId = project.ProjectId,
                format = project.Format,
                language = project.Metadata.Language,
                title = project.Metadata.Title,
                subtitle = project.Metadata.Subtitle,
                authorFirstName = project.Metadata.AuthorFirstName,
                authorLastName = project.Metadata.AuthorLastName,
                descriptionHtml = project.Metadata.DescriptionHtml,
                keywords = project.Metadata.Keywords,
                categories = project.Metadata.Categories,
                adultContent = project.Metadata.AdultContent,
                explicitReason,
                pricingRationale,
                aiRationale,
                aiDisclosure = new
                {
                    text = project.Metadata.AiDisclosure?.Text ?? "None",
                    images = project.Metadata.AiDisclosure?.Images ?? "None",
                    translations = project.Metadata.AiDisclosure?.Translations ?? "None"
                },
                enableDrm = project.Assets.EnableDrm,
                paperback = new
                {
                    useFreeKdpIsbn = project.Paperback?.UseFreeKdpIsbn ?? true,
                    inkAndPaperType = project.Paperback?.InkAndPaperType ?? "Black & white interior with cream paper",
                    trimSize = project.Paperback?.TrimSize ?? "6 x 9 in",
                    bleed = project.Paperback?.Bleed ?? "No Bleed",
                    coverFinish = project.Paperback?.CoverFinish ?? "Matte"
                },
                marketplace = project.Pricing?.Marketplace ?? "amazon.co.uk",
                royaltyPlan = project.Pricing?.RoyaltyPlan ?? "70",
                listPriceGbp = project.Pricing?.ListPriceGbp ?? (string.Equals(project.Format, "paperback", StringComparison.OrdinalIgnoreCase) ? 8.99m : 2.99m),
                enrollKdpSelect = project.Pricing?.EnrollKdpSelect ?? false,
                hasManuscript,
                hasCover
            });

            var res = await bridge.ExecuteJobAsync("kdp-draft-run", prompt: payload, timeout: TimeSpan.FromSeconds(75), cancellationToken: ct).ConfigureAwait(false);
            if (!res.Ok)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    guarded = true,
                    error = string.IsNullOrWhiteSpace(res.Error) ? "Could not drive your Chrome KDP tab." : res.Error
                });
            }

            var logs = new[]
            {
                new { timestampUtc = DateTimeOffset.UtcNow, stage = "HardStopGuard", message = "StopBeforePublish=true enforced inside your real Chrome KDP tab — Publish will never be clicked.", isGuardEvent = true },
                new { timestampUtc = DateTimeOffset.UtcNow, stage = "KdpChromeBridge", message = res.Reply, isGuardEvent = false }
            };

            return Results.Ok(new
            {
                ok = true,
                succeeded = true,
                stoppedAtSafeDraft = true,
                message = res.Reply,
                logs
            });
        });

        if (serverOnly)
        {
            app.Run();
            return;
        }

        app.StartAsync().GetAwaiter().GetResult();

        try
        {
            ApplicationConfiguration.Initialize();
            activeWindow = new MainWindow(serverUrl);
            Application.Run(activeWindow);
        }
        finally
        {
            try
            {
                app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            }
            catch
            {
                // Clean exit on window close.
            }
        }
    }

    private static int ResolveAvailableLoopbackPort(int preferredPort)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, preferredPort);
            listener.Start();
            listener.Stop();
            return preferredPort;
        }
        catch (SocketException)
        {
            using var ephemeral = new TcpListener(IPAddress.Loopback, 0);
            ephemeral.Start();
            var assigned = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
            ephemeral.Stop();
            return assigned;
        }
    }

    private static (string UserDataDir, string ProfileDirectory) ResolveActiveChromeProfile()
    {
        var userDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Google",
            "Chrome",
            "User Data");

        var profileDirectory = "Default";
        try
        {
            var localStatePath = Path.Combine(userDataDir, "Local State");
            if (File.Exists(localStatePath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(localStatePath));
                if (doc.RootElement.TryGetProperty("profile", out var profileObj))
                {
                    if (profileObj.TryGetProperty("last_used", out var lastUsed) &&
                        !string.IsNullOrWhiteSpace(lastUsed.GetString()))
                    {
                        profileDirectory = lastUsed.GetString()!;
                    }
                    else if (profileObj.TryGetProperty("last_active_profiles", out var activeProfiles) &&
                             activeProfiles.ValueKind == System.Text.Json.JsonValueKind.Array &&
                             activeProfiles.GetArrayLength() > 0 &&
                             !string.IsNullOrWhiteSpace(activeProfiles[0].GetString()))
                    {
                        profileDirectory = activeProfiles[0].GetString()!;
                    }
                }
            }
        }
        catch
        {
            // Fall back cleanly to Default profile.
        }

        return (Directory.Exists(userDataDir) ? userDataDir : string.Empty, profileDirectory);
    }

    private sealed record PickFileRequest(string Kind);
    private sealed record RenderPromptRequest(string PromptId, BookProject? Project, string? Excerpt);
    private sealed record OpenGeminiRequest(string? Prompt);
    private sealed record SaveManuscriptRequest(
        string? ProjectId,
        string? FilePath,
        string? Content,
        string? ContentHtml = null,
        bool CreateSnapshot = false,
        string? ChapterHeading = null,
        string? PreviousContent = null,
        string? PreviousContentHtml = null);
    private sealed record InlineAssistRequest(string? Mode, string? SelectedText, BookProject? Project, string? SurroundingContext);
    private sealed record AnalyzeManuscriptRequest(
        string? Content,
        BookProject? Project,
        string? DocTitle = null,
        string? DocAuthor = null,
        string? SourceFileName = null);
    private sealed record LocalAutofillRequest(BookProject? Project, string? ManuscriptText, string? ManuscriptHtml = null);
    private sealed record WarmupSessionRequest(string? Mode, BookProject? Project);
    private sealed record FinalPassRequest(BookProject? Project, string? ManuscriptText);
    private sealed record CaptureCoverRequest(BookProject? Project, string? Prompt, bool CaptureExistingOnly = false);
    private sealed record ExtensionHeartbeatRequest(string? Version, List<ExtensionTabSummary>? Tabs);
    private sealed record UpdateDownloadRequest(string? Destination, string? DownloadUrl, string? Version);
    private sealed record PortableExportRequest(string? TargetRoot, string? Theme, bool IncludeInstaller = true);
    private sealed record PortableImportRequest(string? SourceRoot);
    private sealed record PreflightRequest(BookProject? Project, int WordCount);
    private sealed record ExportEpubRequest(BookProject? Project, string? Content, string? Theme, string? ContentHtml = null);
    private sealed record ExportRichRequest(BookProject? Project, string? Content, string? ContentHtml = null);
    private sealed record CleanPasteRequest(string? Html, string? Plain);
    private sealed record ChapterReviewRequest(BookProject? Project, string? ChapterKey, string? ChapterHeading, string? ChapterText, string? Provider = "auto", bool ForceRefresh = false);
    private sealed record ApplyPatchRequest(string? ProjectId, string? ChapterKey, string? ChapterHeading, string? SectionSha256, string? PatchOpId, string? ChapterText, string? ChapterHtml, EditorialPatchOp? Op = null);
    private sealed record DismissPatchRequest(string? ProjectId, string? ChapterKey, string? SectionSha256, string? PatchOpId);
    private sealed record CreateSnapshotRequest(string? ProjectId, string? ChapterHeading, string? Note, string? Content, string? ContentHtml = null);
    private sealed record RestoreSnapshotRequest(string? ProjectId, string? SnapshotId);
}
