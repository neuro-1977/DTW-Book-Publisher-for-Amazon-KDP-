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
        project.UserLockedFields = (project.UserLockedFields ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        project.CustomChapterHeadings ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>
    /// One-way override sovereignty lock: marks every non-empty, non-preset metadata field
    /// currently saved by the author as user-owned so future re-scans or imports never revert them.
    /// </summary>
    public static void ApplyOneWayOverrideLock(BookProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var locked = new HashSet<string>(project.UserLockedFields ?? [], StringComparer.OrdinalIgnoreCase);

        void LockIfOwned(string key, string? value)
        {
            if (!ManuscriptAnalyzerService.IsBlankOrPreset(value) &&
                !(key == "title" && ManuscriptAnalyzerService.IsPlaceholderTitle(value)))
            {
                locked.Add(key);
            }
        }

        LockIfOwned("title", project.Metadata.Title);
        LockIfOwned("subtitle", project.Metadata.Subtitle);
        LockIfOwned("authorFirstName", project.Metadata.AuthorFirstName);
        LockIfOwned("authorLastName", project.Metadata.AuthorLastName);
        LockIfOwned("descriptionHtml", project.Metadata.DescriptionHtml);
        if (project.Metadata.Keywords.Any(k => !ManuscriptAnalyzerService.IsBlankOrPreset(k)))
            locked.Add("keywords");
        if (project.Metadata.Categories.Any(c => !ManuscriptAnalyzerService.IsBlankOrPreset(c)))
            locked.Add("categories");

        project.UserLockedFields = locked.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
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

    /// <summary>
    /// Non-destructive Time Machine snapshot (modeled on Serenity's bookshelf-revision-archive).
    /// Archives the previous chapter/manuscript body before applying edits or editorial suggestions.
    /// </summary>
    public ChapterRevisionSnapshot ArchiveRevisionSnapshot(
        BookProject project,
        string chapterHeading,
        string note,
        string content,
        string? contentHtml = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        project.RevisionSnapshots ??= [];

        var snapshot = new ChapterRevisionSnapshot
        {
            SnapshotId = Guid.NewGuid().ToString("N")[..10],
            CreatedAtUtc = DateTimeOffset.UtcNow,
            ChapterHeading = string.IsNullOrWhiteSpace(chapterHeading) ? "Full Manuscript" : chapterHeading.Trim(),
            Note = string.IsNullOrWhiteSpace(note) ? "Saved snapshot" : note.Trim(),
            Content = content ?? string.Empty,
            ContentHtml = contentHtml ?? string.Empty,
            WordCount = ManuscriptService.CountWords(content)
        };

        project.RevisionSnapshots.Insert(0, snapshot);
        if (project.RevisionSnapshots.Count > 60)
        {
            project.RevisionSnapshots = project.RevisionSnapshots.Take(60).ToList();
        }

        SaveProject(project);
        return snapshot;
    }

    public ChapterRevisionSnapshot? FindRevisionSnapshot(BookProject project, string snapshotId)
    {
        return project?.RevisionSnapshots?.FirstOrDefault(s =>
            string.Equals(s.SnapshotId, snapshotId, StringComparison.OrdinalIgnoreCase));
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
