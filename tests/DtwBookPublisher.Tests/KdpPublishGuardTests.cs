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
                    AuthorFirstName = "Auntie",
                    AuthorLastName = "DTW"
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
                AuthorFirstName = "Auntie",
                AuthorLastName = "DTW"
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
}
