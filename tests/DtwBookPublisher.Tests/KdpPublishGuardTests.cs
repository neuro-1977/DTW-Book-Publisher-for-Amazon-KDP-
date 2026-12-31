using DtwBookPublisher.Core.Models;
using DtwBookPublisher.Core.Services;
using Xunit;

namespace DtwBookPublisher.Tests;

public sealed class KdpPublishGuardTests
{
    [Fact]
    public void AutomationGuardOptions_DefaultsToHardStopAndDryRun()
    {
        var options = new AutomationGuardOptions();

        Assert.True(options.StopBeforePublish);
        Assert.True(options.DryRun);
        Assert.False(options.ExplicitProductionPublishConfirmed);
    }

    [Fact]
    public void AssertSafeStopBeforePublish_BlocksWhenStopBeforePublishOrDryRunIsActive()
    {
        Assert.Throws<KdpPublishGuardException>(() =>
            KdpAutomationService.AssertSafeStopBeforePublish(new AutomationGuardOptions
            {
                StopBeforePublish = true,
                DryRun = false,
                ExplicitProductionPublishConfirmed = true
            }));

        Assert.Throws<KdpPublishGuardException>(() =>
            KdpAutomationService.AssertSafeStopBeforePublish(new AutomationGuardOptions
            {
                StopBeforePublish = false,
                DryRun = true,
                ExplicitProductionPublishConfirmed = true
            }));

        Assert.Throws<KdpPublishGuardException>(() =>
            KdpAutomationService.AssertSafeStopBeforePublish(new AutomationGuardOptions
            {
                StopBeforePublish = false,
                DryRun = false,
                ExplicitProductionPublishConfirmed = false
            }));
    }

