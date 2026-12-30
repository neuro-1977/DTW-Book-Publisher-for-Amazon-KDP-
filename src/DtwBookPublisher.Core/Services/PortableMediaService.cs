using System.Text.Json;
using System.Text.Json.Serialization;
using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record RemovableDriveInfo(
    string RootPath,
    string VolumeLabel,
    long FreeBytes,
    long TotalBytes,
    bool HasExistingBookshelf,
    int ExistingBookCount);

public sealed record PortableStudioSettings(
    string Theme = "dark",
    string LastExportedUtc = "",
    string AppVersion = "1.0.0");

public sealed record PortableExportResult(
    bool Ok,
    string BookshelfFolder,
    int BooksExported,
    int ManuscriptsCopied,
    int CoversCopied,
    bool SalesCopied,
    bool SettingsSaved,
    bool InstallerCopied,
    string Message,
    string Error);

public sealed record PortableImportResult(
    bool Ok,
    string BookshelfFolder,
    int BooksImported,
    int ManuscriptsRestored,
    int CoversRestored,
    bool SalesRestored,
    PortableStudioSettings? Settings,
    string Message,
    string Error);

/// <summary>
/// "Bookshelf on the Go" — exports and restores a self-contained portable DTW Bookshelf
/// (projects, manuscripts, covers, KDP sales history, studio settings, and optional installer)
/// to/from removable USB media. Never copies browser profiles, cookies, or credentials.
/// </summary>
public sealed class PortableMediaService
{
    public const string BookshelfDirName = "DTW-Bookshelf";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public IReadOnlyList<RemovableDriveInfo> ListRemovableDrives()
    {
        var list = new List<RemovableDriveInfo>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady)
                    continue;

                var root = drive.RootDirectory.FullName;
                var shelfDir = Path.Combine(root, BookshelfDirName);
                var projectsDir = Path.Combine(shelfDir, "projects");
                var existingCount = Directory.Exists(projectsDir)
                    ? Directory.GetFiles(projectsDir, "*.json").Length
                    : 0;

