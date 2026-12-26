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

        builder.Services.AddSingleton(_ => new ProjectStore());
        builder.Services.AddSingleton(_ => KdpDomSelectors.CreateDefaultLiveSelectors());
        builder.Services.AddSingleton<PersistentBrowserSession>();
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
            version = "0.7.0",
            loopbackOnly = true,
            url = serverUrl,
            geminiPartnerUrl = GeminiPromptCatalog.PartnerUrl,
            timestampUtc = DateTimeOffset.UtcNow
        }));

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

        app.MapPut("/api/projects/{id}", (string id, BookProject project, ProjectStore store) =>
        {
            project.ProjectId = id;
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

        app.MapPost("/api/manuscript/save", (SaveManuscriptRequest request) =>
        {
            try
            {
                var targetPath = string.IsNullOrWhiteSpace(request.FilePath)
                    ? ManuscriptService.GetDefaultManuscriptPath(request.ProjectId ?? string.Empty)
                    : request.FilePath.Trim();

                var saved = ManuscriptService.Save(targetPath, request.Content ?? string.Empty);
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
            var result = ManuscriptAnalyzerService.Analyze(request.Content, request.Project);
            return Results.Ok(result);
        });

        app.MapPost("/api/session/warmup", async (WarmupSessionRequest request, PersistentBrowserSession browser, CancellationToken ct) =>
        {
            try
            {
                var warmupPrompt = GeminiPromptCatalog.Render("editorial-warmup", request.Project);
                var (ok, tabsWarmed, summary) = await browser.WarmupWorkflowTabsAsync(
                    request.Mode ?? "write-1tab",
                    warmupPrompt,
                    cancellationToken: ct).ConfigureAwait(false);
                return Results.Ok(new { succeeded = ok, tabsWarmed, summary });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { succeeded = false, tabsWarmed = 0, summary = $"Warmup failed: {ex.Message}" });
            }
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
            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath))
            {
                try
                {
                    text = ManuscriptService.Load(project.Assets.ManuscriptPath).Content;
                }
                catch { }
            }

            var proposal = await partner.AskAndCaptureAutofillAsync(project, text ?? string.Empty, cancellationToken: ct).ConfigureAwait(false);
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
                ? "Cover Images (*.jpg;*.jpeg;*.png;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.webp;*.bmp|All Files (*.*)|*.*"
                : "Manuscript Files (*.pdf;*.docx;*.epub;*.odt;*.rtf;*.txt;*.md;*.html;*.htm)|*.pdf;*.docx;*.epub;*.odt;*.rtf;*.txt;*.md;*.html;*.htm|All Files (*.*)|*.*";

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

        app.MapPost("/api/kdp/inspect-dom", async (KdpAutomationService automation, CancellationToken ct) =>
        {
            try
            {
                var result = await automation.InspectKdpDomAsync(cancellationToken: ct).ConfigureAwait(false);
                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/kdp/run-draft", async (BookProject project, KdpAutomationService automation, CancellationToken ct) =>
        {
            // Always enforce StopBeforePublish = true on the local draft-run endpoint.
            project.Automation ??= new AutomationGuardOptions();
            project.Automation.StopBeforePublish = true;
            project.Automation.DryRun = true;
            project.Automation.ExplicitProductionPublishConfirmed = false;

            try
            {
                var result = await automation.RunUploadPipelineAsync(project, cancellationToken: ct).ConfigureAwait(false);
                return Results.Ok(result);
            }
            catch (KdpPublishGuardException ex)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    guarded = true,
                    error = ex.Message
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new
                {
                    ok = false,
                    guarded = false,
                    error = $"KDP browser automation paused: {ex.Message}"
                });
            }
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

    private sealed record PickFileRequest(string Kind);
    private sealed record RenderPromptRequest(string PromptId, BookProject? Project, string? Excerpt);
    private sealed record OpenGeminiRequest(string? Prompt);
    private sealed record SaveManuscriptRequest(string? ProjectId, string? FilePath, string? Content);
    private sealed record InlineAssistRequest(string? Mode, string? SelectedText, BookProject? Project, string? SurroundingContext);
    private sealed record AnalyzeManuscriptRequest(string? Content, BookProject? Project);
    private sealed record WarmupSessionRequest(string? Mode, BookProject? Project);
    private sealed record FinalPassRequest(BookProject? Project, string? ManuscriptText);
    private sealed record CaptureCoverRequest(BookProject? Project, string? Prompt, bool CaptureExistingOnly = false);
}
