using AgentStudio.DecisionRecords;
using AgentStudio.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ProjectProposalManagementTests
{
    [Fact]
    public void Rejection_keeps_the_shared_decision_id_in_the_proposal()
    {
        const string project = "Project";
        const string id = "release-survey";
        var root = Directory.CreateTempSubdirectory("proposal-").FullName;
        try
        {
            var checkout = Path.Combine(root, "checkout");
            var directory = Path.Combine(checkout, "docs", "concepts", "proposals");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, id + ".md"), """
                ---
                id: release-survey
                status: proposed
                proposal: "Move the release notes."
                ---
                """);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(root, "installation"),
                ["WatchPaths:0:Name"] = project,
                ["WatchPaths:0:Path"] = Path.Combine(root, "jobs"),
                ["WatchPaths:0:RootPath"] = checkout,
            }).Build();
            var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
            var records = new StudioDecisionStore(config, registry);
            var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
            var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
            var mutations = new TaskMutationService(scanner, new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
                registry, new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);
            ProjectProposalService Service() =>
                new(scanner, registry, mutations, NullLogger<ProjectProposalService>.Instance, decisions: records);

            var result = Service().Decide(project, id, "reject", "Keep the existing layout.")!;
            Assert.NotNull(result.Proposal.DecisionId);
            var record = records.Read(result.Proposal.DecisionId)!;
            Assert.Equal("reject", record.Choice);
            var replay = Service().Decide(project, id, "reject", "Keep the existing layout.")!;
            Assert.Equal(record.Id, replay.Proposal.DecisionId);
            Assert.Single(records.Read(record.Id)!.Timeline);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CliDraftParser_NormalizesTheStructuredProposal()
    {
        var draft = ProjectProposalDraftingService.ParseDraft("""
            ```json
            {"finding":"Responsiveness is not represented in the current narrow layout.","proposal":"Make responsiveness explicit and collapse secondary navigation.","estimatedEffort":"MEDIUM","severity":"critical","categories":["responsiveness","navigation"]}
            ```
            """);

        Assert.Equal("medium", draft.EstimatedEffort);
        Assert.Equal("critical", draft.Severity);
        Assert.Equal(["responsiveness", "navigation"], draft.Categories);
    }

    [Fact]
    public void MarkdownHistory_PreservesTopicSourceAndBothFeedbackForms()
    {
        var proposal = new ProjectProposal(
            "survey-001", "2026-07-13", "Narrow layouts clip the content.", "assets/001.png",
            "Collapse secondary navigation on narrow layouts.", "medium", "critical", "rejected", null,
            "Responsiveness", ["responsiveness", "navigation"], "Visual survey: narrow.png",
            "The proposal must identify responsiveness as its governing topic.",
            "Da muss ganz klar Responsiveness stehen.", "2026-07-13/survey-001.md", DateTime.UtcNow);

        var markdown = ProjectProposalService.Render(proposal);

        Assert.Contains("topic: \"Responsiveness\"", markdown);
        Assert.Contains("## Rejection feedback", markdown);
        Assert.Contains("Da muss ganz klar Responsiveness stehen.", markdown);
    }
}
