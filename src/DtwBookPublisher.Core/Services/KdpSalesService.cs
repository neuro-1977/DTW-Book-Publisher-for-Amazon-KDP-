using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DtwBookPublisher.Core.Services;

public sealed record KdpTitleSalesRow(
    string Title,
    int UnitsOrdered,
    int KenpRead,
    decimal EstimatedRoyalty,
    string Currency);

public sealed record KdpSalesSnapshot(
    string SnapshotId,
    DateTimeOffset CapturedAtUtc,
    string Source,
    int TotalUnitsOrdered,
    int TotalKenpRead,
    decimal TotalEstimatedRoyalty,
    string Currency,
    string Summary,
    IReadOnlyList<KdpTitleSalesRow> Titles);

/// <summary>
/// Captures, parses, and persists Amazon KDP sales & royalty figures (from live KDP Reports
/// dashboard text or exported KDP CSV reports) strictly outside any Git working tree.
/// </summary>
public sealed partial class KdpSalesService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _historyPath;
    private readonly object _ioLock = new();

    public KdpSalesService(string? historyPath = null)
    {
        var path = string.IsNullOrWhiteSpace(historyPath)
            ? GetDefaultHistoryPath()
            : Path.GetFullPath(historyPath);

        var parent = Path.GetDirectoryName(path) ?? throw new ArgumentException("Invalid sales history path.");
        KdpAutomationService.ValidateUserDataDirectory(parent);
        _historyPath = path;
    }

    public static string GetDefaultHistoryPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DtwBookPublisher", "sales-history.json");
    }

    public IReadOnlyList<KdpSalesSnapshot> GetHistory()
    {
        if (!File.Exists(_historyPath)) return Array.Empty<KdpSalesSnapshot>();
        try
        {
            var json = File.ReadAllText(_historyPath);
            return JsonSerializer.Deserialize<List<KdpSalesSnapshot>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return Array.Empty<KdpSalesSnapshot>();
        }
    }

    public KdpSalesSnapshot SaveSnapshot(KdpSalesSnapshot snapshot)
    {
        lock (_ioLock)
        {
            var history = GetHistory()
                .Where(s => !string.Equals(s.SnapshotId, snapshot.SnapshotId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            history.Insert(0, snapshot);
            if (history.Count > 50) history = history.Take(50).ToList();

            var parent = Path.GetDirectoryName(_historyPath)!;
            Directory.CreateDirectory(parent);
            var tmpPath = _historyPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(tmpPath, JsonSerializer.Serialize(history, JsonOptions));
                File.Move(tmpPath, _historyPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
        return snapshot;
    }

    public static KdpSalesSnapshot ParseDashboardText(string rawText)
    {
        var text = (rawText ?? string.Empty).Replace("\r\n", "\n");

        var units = ExtractMetricInt(text, UnitsRegex());
        var kenp = ExtractMetricInt(text, KenpRegex());
        var (royalty, currency) = ExtractRoyalty(text);

        var summary = $"Captured live from KDP Reports: {units:N0} units ordered, {kenp:N0} KENP pages read, {currency}{royalty:0.00} estimated royalties.";

        return new KdpSalesSnapshot(
            SnapshotId: Guid.NewGuid().ToString("N")[..10],
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Source: "KDP Reports (Live Chrome)",
            TotalUnitsOrdered: units,
            TotalKenpRead: kenp,
            TotalEstimatedRoyalty: royalty,
            Currency: currency,
            Summary: summary,
            Titles: []);
    }

    public static KdpSalesSnapshot ParseCsv(string csvContent, string sourceName = "KDP CSV Import")
    {
        var lines = (csvContent ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        if (lines.Length < 2)
        {
            return new KdpSalesSnapshot(
                Guid.NewGuid().ToString("N")[..10],
                DateTimeOffset.UtcNow,
                sourceName,
                0,
                0,
                0m,
                "£",
                "CSV contained no data rows.",
                []);
        }

        var headers = SplitCsvLine(lines[0]).Select(h => h.Trim().ToLowerInvariant()).ToList();
        int FindCol(params string[] needles) =>
            headers.FindIndex(h => needles.Any(n => h.Contains(n, StringComparison.OrdinalIgnoreCase)));

        var titleCol = FindCol("title", "book");
        var unitsCol = FindCol("net units", "units sold", "units ordered", "units");
        var kenpCol = FindCol("kenp", "pages read");
        var royaltyCol = FindCol("royalty", "estimated royalty");
        var currencyCol = FindCol("currency");

        var byTitle = new Dictionary<string, (int Units, int Kenp, decimal Royalty, string Currency)>(StringComparer.OrdinalIgnoreCase);
        var defaultCurrency = "£";

        for (var i = 1; i < lines.Length; i++)
        {
            var cols = SplitCsvLine(lines[i]);
            if (cols.Count == 0) continue;

            var title = titleCol >= 0 && titleCol < cols.Count && !string.IsNullOrWhiteSpace(cols[titleCol])
                ? cols[titleCol].Trim()
                : "Untitled";
            var units = unitsCol >= 0 && unitsCol < cols.Count ? ParseIntSafe(cols[unitsCol]) : 0;
            var kenp = kenpCol >= 0 && kenpCol < cols.Count ? ParseIntSafe(cols[kenpCol]) : 0;
            var royalty = royaltyCol >= 0 && royaltyCol < cols.Count ? ParseDecimalSafe(cols[royaltyCol]) : 0m;
            var cur = currencyCol >= 0 && currencyCol < cols.Count && !string.IsNullOrWhiteSpace(cols[currencyCol])
                ? NormalizeCurrency(cols[currencyCol])
                : defaultCurrency;
            defaultCurrency = cur;

            if (byTitle.TryGetValue(title, out var existing))
            {
                byTitle[title] = (existing.Units + units, existing.Kenp + kenp, existing.Royalty + royalty, cur);
            }
            else
            {
                byTitle[title] = (units, kenp, royalty, cur);
            }
        }

        var rows = byTitle
            .OrderByDescending(kv => kv.Value.Royalty)
            .ThenByDescending(kv => kv.Value.Units)
            .Select(kv => new KdpTitleSalesRow(kv.Key, kv.Value.Units, kv.Value.Kenp, kv.Value.Royalty, kv.Value.Currency))
            .ToList();

        var totalUnits = rows.Sum(r => r.UnitsOrdered);
        var totalKenp = rows.Sum(r => r.KenpRead);
        var totalRoyalty = rows.Sum(r => r.EstimatedRoyalty);

        return new KdpSalesSnapshot(
            SnapshotId: Guid.NewGuid().ToString("N")[..10],
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Source: sourceName,
            TotalUnitsOrdered: totalUnits,
            TotalKenpRead: totalKenp,
            TotalEstimatedRoyalty: totalRoyalty,
            Currency: defaultCurrency,
            Summary: $"Ingested {rows.Count} title(s) from {sourceName}: {totalUnits:N0} units, {totalKenp:N0} KENP, {defaultCurrency}{totalRoyalty:0.00} royalties.",
            Titles: rows);
    }

    private static int ExtractMetricInt(string text, Regex regex)
    {
        var match = regex.Match(text);
        return match.Success ? ParseIntSafe(match.Groups[1].Value) : 0;
    }

    private static (decimal Amount, string Currency) ExtractRoyalty(string text)
    {
        var match = RoyaltyRegex().Match(text);
        if (!match.Success) return (0m, "£");
        var cur = NormalizeCurrency(match.Groups[1].Value);
        var amt = ParseDecimalSafe(match.Groups[2].Value);
        return (amt, cur);
    }

    private static string NormalizeCurrency(string raw)
    {
        var s = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (s.Contains("GBP") || s.Contains('£')) return "£";
        if (s.Contains("EUR") || s.Contains('€')) return "€";
        if (s.Contains("USD") || s.Contains('$')) return "$";
        return "£";
    }

    private static int ParseIntSafe(string raw)
    {
        var digits = Regex.Replace(raw ?? string.Empty, @"[^\d\-]", "");
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static decimal ParseDecimalSafe(string raw)
    {
        var cleaned = Regex.Replace(raw ?? string.Empty, @"[^\d\.\-]", "");
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0m;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        result.Add(current.ToString());
        return result;
    }

    [GeneratedRegex(@"(?:Units\s+Ordered|Total\s+Units(?:\s+Ordered)?)[\s:\n]*([\d,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UnitsRegex();

    [GeneratedRegex(@"(?:KENP\s+Read|Pages\s+Read)[\s:\n]*([\d,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex KenpRegex();

    [GeneratedRegex(@"(?:Estimated\s+Royalties|Total\s+Royalties)[\s:\n]*([£$€]|GBP|USD|EUR)?\s*([\d,]+\.\d{2})", RegexOptions.IgnoreCase)]
    private static partial Regex RoyaltyRegex();
}