    [Fact]
    public void ValidateUserDataDirectory_RejectsPathsInsideGitRepository()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "dtw-git-guard-" + Guid.NewGuid().ToString("N"));
        var gitDir = Path.Combine(tempRoot, ".git");
        var profileInsideRepo = Path.Combine(tempRoot, "browser-profile");

        try
        {
            Directory.CreateDirectory(gitDir);

            Assert.Throws<KdpPublishGuardException>(() =>
                KdpAutomationService.ValidateUserDataDirectory(profileInsideRepo));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RunUploadPipelineAsync_RefusesPlaceholderSelectorsBeforePhase1Recon()
    {
        var tempProfile = Path.Combine(Path.GetTempPath(), "dtw-profile-safe-" + Guid.NewGuid().ToString("N"));
        var service = new KdpAutomationService(new KdpDomSelectors());
        var project = new BookProject
        {
            Metadata = new BookMetadata
            {
                Title = "Test Draft",
                AuthorFirstName = "Author",
                AuthorLastName = "Example"
            }
        };

        var ex = await Assert.ThrowsAsync<KdpPublishGuardException>(() =>
            service.RunUploadPipelineAsync(project, tempProfile));

        Assert.Contains("Phase 1", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProjectStore_PersistsOutsideGitRepoAndListsSavedBooks()
    {
        var tempStore = Path.Combine(Path.GetTempPath(), "dtw-store-safe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProjectStore(tempStore);
            var saved = store.SaveProject(new BookProject
            {
                Metadata = new BookMetadata
                {
                    Title = "Harbour Lights",
                    AuthorFirstName = "Eleanor",
                    AuthorLastName = "Vance"
                }
            });

            var loaded = store.ListProjects();
            Assert.Single(loaded);
            Assert.Equal(saved.ProjectId, loaded[0].ProjectId);
            Assert.True(loaded[0].Automation.StopBeforePublish);

            var single = store.GetProject(saved.ProjectId);
            Assert.NotNull(single);
            Assert.Equal("Harbour Lights", single!.Metadata.Title);

            Assert.True(store.DeleteProject(saved.ProjectId));
            Assert.Empty(store.ListProjects());
        }
        finally
        {
            if (Directory.Exists(tempStore))
            {
                Directory.Delete(tempStore, recursive: true);
            }
        }
    }

    [Fact]
    public void SimulateSafeDraftPipeline_StopsAtSaveAsDraftAndLogsHardStopGuard()
    {
        var tempProfile = Path.Combine(Path.GetTempPath(), "dtw-sim-profile-" + Guid.NewGuid().ToString("N"));
        var service = new KdpAutomationService(new KdpDomSelectors());
        var project = new BookProject
        {
            Metadata = new BookMetadata
            {
                Title = "The Lantern at Moor's Edge",
                AuthorFirstName = "Eleanor",
                AuthorLastName = "Vance"
            },
            Pricing = new BookPricing
            {
                Marketplace = "amazon.co.uk",
                RoyaltyPlan = "70",
                ListPriceGbp = 3.99m
            }
        };

        var result = service.SimulateSafeDraftPipeline(project, tempProfile);

        Assert.True(result.Succeeded);
        Assert.True(result.StoppedAtSaveAsDraft);
        Assert.Equal(KdpPipelineStage.SavedAsDraft, result.FinalStage);
        Assert.Contains(result.Logs, entry => entry.Stage == "HardStopGuard" && entry.Message.Contains("NEVER clicked", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BookProject_DeserializesStringStageFromReactUiPayload()
    {
        const string uiJson = """
            {
              "projectId": "11111111-1111-1111-1111-111111111111",
              "format": "ebook",
              "metadata": {
                "language": "English",
                "title": "The Lantern at Moor's Edge (Test Draft)",
                "subtitle": "A Coastal Village Mystery",
                "authorFirstName": "Eleanor",
                "authorLastName": "Vance",
                "descriptionHtml": "<p>Test</p>",
                "keywords": ["cozy mystery"],
                "categories": ["Fiction > Mystery"],
                "adultContent": false,
                "aiDisclosure": { "text": "None", "images": "None", "translations": "None" }
              },
              "assets": { "manuscriptPath": "", "coverPath": "", "enableDrm": false },
              "pricing": { "marketplace": "amazon.co.uk", "royaltyPlan": "70", "listPriceGbp": 2.99, "enrollKdpSelect": false },
              "automation": { "stopBeforePublish": true, "dryRun": true, "explicitProductionPublishConfirmed": false },
              "stage": "Draft",
              "updatedAtUtc": "2026-12-26T00:00:00.000Z"
            }
            """;

        var parsed = System.Text.Json.JsonSerializer.Deserialize<BookProject>(
            uiJson,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(parsed);
        Assert.Equal(KdpPipelineStage.Draft, parsed!.Stage);
        Assert.Equal("The Lantern at Moor's Edge (Test Draft)", parsed.Metadata.Title);
    }

    [Fact]
    public void GeminiPromptCatalog_ProvidesWarmupEditorialAndCoverPromptsAndInterpolatesBook()
    {
        var catalog = GeminiPromptCatalog.GetAll();
        Assert.Contains(catalog, item => item.Category == "Warmup");
        Assert.Contains(catalog, item => item.Category == "Editorial");
        Assert.Contains(catalog, item => item.Category == "Cover Art");

        var project = new BookProject
        {
            Format = "ebook",
            Metadata = new BookMetadata
            {
                Title = "The Lantern at Moor's Edge",
                AuthorFirstName = "Eleanor",
                AuthorLastName = "Vance",
                DescriptionHtml = "A mystery by the sea."
            }
        };

        var rendered = GeminiPromptCatalog.Render("cover-concept-main", project, "A glowing brass lantern on wet cobblestones.");
        Assert.Contains("The Lantern at Moor's Edge", rendered, StringComparison.Ordinal);
        Assert.Contains("Eleanor Vance", rendered, StringComparison.Ordinal);
        Assert.Contains("glowing brass lantern", rendered, StringComparison.Ordinal);

        var inlinePrompt = GeminiPromptCatalog.RenderInlineEditPrompt(
            "rewrite",
            "The fog crept over the harbour wall.",
            project,
            "Chapter 1 opening.");
        Assert.Contains("Help me rewrite this highlighted passage", inlinePrompt, StringComparison.Ordinal);
        Assert.Contains("The fog crept over the harbour wall.", inlinePrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ManuscriptService_RoundTripsDocxOutsideGitRepo()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dtw-docx-test-" + Guid.NewGuid().ToString("N"));
        var docxPath = Path.Combine(tempDir, "chapter1.docx");
        try
        {
            const string original = "Chapter One\n\nThe lantern flickered in the salt wind.\nShe pulled her coat tighter.";
            var saved = ManuscriptService.Save(docxPath, original);
            Assert.True(saved.ExistsOnDisk);
            Assert.Equal("docx", saved.Format);
            Assert.True(saved.WordCount >= 12);

            var loaded = ManuscriptService.Load(docxPath);
            Assert.True(loaded.ExistsOnDisk);
            Assert.Contains("The lantern flickered in the salt wind.", loaded.Content, StringComparison.Ordinal);
            Assert.Contains("She pulled her coat tighter.", loaded.Content, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ManuscriptAnalyzer_ExtractsSectionsKeywordsNamesAndThreeBlurbOptions()
    {
        const string sample = """
            Chapter One

            Clara Whitmore stood on the wet cobbles of Moor's Edge watching the harbour beacon flicker. The wind carried salt and old secrets from the lighthouse tower.

            Chapter Two

            Inspector Hargrave arrived before dawn with a folded telegram and three unanswered questions about the harbour ledger.
            """;

        var project = new BookProject
        {
            Metadata = new BookMetadata { Title = "The Lantern at Moor's Edge" }
        };

        var analysis = ManuscriptAnalyzerService.Analyze(sample, project);

        Assert.Equal(2, analysis.Sections.Count);
        Assert.Equal(3, analysis.BlurbOptions.Count);
        Assert.NotEmpty(analysis.SuggestedKeywords);
        Assert.Contains(analysis.CandidateNames, n => n.Contains("Hargrave", StringComparison.Ordinal));

        var finalPass = GeminiPromptCatalog.RenderFinalEditorialPassPrompt(project, sample);
        Assert.Contains("FINAL PRE-SUBMISSION EDITORIAL PASS", finalPass, StringComparison.Ordinal);
        Assert.Contains("The Lantern at Moor's Edge", finalPass, StringComparison.Ordinal);
    }

    [Fact]
    public void ManuscriptService_LoadsPdfRtfAndHtmlAndSavesEditedCopyAsDocx()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dtw-multi-fmt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Minimal valid 1-page PDF containing readable text
            var pdfPath = Path.Combine(tempDir, "story.pdf");
            const string minimalPdf =
                "%PDF-1.4\n" +
                "1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n" +
                "2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj\n" +
                "3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >> endobj\n" +
                "4 0 obj << /Length 49 >> stream\nBT /F1 12 Tf 72 720 Td (Harbour PDF Chapter One) Tj ET\nendstream endobj\n" +
                "5 0 obj << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> endobj\n" +
                "xref\n0 6\n0000000000 65535 f \n0000000009 00000 n \n0000000058 00000 n \n0000000115 00000 n \n0000000241 00000 n \n0000000340 00000 n \n" +
                "trailer << /Size 6 /Root 1 0 R >>\nstartxref\n410\n%%EOF\n";
            File.WriteAllText(pdfPath, minimalPdf, System.Text.Encoding.ASCII);

            var pdfDoc = ManuscriptService.Load(pdfPath);
            Assert.True(pdfDoc.ExistsOnDisk);
            Assert.Equal("pdf", pdfDoc.Format);
            Assert.Contains("Harbour PDF Chapter One", pdfDoc.Content, StringComparison.Ordinal);

            // Saving edits from a PDF source produces a KDP-ready .docx without overwriting the PDF
            var savedFromPdf = ManuscriptService.Save(pdfPath, pdfDoc.Content + "\n\nAdded paragraph.");
            Assert.Equal("docx", savedFromPdf.Format);
            Assert.EndsWith(".docx", savedFromPdf.FilePath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(pdfPath));
            Assert.True(File.Exists(savedFromPdf.FilePath));

            // 2. RTF
            var rtfPath = Path.Combine(tempDir, "notes.rtf");
            File.WriteAllText(rtfPath, @"{\rtf1\ansi{\fonttbl\f0 Helvetica;}Chapter One\par The rain fell softly.}");
            var rtfDoc = ManuscriptService.Load(rtfPath);
            Assert.Contains("The rain fell softly.", rtfDoc.Content, StringComparison.Ordinal);

            // 3. HTML
            var htmlPath = Path.Combine(tempDir, "draft.html");
            File.WriteAllText(htmlPath, "<html><body><h1>Prologue</h1><p>Salt &amp; lantern light.</p></body></html>");
            var htmlDoc = ManuscriptService.Load(htmlPath);
            Assert.Contains("Salt & lantern light.", htmlDoc.Content, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void GeminiPartnerService_ParsesCapturedJsonAutofillResponse()
    {
        const string geminiReply = """
            Here is your structured KDP metadata:
            ```json
            {
              "title": "The Price of Knowing",
              "subtitle": "A Skyplex Thriller",
              "authorFirstName": "Captain",
              "authorLastName": "Neuro",
              "blurbOptions": [
                { "style": "warm", "label": "Warm", "blurbHtml": "<p>Warm blurb.</p>" },
                { "style": "hook", "label": "Hook", "blurbHtml": "<p>High-stakes hook.</p>" }
              ],
              "keywords": ["sci-fi thriller", "skyplex", "ai mystery"],
              "categories": ["Science Fiction > Cyberpunk", "Thrillers > Technothrillers"],
              "storyBible": [
                { "kind": "Character", "name": "MERL", "role": "Historian", "disposition": "Dry-witted", "notes": "Co-owns Skyplex." }
              ]
            }
            ```
            """;

        var project = new BookProject();
        var fallback = ManuscriptAnalyzerService.Analyze("Chapter One", project);
        var parsed = GeminiPartnerService.ParseAutofillProposal(geminiReply, project, fallback);

        Assert.True(parsed.CapturedFromGemini);
        Assert.Equal("A Skyplex Thriller", parsed.SuggestedSubtitle);
        Assert.Equal(2, parsed.BlurbOptions.Count);
        Assert.Equal(3, parsed.SuggestedKeywords.Count);
        Assert.Equal(2, parsed.SuggestedCategories.Count);
        Assert.Single(parsed.StoryBibleEntries);
        Assert.Equal("MERL", parsed.StoryBibleEntries[0].Name);
    }

    [Fact]
    public void CleanImportedManuscript_StripsExportMetadataHeadersAndStartsAtChapterOne()
    {
        const string dirtyExport = """
            00:45 UTC Contents 1. The Price of Knowing Mostly Armless - Bookshelf Page 1

            The Sanctum - Doctrine Export ANCHOR core-lore-bookshelf SOURCE core:lore:BOOKSHELF PROVENANCE {"author":"Rev","editorial_approved":true} FORM novel CANON TIER unrated EXPORT TEXT SHA-256 8D57CDD0536D8C86A702A3CC8DD4AB18BBE9A0E635A305ED48073AED4A0F63C9

            Mostly Armless - Bookshelf Page 2

            Chapter 1: The Market of Whispers

            The slipstream did not look like a tunnel anymore; it looked like a throat contracting around something too big to swallow.
            """;

        var cleaned = ManuscriptService.CleanImportedManuscript(dirtyExport);

        Assert.StartsWith("Chapter 1: The Market of Whispers", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("PROVENANCE", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SHA-256", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bookshelf Page", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("The slipstream did not look like a tunnel anymore", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void KdpSalesService_ParsesDashboardTextAndCsvReports()
    {
        const string dashboard = "KDP Reports\nUnits Ordered\n142\nKENP Read\n12,450\nEstimated Royalties\n£298.45";
        var liveSnap = KdpSalesService.ParseDashboardText(dashboard);
        Assert.Equal(142, liveSnap.TotalUnitsOrdered);
        Assert.Equal(12450, liveSnap.TotalKenpRead);
        Assert.Equal(298.45m, liveSnap.TotalEstimatedRoyalty);
        Assert.Equal("£", liveSnap.Currency);

        const string csv = "Title,Net Units Sold,KENP Read,Currency,Royalty\nThe Price of Knowing,34,4200,GBP,71.40\nThe Lantern at Moor's Edge,18,1500,GBP,37.80";
        var csvSnap = KdpSalesService.ParseCsv(csv, "kdp-report.csv");
        Assert.Equal(52, csvSnap.TotalUnitsOrdered);
        Assert.Equal(5700, csvSnap.TotalKenpRead);
        Assert.Equal(109.20m, csvSnap.TotalEstimatedRoyalty);
        Assert.Equal(2, csvSnap.Titles.Count);
    }

    [Fact]
    public void AppUpdateService_ComparesSemanticVersionsAccurately()
    {
        Assert.True(AppUpdateService.IsNewerVersion("v0.9.2", "0.9.1"));
        Assert.True(AppUpdateService.IsNewerVersion("1.0.0", "0.9.9"));
        Assert.False(AppUpdateService.IsNewerVersion("v0.9.1", "0.9.1"));
        Assert.False(AppUpdateService.IsNewerVersion("v0.8.8", "0.9.1"));
        Assert.False(AppUpdateService.IsNewerVersion("not-a-version", "0.9.1"));
    }

    [Fact]
    public void PortableMediaService_RoundTripsBooksAssetsAndSettingsAcrossMachines()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "dtw-usb-test-" + Guid.NewGuid().ToString("N"));
        var machineADir = Path.Combine(tempRoot, "machineA");
        var machineBDir = Path.Combine(tempRoot, "machineB");
        var usbDriveDir = Path.Combine(tempRoot, "usbDrive");
        Directory.CreateDirectory(machineADir);
        Directory.CreateDirectory(machineBDir);
        Directory.CreateDirectory(usbDriveDir);

        try
        {
            var msPath = Path.Combine(machineADir, "novel.txt");
            var covPath = Path.Combine(machineADir, "cover.jpg");
            File.WriteAllText(msPath, "Chapter 1\n\nOnce upon a time on a quiet moor.");
            File.WriteAllBytes(covPath, [0xFF, 0xD8, 0xFF, 0xD9]);

            var storeA = new ProjectStore(Path.Combine(machineADir, "projects"));
            var salesA = new KdpSalesService(Path.Combine(machineADir, "sales.json"));
            var book = new BookProject
            {
                Format = "paperback",
                Metadata = new BookMetadata { Title = "Bookshelf On The Go", AuthorFirstName = "Eleanor", AuthorLastName = "Vance" },
                Assets = new BookAssets { ManuscriptPath = msPath, CoverPath = covPath }
            };
            storeA.SaveProject(book);

            var portable = new PortableMediaService();
            var exported = portable.ExportToPortableRoot(usbDriveDir, storeA, salesA, new PortableStudioSettings("gold", "", "1.0.0"), includeInstaller: false);
            Assert.True(exported.Ok);
            Assert.Equal(1, exported.BooksExported);
            Assert.Equal(1, exported.ManuscriptsCopied);
            Assert.Equal(1, exported.CoversCopied);
            Assert.True(File.Exists(Path.Combine(exported.BookshelfFolder, "README-START-HERE.txt")));

            // Simulate plugging USB into Machine B
            var storeB = new ProjectStore(Path.Combine(machineBDir, "projects"));
            var salesB = new KdpSalesService(Path.Combine(machineBDir, "sales.json"));
            var imported = portable.ImportFromPortableRoot(usbDriveDir, storeB, salesB, machineBDir);
            Assert.True(imported.Ok);
            Assert.Equal(1, imported.BooksImported);
            Assert.Equal(1, imported.ManuscriptsRestored);
            Assert.Equal(1, imported.CoversRestored);
            Assert.Equal("gold", imported.Settings?.Theme);

            var restoredBook = Assert.Single(storeB.ListProjects());
            Assert.Equal("Bookshelf On The Go", restoredBook.Metadata.Title);
            Assert.True(File.Exists(restoredBook.Assets.ManuscriptPath));
            Assert.True(File.Exists(restoredBook.Assets.CoverPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void KdpPrintMathService_ComputesExactSpineGutterAndPreflight()
    {
        var book = new BookProject
        {
            Format = "paperback",
            Metadata = new BookMetadata
            {
                Title = "The Lantern at Moor's Edge",
                AuthorFirstName = "Eleanor",
                AuthorLastName = "Vance",
                DescriptionHtml = "<p>A richly drawn coastal mystery full of atmosphere and heart.</p>",
                Keywords = ["cozy mystery", "british coast", "village", "lantern", "detective"]
            },
            Paperback = new PaperbackOptions
            {
                TrimSize = "6 x 9 in",
                InkAndPaperType = "Black & white interior with cream paper",
                Bleed = "No Bleed"
            },
            Pricing = new BookPricing { ListPriceGbp = 8.99m }
        };

        var report = KdpPrintMathService.RunPreflight(book, 55000);
        Assert.True(report.Geometry.EstimatedPages >= 200);
        Assert.True(report.Geometry.SpineWidthInches > 0.45);
        Assert.Equal(0.500, report.Geometry.InsideGutterMarginInches);
        Assert.True(report.Geometry.SpineTextAllowed);
        Assert.True(report.Geometry.FullCoverWidthPx300Dpi > 3600);
    }

    [Fact]
    public void EpubExporterService_ProducesValidEpub3WithUncompressedMimetypeAndNav()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dtw-epub-test-" + Guid.NewGuid().ToString("N"));
        var epubPath = Path.Combine(tempDir, "test-book.epub");
        try
        {
            var book = new BookProject
            {
                Metadata = new BookMetadata
                {
                    Title = "The Lantern at Moor's Edge",
                    AuthorFirstName = "Eleanor",
                    AuthorLastName = "Vance"
                }
            };
            const string manuscript = "Chapter 1: Harbour Fog\n\nThe lantern flickered.\n\n***\n\nChapter 2: Low Tide\n\nMorning broke over the pier.";
            var res = EpubExporterService.Export(book, manuscript, epubPath, "cozy");
            Assert.True(res.Ok);
            Assert.True(File.Exists(epubPath));
            Assert.True(res.ChapterCount >= 2);

            using var zip = System.IO.Compression.ZipFile.OpenRead(epubPath);
            Assert.Equal("mimetype", zip.Entries[0].FullName);
            Assert.Contains(zip.Entries, e => e.FullName == "OEBPS/nav.xhtml");
            Assert.Contains(zip.Entries, e => e.FullName == "OEBPS/content.opf");
            Assert.Contains(zip.Entries, e => e.FullName == "OEBPS/style.css");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ManuscriptService_PreservesAuthorFrontMatterTitleCopyrightAndDedication()
    {
        const string authorBook = """
            The Lantern at Moor's Edge
            by Eleanor Vance

            Copyright © 2026 Eleanor Vance
            All rights reserved.

            Dedication
            For those who read late into the night.

            Chapter 1: Harbour Fog

            The salt wind rattled the harbour shutters.
            """;

        var cleaned = ManuscriptService.CleanImportedManuscript(authorBook);
        Assert.Contains("Copyright © 2026 Eleanor Vance", cleaned, StringComparison.Ordinal);
        Assert.Contains("For those who read late into the night.", cleaned, StringComparison.Ordinal);
        Assert.Contains("Chapter 1: Harbour Fog", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void ManuscriptAnalyzer_DoesNotFalselyFlagHumanCoversWithAiSubstringInPath()
    {
        var humanCoverBook = new BookProject
        {
            Assets = new BookAssets { CoverPath = @"C:\Users\Author\Paintings\MainCover-Daisy.jpg" }
        };
        var humanRes = ManuscriptAnalyzerService.SuggestAiDisclosure(humanCoverBook);
        Assert.False(humanRes.RequiresKdpDisclosure);
        Assert.Equal("None", humanRes.ImagesLevel);

        var geminiCoverBook = new BookProject
        {
            Assets = new BookAssets { CoverPath = @"C:\Users\Author\AppData\Local\DtwBookPublisher\covers\cover-12345678-20261230.png" }
        };
        var geminiRes = ManuscriptAnalyzerService.SuggestAiDisclosure(geminiCoverBook);
        Assert.True(geminiRes.RequiresKdpDisclosure);
        Assert.NotEqual("None", geminiRes.ImagesLevel);
    }

    [Fact]
    public void KdpSalesService_DeduplicatesRepeatedSnapshotImports()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dtw-sales-dedupe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new KdpSalesService(Path.Combine(tempDir, "sales.json"));
            var snap = new KdpSalesSnapshot("snap-abc123", DateTimeOffset.UtcNow, "CSV", 10, 500, 29.90m, "£", "Test", []);
            svc.SaveSnapshot(snap);
            svc.SaveSnapshot(snap);
            Assert.Single(svc.GetHistory());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RichFormatConverter_RoundTripsRtfDocxMarkdownAndStandaloneHtmlPreservingFormatting()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dtw-rich-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string richHtml = """
                <h1 style="text-align:center">Chapter One: The Brass Lantern</h1>
                <p>She held the <strong>heavy</strong> lantern — <em>“quietly,”</em> she whispered — with <u>steady</u> hands.</p>
                <blockquote>A letter left on the kitchen table before dawn.</blockquote>
                <ul><li>Harbour key</li><li>Tide table</li></ul>
                <hr class="scene-break"/>
                <div class="page-break" data-page-break="true"></div>
                <p>Morning broke across the sea wall.</p>
                """;

            // 1. Round-trip RTF
            var rtfPath = Path.Combine(tempDir, "novel.rtf");
            var savedRtf = ManuscriptService.Save(rtfPath, string.Empty, richHtml);
            Assert.Equal("rtf", savedRtf.Format);
            var loadedRtf = ManuscriptService.Load(rtfPath);
            Assert.Contains("<strong>heavy</strong>", loadedRtf.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("<em>", loadedRtf.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("<u>steady</u>", loadedRtf.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("—", loadedRtf.Content, StringComparison.Ordinal);
            Assert.Contains("page-break", loadedRtf.ContentHtml, StringComparison.Ordinal);

            // 2. Round-trip OpenXML DOCX
            var docxPath = Path.Combine(tempDir, "novel.docx");
            var savedDocx = ManuscriptService.Save(docxPath, string.Empty, richHtml);
            Assert.Equal("docx", savedDocx.Format);
            var loadedDocx = ManuscriptService.Load(docxPath);
            Assert.Contains("<h1", loadedDocx.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("<strong>heavy</strong>", loadedDocx.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("<u>steady</u>", loadedDocx.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("<blockquote>", loadedDocx.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("<li>Harbour key</li>", loadedDocx.ContentHtml, StringComparison.Ordinal);
            Assert.Contains("page-break", loadedDocx.ContentHtml, StringComparison.Ordinal);

            // 3. Markdown & Standalone HTML exports
            var blocks = RichFormatConverter.ParseHtmlToBlocks(richHtml);
            var md = RichFormatConverter.BlocksToMarkdown(blocks);
            Assert.Contains("# Chapter One: The Brass Lantern", md, StringComparison.Ordinal);
            Assert.Contains("**heavy**", md, StringComparison.Ordinal);
            Assert.Contains("> A letter left on the kitchen table", md, StringComparison.Ordinal);
            Assert.Contains("- Harbour key", md, StringComparison.Ordinal);

            var standaloneHtml = RichFormatConverter.BuildStandaloneHtmlDocument("The Brass Lantern", "Eleanor Vance", richHtml);
            Assert.Contains("<!DOCTYPE html>", standaloneHtml, StringComparison.Ordinal);
            Assert.Contains("The Brass Lantern", standaloneHtml, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PrintPdfExporterService_GeneratesValidKdpPaperbackPdf()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dtw-pdf-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var pdfPath = Path.Combine(tempDir, "paperback-print.pdf");
            var book = new BookProject
            {
                Format = "paperback",
                Metadata = new BookMetadata
                {
                    Title = "Harbour Fog",
                    AuthorFirstName = "Eleanor",
                    AuthorLastName = "Vance"
                },
                Paperback = new PaperbackOptions { TrimSize = "6 x 9 in" }
            };
            const string html = "<h1>Chapter 1</h1><p>The fog rolled quietly over the quay.</p><div class=\"page-break\" data-page-break=\"true\"></div><h1>Chapter 2</h1><p>Dawn lit the brass lantern.</p>";

            var res = PrintPdfExporterService.Export(book, html, pdfPath);
            Assert.True(res.Ok);
            Assert.True(File.Exists(pdfPath));
            Assert.True(res.PageCount >= 2);
            var rawHeader = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(pdfPath), 0, 8);
            Assert.StartsWith("%PDF-1.4", rawHeader, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ManuscriptAnalyzer_PreFlightDetectsOverlapsStemsOrphansStrayNotesAndSpellingDrift()
    {
        const string manuscript = """
            Chapter 1: Low Tide

            The wind rattled the harbour shutters before Sarah Whitmore even reached the kettle.
            Sarah checked the tide ledger and spotted [TODO: verify ferry departure time].
            She walked out onto the wet cobblestones listening to the gulls wheel overhead in the cold mist.

            Chapter 2: High Water

            "No," Sara Whitmore replied quickly.
            The wind rattled the harbour shutters again while she watched the lantern flicker.
            She walked out onto the wet cobblestones listening to the gulls wheel overhead in the cold mist.
            """;

        var result = ManuscriptAnalyzerService.Analyze(manuscript);
        Assert.NotNull(result.PreFlight);
        var pf = result.PreFlight!;
        Assert.True(pf.OverlapCount >= 1, "Expected chapter-boundary copy-paste overlap warning.");
        Assert.True(pf.OrphanOrStrayCount >= 2, "Expected both orphan dialogue opener and stray [TODO] note.");
        Assert.Contains(pf.Issues, i => i.Category == "stray-note");
        Assert.Contains(pf.Issues, i => i.Category == "orphan-dialogue");
        Assert.Contains(pf.Issues, i => i.Category == "spelling-drift");
        Assert.NotEmpty(pf.LivingCast);
    }

    [Fact]
    public void EditorialPatchService_ParsesInnerDialogueQuotesAndAppliesExactSplice()
    {
        const string chapterText = "Clara stepped onto the pier. \"Hold the lantern high,\" she whispered softly. The tide was turning.";
        const string chapterHtml = "<p>Clara stepped onto the pier. \"Hold the lantern high,\" she whispered softly. The tide was turning.</p>";
        const string rawAiReply = """
            VERDICT: SUGGESTIONS
            PATCH_OPS:
            - OP: REPLACE
              ANCHOR: ""Hold the lantern high," she whispered softly."
              SUGGESTION: ""Hold the lantern steady," she whispered."
              REASON: pacing
            - OP: DELETE
              ANCHOR: "The tide was turning."
              SUGGESTION: ""
              REASON: clarity
            """;

        var ops = EditorialPatchService.ParsePatchOps(rawAiReply, out var verdict);
        Assert.Equal("SUGGESTIONS", verdict);
        Assert.Equal(2, ops.Count);
        Assert.Equal("\"Hold the lantern high,\" she whispered softly.", ops[0].Anchor);
        Assert.Equal("\"Hold the lantern steady,\" she whispered.", ops[0].Suggestion);

        var ok = EditorialPatchService.TryApplyExactSplice(
            chapterText,
            chapterHtml,
            ops[0],
            out var nextText,
            out var nextHtml,
            out var err);
        Assert.True(ok, err);
        Assert.Contains("\"Hold the lantern steady,\" she whispered.", nextText, StringComparison.Ordinal);
        Assert.Contains("\"Hold the lantern steady,\" she whispered.", System.Net.WebUtility.HtmlDecode(nextHtml), StringComparison.Ordinal);
        Assert.Contains("Clara stepped onto the pier.", nextText, StringComparison.Ordinal);

        // Deterministic SHA-256 gating changes when text changes
        var shaBefore = EditorialPatchService.ComputeSectionSha256(chapterText);
        var shaAfter = EditorialPatchService.ComputeSectionSha256(nextText);
        Assert.NotEqual(shaBefore, shaAfter);
    }

    [Fact]
    public void ProjectStore_ArchivesAndRestoresTimeMachineSnapshots()
    {
        var tempStore = Path.Combine(Path.GetTempPath(), "dtw-snap-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProjectStore(tempStore);
            var proj = store.SaveProject(new BookProject
            {
                Metadata = new BookMetadata { Title = "Time Machine Book" }
            });

            var snap1 = store.ArchiveRevisionSnapshot(proj, "Chapter 1", "Initial draft", "First version text.", "<p>First version text.</p>");
            var snap2 = store.ArchiveRevisionSnapshot(proj, "Chapter 1", "Before suggestion", "Second version text.", "<p>Second version text.</p>");

            var reloaded = store.GetProject(proj.ProjectId);
            Assert.NotNull(reloaded);
            Assert.Equal(2, reloaded!.RevisionSnapshots.Count);
            Assert.Equal(snap2.SnapshotId, reloaded.RevisionSnapshots[0].SnapshotId);

            var restored = store.FindRevisionSnapshot(reloaded, snap1.SnapshotId);
            Assert.NotNull(restored);
            Assert.Equal("First version text.", restored!.Content);
            Assert.Equal("<p>First version text.</p>", restored.ContentHtml);
        }
        finally
        {
            if (Directory.Exists(tempStore))
                Directory.Delete(tempStore, recursive: true);
        }
    }
}
