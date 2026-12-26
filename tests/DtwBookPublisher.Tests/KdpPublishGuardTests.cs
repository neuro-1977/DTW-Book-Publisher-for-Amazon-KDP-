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
        Assert.Equal(KdpPipelineStage.Draft, result.FinalStage);
        Assert.Contains("No Amazon KDP draft", result.Summary, StringComparison.Ordinal);
        Assert.Contains(result.Logs, entry => entry.Stage == "HardStopGuard" && entry.Message.Contains("NEVER clicked", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DraftClickWithoutServerReadbackCannotClaimSavedBook()
    {
        var clicked = KdpAutomationService.BuildUnverifiedSaveAsDraftResult(true, []);
        Assert.False(clicked.Succeeded);
        Assert.True(clicked.StoppedAtSaveAsDraft);
        Assert.Equal(KdpPipelineStage.PricingConfigured, clicked.FinalStage);
        Assert.Contains("unverified", clicked.Summary, StringComparison.OrdinalIgnoreCase);
        var unavailable = KdpAutomationService.BuildUnverifiedSaveAsDraftResult(false, []);
        Assert.False(unavailable.Succeeded);
        Assert.False(unavailable.StoppedAtSaveAsDraft);
        Assert.Equal(KdpPipelineStage.Draft, unavailable.FinalStage);
    }

    [Fact]
    public void AuthorDeclarationsDefaultToUnreviewedAndRequireExplicitJsonValues()
    {
        var project = new BookProject();
        Assert.False(project.Metadata.PublishingRightsConfirmed);
        Assert.False(project.Metadata.AdultContentReviewed);
        Assert.False(project.Metadata.AiDisclosureConfirmed);
        const string reviewed = """
            {
              "metadata": {
                "publishingRightsConfirmed": true,
                "adultContentReviewed": true,
                "aiDisclosureConfirmed": true,
                "adultContent": false,
                "aiDisclosure": { "text": "AI-Assisted", "images": "None", "translations": "None" }
              }
            }
            """;
        var parsed = System.Text.Json.JsonSerializer.Deserialize<BookProject>(
            reviewed, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(parsed);
        Assert.True(parsed.Metadata.PublishingRightsConfirmed);
        Assert.True(parsed.Metadata.AdultContentReviewed);
        Assert.True(parsed.Metadata.AiDisclosureConfirmed);
        Assert.Equal("AI-Assisted", parsed.Metadata.AiDisclosure.Text);
    }

    [Fact]
    public void BrowserBridgeNeverInventsCopyrightAiProvidersOrDraftConfirmation()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? source = null;
        for (var depth = 0; depth < 9 && directory is not null; depth++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "extension", "background.js");
            if (!File.Exists(candidate)) continue;
            source = File.ReadAllText(candidate);
            break;
        }

        Assert.NotNull(source);
        Assert.Contains("b.publishingRightsConfirmed === true", source, StringComparison.Ordinal);
        Assert.Contains("b.aiDisclosureConfirmed === true", source, StringComparison.Ordinal);
        Assert.Contains("b.adultContentReviewed === true", source, StringComparison.Ordinal);
        Assert.Contains("draftPersisted: false", source, StringComparison.Ordinal);
        Assert.DoesNotContain("const toolName = txt.includes('image') ? 'Gemini' : 'Multiple';", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Saved safely via", source, StringComparison.Ordinal);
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
            var exported = portable.ExportToPortableRoot(usbDriveDir, storeA, salesA, new PortableStudioSettings("gold", "", "0.9.2"), includeInstaller: false);
            Assert.True(exported.Ok);
            Assert.Equal(1, exported.BooksExported);
            Assert.Equal(1, exported.ManuscriptsCopied);
            Assert.Equal(1, exported.CoversCopied);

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
}
