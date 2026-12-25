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

    public ProjectStore(string? storeDirectory = null)
    {
        var target = string.IsNullOrWhiteSpace(storeDirectory)
            ? GetDefaultStoreDirectory()
            : storeDirectory;

        KdpAutomationService.ValidateUserDataDirectory(target);
        _storeDirectory = Path.GetFullPath(target);
    }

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
            var json = File.ReadAllText(file);
            var project = JsonSerializer.Deserialize<BookProject>(json, JsonOptions);
            if (project is not null)
            {
                items.Add(project);
            }
        }

        return items.OrderByDescending(p => p.UpdatedAtUtc).ToList();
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

        // Force safe guard defaults on newly saved projects unless explicitly unlocked.
        project.Automation ??= new AutomationGuardOptions();
        project.UpdatedAtUtc = DateTimeOffset.UtcNow;

        Directory.CreateDirectory(_storeDirectory);
        var path = Path.Combine(_storeDirectory, $"{project.ProjectId}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(project, JsonOptions));
        return project;
    }
}
