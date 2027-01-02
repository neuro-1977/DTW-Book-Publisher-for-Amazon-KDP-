using DtwBookPublisher.Core.Models;

namespace DtwBookPublisher.Core.Services;

public sealed record KdpPrintGeometry(
    string TrimSize,
    double TrimWidthInches,
    double TrimHeightInches,
    int EstimatedPages,
    double SpineWidthInches,
    double SpineWidthMm,
    double FullCoverWidthInches,
    double FullCoverHeightInches,
    int FullCoverWidthPx300Dpi,
    int FullCoverHeightPx300Dpi,
    double InsideGutterMarginInches,
    double OutsideMarginInches,
    bool SpineTextAllowed,
    decimal EstimatedPrintCostGbp,
    decimal MinimumListPriceGbp);

public sealed record KdpPreflightItem(
    string Check,
    string Status, // "pass" | "warn" | "fail"
    string Detail);

public sealed record KdpPreflightReport(
    bool ReadyForKdpDraft,
    int PassCount,
    int WarnCount,
    int FailCount,
    KdpPrintGeometry Geometry,
    IReadOnlyList<KdpPreflightItem> Items);

/// <summary>
/// Deterministic Amazon KDP paperback geometry calculator (trim sizes, dynamic gutter margins,
/// exact spine width, full-wrap 300 DPI cover dimensions) and pre-upload preflight auditor,
/// incorporating best practices from Kindle Create, kdpbook.io, and open-source KDP cover-math tools.
/// </summary>
public static class KdpPrintMathService
{
    public static KdpPrintGeometry CalculateGeometry(BookProject project, int wordCount)
    {
        var pb = project.Paperback ?? new PaperbackOptions();
        var (trimW, trimH, wordsPerPage) = ParseTrimSize(pb.TrimSize);

        var rawPages = wordCount > 0 ? (int)Math.Ceiling(wordCount / (double)wordsPerPage) + 6 : 120; // +6 for front/back matter
        var estimatedPages = Math.Max(24, rawPages % 2 == 0 ? rawPages : rawPages + 1);

        var paperThicknessInches = ResolvePaperThickness(pb.InkAndPaperType);
        var spineIn = Math.Round(estimatedPages * paperThicknessInches, 4);
        var spineMm = Math.Round(spineIn * 25.4, 2);

        const double bleed = 0.125; // Official KDP outer bleed on all 4 sides
        var fullW = Math.Round((trimW * 2.0) + spineIn + (bleed * 2.0), 3);
        var fullH = Math.Round(trimH + (bleed * 2.0), 3);

        var gutterIn = estimatedPages switch
        {
            <= 150 => 0.375,
            <= 300 => 0.500,
            <= 500 => 0.625,
            <= 700 => 0.750,
            _ => 0.875
        };
        var outsideMargin = pb.Bleed.StartsWith("Bleed", StringComparison.OrdinalIgnoreCase) ? 0.375 : 0.250;

        // KDP UK approximate paperback B&W printing cost (fixed £0.85 + £0.012/page for >108 pages, or £1.93 flat <=108)
        var printCost = estimatedPages <= 108
            ? 1.93m
            : Math.Round(0.85m + (estimatedPages * 0.012m), 2);
        var minPrice = Math.Round(printCost / 0.60m, 2);

        return new KdpPrintGeometry(
            TrimSize: string.IsNullOrWhiteSpace(pb.TrimSize) ? "6 x 9 in" : pb.TrimSize,
            TrimWidthInches: trimW,
            TrimHeightInches: trimH,
            EstimatedPages: estimatedPages,
            SpineWidthInches: spineIn,
            SpineWidthMm: spineMm,
            FullCoverWidthInches: fullW,
            FullCoverHeightInches: fullH,
            FullCoverWidthPx300Dpi: (int)Math.Round(fullW * 300.0),
            FullCoverHeightPx300Dpi: (int)Math.Round(fullH * 300.0),
            InsideGutterMarginInches: gutterIn,
            OutsideMarginInches: outsideMargin,
            SpineTextAllowed: estimatedPages >= 79,
            EstimatedPrintCostGbp: printCost,
            MinimumListPriceGbp: minPrice);
    }

