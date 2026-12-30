using System.Text.Json;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

/// <summary>
/// Persists BookProject records strictly outside any Git working tree.
/// </summary>
public sealed class ProjectStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storeDirectory;
    private readonly object _ioLock = new();

    public ProjectStore(string? storeDirectory = null)
    {
        var target = string.IsNullOrWhiteSpace(storeDirectory)
            ? GetDefaultStoreDirectory()
            : storeDirectory;

        KdpAutomationService.ValidateUserDataDirectory(target);
        _storeDirectory = Path.GetFullPath(target);
    }

    public string StoreDirectory => _storeDirectory;

    public static string GetDefaultStoreDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DtwBookPublisher", "projects");
    }

    public IReadOnlyList<BookProject> ListProjects()
    {
        if (!Directory.Exists(_storeDirectory))
        {
            return Array.Empty<BookProject>();
        }

        var items = new List<BookProject>();
        foreach (var file in Directory.EnumerateFiles(_storeDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var json = File.ReadAllText(file);
                var project = JsonSerializer.Deserialize<BookProject>(json, JsonOptions);
                if (project is not null)
                {
                    items.Add(project);
                }
            }
            catch
            {
                // Skip unreadable/corrupt local draft files rather than crashing the shelf.
            }
        }

        return items.OrderByDescending(p => p.UpdatedAtUtc).ToList();
    }

    public BookProject? GetProject(string projectId)
    {
        if (!TryResolveProjectFilePath(projectId, out var path) || !File.Exists(path))
        {
            return null;
        }

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<BookProject>(json, JsonOptions);
    }

    public BookProject SaveProject(BookProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (string.IsNullOrWhiteSpace(project.ProjectId) || !Guid.TryParse(project.ProjectId, out var parsed))
        {
            project.ProjectId = Guid.NewGuid().ToString();
        }
        else
        {
            project.ProjectId = parsed.ToString();
        }

        // Force safe guard defaults on saved projects unless explicitly unlocked.
        project.Automation ??= new AutomationGuardOptions();
        project.Automation.StopBeforePublish = true;
        project.Automation.DryRun = true;
        project.Automation.ExplicitProductionPublishConfirmed = false;
        project.UpdatedAtUtc = DateTimeOffset.UtcNow;

        lock (_ioLock)
        {
            Directory.CreateDirectory(_storeDirectory);
            var path = Path.Combine(_storeDirectory, $"{project.ProjectId}.json");
            var tmpPath = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(tmpPath, JsonSerializer.Serialize(project, JsonOptions));
                File.Move(tmpPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
        return project;
    }

    public bool DeleteProject(string projectId)
    {
        if (!TryResolveProjectFilePath(projectId, out var path) || !File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private bool TryResolveProjectFilePath(string projectId, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(projectId) || !Guid.TryParse(projectId, out var parsed))
        {
            return false;
        }

        path = Path.Combine(_storeDirectory, $"{parsed}.json");
        return true;
    }
}
