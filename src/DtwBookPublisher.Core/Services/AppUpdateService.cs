using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace DtwBookPublisher.Core.Services;

public sealed record AppUpdateCheckResult(
    bool Checked,
    string CurrentVersion,
    bool UpdateAvailable,
    string LatestVersion,
    string ReleaseName,
    string ReleaseNotes,
    string DownloadUrl,
    string AssetName,
    long SizeBytes,
    string PublishedAtUtc,
    string HtmlUrl,
    string Error);

public sealed record AppUpdateDownloadResult(
    bool Ok,
    string SavedPath,
    long SizeBytes,
    string Sha256,
    string Message,
    string Error);

/// <summary>
/// Checks public GitHub Releases for newer DTW Book Publisher installers and downloads them
/// safely to the user's Downloads or Desktop folder without auto-launching (Law 27).
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultRepoSlug = "neuro-1977/DTW-Book-Publisher-for-Amazon-KDP-";

    private readonly string _currentVersion;
    private readonly string _repoSlug;
    private readonly HttpClient _http;

    public AppUpdateService(string currentVersion, string repoSlug = DefaultRepoSlug)
    {
        _currentVersion = NormalizeVersion(currentVersion);
        _repoSlug = string.IsNullOrWhiteSpace(repoSlug) ? DefaultRepoSlug : repoSlug.Trim();
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DtwBookPublisher", _currentVersion));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
        var cleaned = raw.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];
        var dash = cleaned.IndexOf('-');
        if (dash > 0) cleaned = cleaned[..dash];
        return cleaned.Trim();
    }

    public static bool IsNewerVersion(string? latestTag, string? currentVersion)
    {
        var latestNorm = NormalizeVersion(latestTag);
        var currentNorm = NormalizeVersion(currentVersion);
        if (!Version.TryParse(latestNorm, out var latest) || !Version.TryParse(currentNorm, out var current))
            return false;
        return latest > current;
    }

    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        var apiUrl = $"https://api.github.com/repos/{_repoSlug}/releases/latest";
        try
        {
            using var resp = await _http.GetAsync(apiUrl, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new AppUpdateCheckResult(
                    true, _currentVersion, false, _currentVersion, string.Empty,
                    string.Empty, string.Empty, string.Empty, 0, string.Empty,
                    $"https://github.com/{_repoSlug}/releases", string.Empty);
            }

            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var latestVer = NormalizeVersion(tag);
            var releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tag : tag;
            var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
            var publishedAt = root.TryGetProperty("published_at", out var pubEl) ? pubEl.GetString() ?? string.Empty : string.Empty;
            var htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() ?? string.Empty : string.Empty;

            var downloadUrl = string.Empty;
            var assetName = string.Empty;
            long sizeBytes = 0;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                    if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    assetName = name;
                    downloadUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;
                    sizeBytes = asset.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sz) ? sz : 0;
                    break;
                }
            }

            var updateAvailable = IsNewerVersion(latestVer, _currentVersion) && !string.IsNullOrWhiteSpace(downloadUrl);
            return new AppUpdateCheckResult(
                true, _currentVersion, updateAvailable, latestVer, releaseName,
                notes, downloadUrl, assetName, sizeBytes, publishedAt, htmlUrl, string.Empty);
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(
                false, _currentVersion, false, _currentVersion, string.Empty,
                string.Empty, string.Empty, string.Empty, 0, string.Empty,
                $"https://github.com/{_repoSlug}/releases", ex.Message);
        }
    }

    public async Task<AppUpdateDownloadResult> DownloadInstallerAsync(
        string destination,
        string? explicitDownloadUrl = null,
        string? explicitVersion = null,
        CancellationToken cancellationToken = default)
    {
        var downloadUrl = explicitDownloadUrl?.Trim() ?? string.Empty;
        var versionLabel = NormalizeVersion(explicitVersion);

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            var check = await CheckForUpdateAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(check.DownloadUrl))
            {
                return new AppUpdateDownloadResult(false, string.Empty, 0, string.Empty, string.Empty,
                    string.IsNullOrWhiteSpace(check.Error) ? "No downloadable installer asset found in the latest GitHub release." : check.Error);
            }
            downloadUrl = check.DownloadUrl;
            versionLabel = check.LatestVersion;
        }

        // Strict origin guard: only download installers from GitHub release hosts.
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
            (!uri.Host.EndsWith("github.com", StringComparison.OrdinalIgnoreCase) &&
             !uri.Host.EndsWith("githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
        {
            return new AppUpdateDownloadResult(false, string.Empty, 0, string.Empty, string.Empty,
                "Refused update download from untrusted host.");
        }

        var targetDir = ResolveTargetFolder(destination);
        Directory.CreateDirectory(targetDir);

        var fileName = string.IsNullOrWhiteSpace(versionLabel) || versionLabel == "0.0.0"
            ? "DTWBookPublisher-Setup-latest.exe"
            : $"DTWBookPublisher-Setup-v{versionLabel}.exe";
        var finalPath = Path.Combine(targetDir, fileName);
        var tempPath = finalPath + ".downloading";

        try
        {
            using var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            dlClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DtwBookPublisher", _currentVersion));

            using var resp = await dlClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await remoteStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            var info = new FileInfo(finalPath);
            string sha256;
            await using (var hashStream = File.OpenRead(finalPath))
            {
                var hashBytes = await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false);
                sha256 = Convert.ToHexString(hashBytes);
            }

            var folderLabel = string.Equals(destination, "desktop", StringComparison.OrdinalIgnoreCase) ? "Desktop" : "Downloads";
            return new AppUpdateDownloadResult(
                true,
                finalPath,
                info.Length,
                sha256,
                $"Saved {fileName} ({info.Length / (1024d * 1024d):F1} MB) to your {folderLabel} folder. Close DTW Book Publisher and double-click it whenever you are ready to update.",
                string.Empty);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return new AppUpdateDownloadResult(false, string.Empty, 0, string.Empty, string.Empty,
                $"Could not download update: {ex.Message}");
        }
    }

    private static string ResolveTargetFolder(string? destination)
    {
        if (string.Equals(destination, "desktop", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads");
        return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }
}