    public static KdpPreflightReport RunPreflight(BookProject project, int wordCount)
    {
        var geometry = CalculateGeometry(project, wordCount);
        var items = new List<KdpPreflightItem>();
        var isPaperback = string.Equals(project.Format, "paperback", StringComparison.OrdinalIgnoreCase);

        // 1. Title & Author (editable [CHANGE ME: ...] presets warn gently instead of crashing raw drafts)
        var titleRaw = (project.Metadata.Title ?? string.Empty).Trim();
        var titleIsPreset = ManuscriptHeuristicScanner.IsPresetPlaceholder(titleRaw);
        var hasTitle = !string.IsNullOrWhiteSpace(titleRaw) && !titleIsPreset;
        items.Add(new KdpPreflightItem(
            "Book Title",
            hasTitle ? "pass" : (titleIsPreset ? "warn" : "fail"),
            hasTitle
                ? $"\"{titleRaw}\""
                : (titleIsPreset ? $"Editable preset ({titleRaw}) — replace with your final title before KDP upload." : "Add a book title in Tab 1.")));

        var authorFirst = (project.Metadata.AuthorFirstName ?? string.Empty).Trim();
        var authorLast = (project.Metadata.AuthorLastName ?? string.Empty).Trim();
        var authorIsPreset = ManuscriptHeuristicScanner.IsPresetPlaceholder(authorFirst) || ManuscriptHeuristicScanner.IsPresetPlaceholder(authorLast);
        var hasAuthor = (!string.IsNullOrWhiteSpace(authorFirst) || !string.IsNullOrWhiteSpace(authorLast)) && !authorIsPreset;
        items.Add(new KdpPreflightItem(
            "Author Name",
            hasAuthor ? "pass" : (authorIsPreset ? "warn" : "fail"),
            hasAuthor
                ? $"{authorFirst} {authorLast}".Trim()
                : (authorIsPreset ? "Editable preset ([CHANGE ME: Author Name]) — replace before KDP upload." : "Enter the author's first and last name in Tab 1.")));

        // 2. Description / Blurb length (KDP max 4,000 chars)
        var descLen = (project.Metadata.DescriptionHtml ?? string.Empty).Trim().Length;
        items.Add(new KdpPreflightItem(
            "Book Description / Blurb",
            descLen is > 20 and <= 4000 ? "pass" : (descLen > 4000 ? "fail" : "warn"),
            descLen == 0
                ? "Empty — click Auto-Fill Book to generate 3 blurb options."
                : descLen > 4000
                    ? $"{descLen} chars (exceeds KDP's 4,000-character limit)."
                    : $"{descLen} / 4,000 chars (KDP compliant)."));

        // 3. Keywords (up to 7, <= 50 chars each)
        var kwCount = project.Metadata.Keywords.Count(k => !string.IsNullOrWhiteSpace(k));
        var longKw = project.Metadata.Keywords.FirstOrDefault(k => k.Length > 50);
        items.Add(new KdpPreflightItem(
            "7 KDP Search Keywords",
            kwCount >= 5 && longKw is null ? "pass" : (longKw is not null ? "fail" : "warn"),
            longKw is not null
                ? $"Keyword exceeds 50 characters: \"{longKw[..Math.Min(30, longKw.Length)]}...\""
                : $"{kwCount} / 7 keywords ready."));

        // 4. Manuscript & Page Count
        var hasMs = !string.IsNullOrWhiteSpace(project.Assets.ManuscriptPath) && File.Exists(project.Assets.ManuscriptPath);
        items.Add(new KdpPreflightItem(
            "Manuscript File",
            hasMs ? "pass" : "fail",
            hasMs
                ? $"{Path.GetFileName(project.Assets.ManuscriptPath)} ({wordCount:N0} words · ~{geometry.EstimatedPages} print pages)"
                : "Attach a manuscript (.docx, .pdf, .epub, .txt) in Tab 2."));

        // 5. Cover File Check
        var hasCover = !string.IsNullOrWhiteSpace(project.Assets.CoverPath) && File.Exists(project.Assets.CoverPath);
        var isPdfCover = hasCover && project.Assets.CoverPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        items.Add(new KdpPreflightItem(
            isPaperback ? "Paperback Cover" : "Kindle eBook Cover",
            hasCover ? (isPaperback && !isPdfCover ? "warn" : "pass") : "warn",
            !hasCover
                ? "No cover attached yet — generate one in Gemini or browse from disk."
                : isPaperback && !isPdfCover
                    ? $"Front-cover image attached — use KDP Cover Creator on Step 2 to wrap it ({geometry.FullCoverWidthInches:F2}\" × {geometry.FullCoverHeightInches:F2}\") or attach a full-wrap PDF."
                    : $"{Path.GetFileName(project.Assets.CoverPath)} ready for upload."));

        // 6. Pricing vs Minimum Print Cost
        var price = project.Pricing?.ListPriceGbp ?? 0m;
        if (isPaperback)
        {
            items.Add(new KdpPreflightItem(
                "Paperback Price vs. Print Cost",
                price >= geometry.MinimumListPriceGbp ? "pass" : "fail",
                price >= geometry.MinimumListPriceGbp
                    ? $"£{price:F2} covers est. £{geometry.EstimatedPrintCostGbp:F2} printing cost (min £{geometry.MinimumListPriceGbp:F2})."
                    : $"£{price:F2} is below KDP's estimated minimum (£{geometry.MinimumListPriceGbp:F2}) for ~{geometry.EstimatedPages} pages."));
        }
        else
        {
            items.Add(new KdpPreflightItem(
                "Kindle eBook Pricing",
                price >= 0.99m ? "pass" : "warn",
                $"£{price:F2} ({project.Pricing?.RoyaltyPlan ?? "70"}% royalty band)."));
        }

        // 7. Spine text eligibility (Paperback)
        if (isPaperback)
        {
            items.Add(new KdpPreflightItem(
                "Spine Width & Spine Text",
                "pass",
                $"Spine: {geometry.SpineWidthInches:F3}\" ({geometry.SpineWidthMm:F1} mm) · Inside gutter: {geometry.InsideGutterMarginInches:F3}\" · " +
                (geometry.SpineTextAllowed ? "Spine text allowed (≥79 pages)." : "No spine text (<79 pages).")));
        }

        var passCount = items.Count(i => i.Status == "pass");
        var warnCount = items.Count(i => i.Status == "warn");
        var failCount = items.Count(i => i.Status == "fail");

        return new KdpPreflightReport(
            ReadyForKdpDraft: failCount == 0,
            PassCount: passCount,
            WarnCount: warnCount,
            FailCount: failCount,
            Geometry: geometry,
            Items: items);
    }

    private static (double Width, double Height, int WordsPerPage) ParseTrimSize(string? trimSize)
    {
        var raw = (trimSize ?? string.Empty).Trim().ToLowerInvariant();
        if (raw.StartsWith("5 x 8")) return (5.0, 8.0, 215);
        if (raw.StartsWith("5.5 x 8.5")) return (5.5, 8.5, 245);
        return (6.0, 9.0, 275); // Standard 6 x 9 in novel
    }

    private static double ResolvePaperThickness(string? inkAndPaper)
    {
        var raw = (inkAndPaper ?? string.Empty).ToLowerInvariant();
        if (raw.Contains("premium")) return 0.002347;
        if (raw.Contains("white")) return 0.002252;
        return 0.0025; // Standard KDP Cream B&W paper
    }
}
