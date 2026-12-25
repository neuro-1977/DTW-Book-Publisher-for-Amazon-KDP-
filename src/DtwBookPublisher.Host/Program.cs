using DtwBookPublisher.Core.Models;
using DtwBookPublisher.Core.Services;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://127.0.0.1:5215");

builder.Services.AddSingleton(_ => new ProjectStore());
builder.Services.AddSingleton(_ => new KdpDomSelectors());
builder.Services.AddSingleton<KdpAutomationService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new
{
    ok = true,
    service = "DtwBookPublisher.Host",
    loopbackOnly = true,
    timestampUtc = DateTimeOffset.UtcNow
}));

app.MapGet("/api/kdp/guard-status", (KdpDomSelectors selectors) => Results.Ok(new
{
    stopBeforePublish = true,
    dryRun = true,
    phase1DomVerified = !selectors.HasUnverifiedPlaceholders(),
    userDataDir = KdpAutomationService.GetDefaultUserDataDir(),
    safeTerminus = "Save as Draft"
}));

app.MapGet("/api/projects", (ProjectStore store) => Results.Ok(store.ListProjects()));

app.MapPost("/api/projects", (BookProject project, ProjectStore store) =>
{
    project.Automation ??= new AutomationGuardOptions();
    project.Automation.StopBeforePublish = true;
    project.Automation.DryRun = true;
    var saved = store.SaveProject(project);
    return Results.Ok(saved);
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
});

app.Run();