                list.Add(new RemovableDriveInfo(
                    RootPath: root,
                    VolumeLabel: string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "USB Drive" : drive.VolumeLabel,
                    FreeBytes: drive.AvailableFreeSpace,
                    TotalBytes: drive.TotalSize,
                    HasExistingBookshelf: Directory.Exists(shelfDir),
                    ExistingBookCount: existingCount));
            }
        }
        catch
        {
            // Ignore transient drive enumeration errors.
        }

        return list;
    }

    public PortableExportResult ExportToPortableRoot(
        string targetRoot,
        ProjectStore store,
        KdpSalesService salesService,
        PortableStudioSettings settings,
        bool includeInstaller = true)
    {
        if (string.IsNullOrWhiteSpace(targetRoot) || !Directory.Exists(targetRoot))
        {
            return new PortableExportResult(false, string.Empty, 0, 0, 0, false, false, false, string.Empty,
                "Selected USB drive or folder is not available. Please plug in the removable drive and try again.");
        }

        var shelfDir = Path.Combine(targetRoot.Trim(), BookshelfDirName);
        var projectsDir = Path.Combine(shelfDir, "projects");
        var manuscriptsDir = Path.Combine(shelfDir, "manuscripts");
        var coversDir = Path.Combine(shelfDir, "covers");

        try
        {
            Directory.CreateDirectory(projectsDir);
            Directory.CreateDirectory(manuscriptsDir);
            Directory.CreateDirectory(coversDir);

            var projects = store.ListProjects();
            var booksExported = 0;
            var manuscriptsCopied = 0;
            var coversCopied = 0;

            foreach (var proj in projects)
            {
                // Deep-clone via JSON so we never mutate live local paths
                var cloneJson = JsonSerializer.Serialize(proj, JsonOptions);
                var portableProj = JsonSerializer.Deserialize<BookProject>(cloneJson, JsonOptions)!;

                if (!string.IsNullOrWhiteSpace(proj.Assets.ManuscriptPath) && File.Exists(proj.Assets.ManuscriptPath))
                {
                    var ext = Path.GetExtension(proj.Assets.ManuscriptPath);
                    var safeName = SanitizeFileName($"{proj.ProjectId}_manuscript{ext}");
                    var dest = Path.Combine(manuscriptsDir, safeName);
                    File.Copy(proj.Assets.ManuscriptPath, dest, overwrite: true);
                    portableProj.Assets.ManuscriptPath = Path.Combine("manuscripts", safeName);
                    manuscriptsCopied++;
                }

                if (!string.IsNullOrWhiteSpace(proj.Assets.CoverPath) && File.Exists(proj.Assets.CoverPath))
                {
                    var ext = Path.GetExtension(proj.Assets.CoverPath);
                    var safeName = SanitizeFileName($"{proj.ProjectId}_cover{ext}");
                    var dest = Path.Combine(coversDir, safeName);
                    File.Copy(proj.Assets.CoverPath, dest, overwrite: true);
                    portableProj.Assets.CoverPath = Path.Combine("covers", safeName);
                    coversCopied++;
                }

                var projPath = Path.Combine(projectsDir, $"{SanitizeFileName(proj.ProjectId)}.json");
                File.WriteAllText(projPath, JsonSerializer.Serialize(portableProj, JsonOptions));
                booksExported++;
            }

            // Export KDP sales history if present
            var salesCopied = false;
            var salesHistory = salesService.GetHistory();
            if (salesHistory.Count > 0)
            {
                var salesPath = Path.Combine(shelfDir, "sales-history.json");
                File.WriteAllText(salesPath, JsonSerializer.Serialize(salesHistory, JsonOptions));
                salesCopied = true;
            }

            // Export studio settings
            var settingsPayload = settings with { LastExportedUtc = DateTimeOffset.UtcNow.ToString("O") };
            File.WriteAllText(Path.Combine(shelfDir, "settings.json"), JsonSerializer.Serialize(settingsPayload, JsonOptions));

            // Write a clear, plain-English quick-start guide on the USB drive
            var startHere = $"""
                DTW BOOK PUBLISHER — BOOKSHELF ON THE GO
                Exported: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC
                Books included: {booksExported}

                HOW TO USE THIS USB DRIVE ON ANY WINDOWS COMPUTER:
                1. If DTW Book Publisher is not installed on that computer yet,
                   double-click "DTWBookPublisher-Setup.exe" inside this folder
                   (or download the latest release from GitHub).
                2. Open DTW Book Publisher and click "USB BOOKSHELF" in the top bar.
                3. Click "Load Bookshelf from USB" to restore all your books,
                   manuscripts, covers, sales history, and colour theme right where you left off.
                4. When you finish writing, click "USB BOOKSHELF" -> "Export to Removable Media"
                   to save your latest edits safely back onto this USB drive.

                Note: Your Amazon passwords and browser login stay safely inside Chrome on each computer
                and are never stored on this USB drive.
                """;
            File.WriteAllText(Path.Combine(shelfDir, "README-START-HERE.txt"), startHere);

            // Optionally copy newest Windows installer so she can install on any new PC straight from the USB
            var installerCopied = false;
            if (includeInstaller)
            {
                var foundInstaller = FindNewestInstallerOnMachine();
                if (!string.IsNullOrWhiteSpace(foundInstaller))
                {
                    File.Copy(foundInstaller, Path.Combine(shelfDir, "DTWBookPublisher-Setup.exe"), overwrite: true);
                    installerCopied = true;
                }
            }

            var msg = $"Saved {booksExported} book(s), {manuscriptsCopied} manuscript(s), {coversCopied} cover(s), and studio settings to {shelfDir}" +
                      (installerCopied ? " (including portable installer)." : ".");
            return new PortableExportResult(true, shelfDir, booksExported, manuscriptsCopied, coversCopied, salesCopied, true, installerCopied, msg, string.Empty);
        }
        catch (Exception ex)
        {
            return new PortableExportResult(false, shelfDir, 0, 0, 0, false, false, false, string.Empty,
                $"Could not export to removable media: {ex.Message}");
        }
    }

    public PortableImportResult ImportFromPortableRoot(
        string sourceRoot,
        ProjectStore store,
        KdpSalesService salesService,
        string? localAssetsBaseDir = null)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
        {
            return new PortableImportResult(false, string.Empty, 0, 0, 0, false, null, string.Empty,
                "Selected USB drive or folder is not available.");
        }

        var shelfDir = Path.Combine(sourceRoot.Trim(), BookshelfDirName);
        if (!Directory.Exists(shelfDir))
        {
            return new PortableImportResult(false, shelfDir, 0, 0, 0, false, null, string.Empty,
                $"No '{BookshelfDirName}' folder found on {sourceRoot}. Export your bookshelf to this USB drive first.");
        }

        var projectsDir = Path.Combine(shelfDir, "projects");
        var localBase = string.IsNullOrWhiteSpace(localAssetsBaseDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DtwBookPublisher")
            : localAssetsBaseDir;
        var localManuscriptsDir = Path.Combine(localBase, "manuscripts");
        var localCoversDir = Path.Combine(localBase, "covers");

        try
        {
            Directory.CreateDirectory(localManuscriptsDir);
            Directory.CreateDirectory(localCoversDir);

            var booksImported = 0;
            var manuscriptsRestored = 0;
            var coversRestored = 0;

            if (Directory.Exists(projectsDir))
            {
                foreach (var file in Directory.GetFiles(projectsDir, "*.json"))
                {
                    var proj = JsonSerializer.Deserialize<BookProject>(File.ReadAllText(file), JsonOptions);
                    if (proj is null) continue;

                    if (!string.IsNullOrWhiteSpace(proj.Assets.ManuscriptPath))
                    {
                        var srcMs = Path.IsPathRooted(proj.Assets.ManuscriptPath)
                            ? proj.Assets.ManuscriptPath
                            : Path.Combine(shelfDir, proj.Assets.ManuscriptPath);
                        if (File.Exists(srcMs))
                        {
                            var dstMs = Path.Combine(localManuscriptsDir, Path.GetFileName(srcMs));
                            File.Copy(srcMs, dstMs, overwrite: true);
                            proj.Assets.ManuscriptPath = dstMs;
                            manuscriptsRestored++;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(proj.Assets.CoverPath))
                    {
                        var srcCov = Path.IsPathRooted(proj.Assets.CoverPath)
                            ? proj.Assets.CoverPath
                            : Path.Combine(shelfDir, proj.Assets.CoverPath);
                        if (File.Exists(srcCov))
                        {
                            var dstCov = Path.Combine(localCoversDir, Path.GetFileName(srcCov));
                            File.Copy(srcCov, dstCov, overwrite: true);
                            proj.Assets.CoverPath = dstCov;
                            coversRestored++;
                        }
                    }

                    store.SaveProject(proj);
                    booksImported++;
                }
            }

            var salesRestored = false;
            var salesFile = Path.Combine(shelfDir, "sales-history.json");
            if (File.Exists(salesFile))
            {
                var snapshots = JsonSerializer.Deserialize<List<KdpSalesSnapshot>>(File.ReadAllText(salesFile), JsonOptions);
                if (snapshots is { Count: > 0 })
                {
                    foreach (var snap in snapshots.AsEnumerable().Reverse())
                    {
                        salesService.SaveSnapshot(snap);
                    }
                    salesRestored = true;
                }
            }

            PortableStudioSettings? settings = null;
            var settingsFile = Path.Combine(shelfDir, "settings.json");
            if (File.Exists(settingsFile))
            {
                settings = JsonSerializer.Deserialize<PortableStudioSettings>(File.ReadAllText(settingsFile), JsonOptions);
            }

            var msg = $"Loaded {booksImported} book(s), {manuscriptsRestored} manuscript(s), {coversRestored} cover(s)" +
                      (settings is not null ? $", and studio theme ({settings.Theme})" : string.Empty) +
                      $" from {shelfDir}.";
            return new PortableImportResult(true, shelfDir, booksImported, manuscriptsRestored, coversRestored, salesRestored, settings, msg, string.Empty);
        }
        catch (Exception ex)
        {
            return new PortableImportResult(false, shelfDir, 0, 0, 0, false, null, string.Empty,
                $"Could not load bookshelf from removable media: {ex.Message}");
        }
    }

    private static string? FindNewestInstallerOnMachine()
    {
        var searchDirs = new[]
        {
            @"D:\MA-Updates",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };

        var matches = new List<FileInfo>();
        foreach (var dir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "DTWBookPublisher-Setup*.exe", SearchOption.TopDirectoryOnly))
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > 1_000_000) matches.Add(fi);
                }
            }
            catch { }
        }

        return matches.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }
}
