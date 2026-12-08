using AgentStudio.Deploy;
using AgentStudio.Docs;
using AgentStudio.Git;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// AGT-4785. Pure projections use the supplied UTC timestamps and never read a clock.
public sealed class ProductStateProjectionTests
{
    private static readonly DateTime At = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DeployEnvironment StageDeclaration = new("stage", "demo", "Staging", 0, EnvironmentKinds.Staging);
    private static readonly DeployEnvironment ProductionDeclaration = new("production", "demo", "Production", 1, EnvironmentKinds.Production);

    // History, newest first: c3 changes a.md again and adds new.md, c2 adds c.md, c1 adds a.md.
    private static readonly PathChangeCommit C1 = new("c1".PadRight(40, '1'), At.AddHours(1), ["docs/a.md"]);
    private static readonly PathChangeCommit C2 = new("c2".PadRight(40, '2'), At.AddHours(2), ["docs/c.md"]);
    private static readonly PathChangeCommit C3 = new("c3".PadRight(40, '3'), At.AddHours(3), ["docs/a.md", "docs/new.md"]);
    private static readonly ProductRelease R1 = Release("r1", 1, C1.Sha, "0.9.4");
    private static readonly ProductRelease R2 = Release("r2", 2, C2.Sha, "0.9.5");

    [Fact]
    public void File_in_no_release_is_on_develop_and_not_changed_after_a_release()
    {
        var entry = ProductStateProjection.File(Facts(production: R2), "docs/new.md");

        Assert.Equal(ProductStates.OnDevelop, entry.State);
        Assert.False(entry.ChangedAfterRelease);
        Assert.Null(entry.Release);
        Assert.Equal(new ProductChange(C3.Sha, C3.AtUtc), entry.LastChange);
        Assert.All(entry.Environments, environment => Assert.Equal(ProductEnvironmentStates.NotDeployed, environment.State));
    }

    [Fact]
    public void File_in_an_older_release_but_changed_after_names_that_release_and_the_older_live_version()
    {
        var entry = ProductStateProjection.File(Facts(production: R2), "docs/a.md");

        Assert.Equal(ProductStates.OnDevelop, entry.State);
        Assert.True(entry.ChangedAfterRelease);
        Assert.Equal("r2", entry.Release?.Id);
        var production = entry.Environments.Single(item => item.EnvironmentId == "production");
        Assert.Equal((ProductEnvironmentStates.Older, "r2", At.AddHours(10)),
            (production.State, production.Release?.Id, production.SinceUtc));
        Assert.Equal(new ProductChange(C3.Sha, C3.AtUtc), entry.LastChange);
    }

    [Fact]
    public void File_live_on_one_of_two_environments_is_live_there_since_the_deploy()
    {
        var entry = ProductStateProjection.File(Facts(stage: R2, production: R1), "./docs\\c.md");

        Assert.Equal("docs/c.md", entry.Subject);
        Assert.Equal(ProductStates.Live, entry.State);
        Assert.False(entry.ChangedAfterRelease);
        Assert.Equal(("r2", "0.9.5"), (entry.Release?.Id, entry.Release?.ProductVersion));
        var stage = entry.Environments.Single(item => item.EnvironmentId == "stage");
        var production = entry.Environments.Single(item => item.EnvironmentId == "production");
        Assert.Equal((ProductEnvironmentStates.Live, At.AddHours(9)), (stage.State, stage.SinceUtc));
        Assert.Equal((ProductEnvironmentStates.NotDeployed, (DateTime?)null), (production.State, production.SinceUtc));
    }

    [Fact]
    public void File_whose_release_is_in_no_environment_is_released_with_the_earliest_containing_release()
    {
        var entry = ProductStateProjection.File(Facts(), "docs/c.md");

        Assert.Equal((ProductStates.Released, "r2"), (entry.State, entry.Release?.Id));
    }

    [Fact]
    public void Unreadable_release_history_is_unknown_never_a_negative_answer()
    {
        // No reachability is recorded for any release commit.
        var history = new PathHistoryBuilder();
        history.Reset(C3.Sha, [C3, C2, C1]);
        var facts = Facts(production: R2) with { Paths = history.Snapshot() };

        var production = ProductStateProjection.File(facts, "docs/a.md").Environments
            .Single(item => item.EnvironmentId == "production");

        Assert.Equal(ProductEnvironmentStates.Unknown, production.State);
        Assert.Equal(ProductStates.Unknown, ProductStateProjection.File(facts, "docs/untracked.md").State);
    }

    [Fact]
    public void Document_with_mixed_card_states_counts_each_state_and_takes_the_least_advanced()
    {
        var facts = Facts(production: R1, releases: [new(R1, ["WEB-1"]), new(R2, ["WEB-2"])],
            cardViews: Views(R1, R2, ["WEB-3"]));
        var cards = new ProductCardFact[]
        {
            new("WEB-1", "Live card", TaskStates.Completed, []),
            new("WEB-2", "Released card", TaskStates.Completed, []),
            new("WEB-3", "Integrated card", TaskStates.Completed, []),
            new("WEB-4", "Planned card", TaskStates.Ready, []),
            new("WEB-5", "Concept card", TaskStates.Completed, []),
        };

        var document = ProductStateProjection.Document(facts, "ledger", "DEMO-W1", "Ledger",
            "docs/ledger/index.html", cards, ["docs/ledger/index.html"]);

        Assert.Equal(ProductStateProjection.DocumentKind, document.Kind);
        Assert.Equal(new ProductStateCounts(Planned: 1, OnDevelop: 1, Released: 1, Live: 1, NoDelivery: 1, Unknown: 0),
            document.Counts);
        Assert.Equal(ProductStates.Planned, document.State);
        Assert.Equal(
            ["WEB-1:live", "WEB-2:released", "WEB-3:on-develop", "WEB-4:planned", "WEB-5:no-delivery"],
            document.Cards!.Select(card => $"{card.Subject}:{card.State}"));
        Assert.Equal("r1", document.Cards![0].Release?.Id);
        var production = document.Environments.Single(item => item.EnvironmentId == "production");
        Assert.Equal((ProductEnvironmentStates.Partial, 1, 4), (production.State, production.LiveCount, production.Total));
        Assert.Equal(ProductStates.Unknown, Assert.Single(document.Files!).State);
    }

    [Fact]
    public void Document_whose_cards_all_run_in_an_environment_is_live_there_with_its_current_release()
    {
        var facts = Facts(production: R2, releases: [new(R1, ["WEB-1"]), new(R2, ["WEB-2"])],
            cardViews: Views(R1, R2, r2Deployed: true));
        var cards = new ProductCardFact[] { new("WEB-1", null, TaskStates.Completed, []), new("WEB-2", null, TaskStates.Archive, []) };

        var document = ProductStateProjection.Document(facts, "ledger", null, null, "docs/ledger/index.html", cards, []);

        Assert.Equal((ProductStates.Live, "r2"), (document.State, document.Release?.Id));
        var production = document.Environments.Single(item => item.EnvironmentId == "production");
        Assert.Equal((ProductEnvironmentStates.Live, 2, 2, "r2"),
            (production.State, production.LiveCount, production.Total, production.Release?.Id));
    }

    [Fact]
    public void Document_without_delivered_cards_reads_the_state_of_its_own_files()
    {
        var document = ProductStateProjection.Document(Facts(production: R2), "guide", null, "Guide", "docs/a.md",
            [], ["docs/a.md", "docs/c.md"]);

        Assert.Equal(ProductStates.OnDevelop, document.State);
        Assert.True(document.ChangedAfterRelease);
        Assert.Equal(ProductEnvironmentStates.Older,
            document.Environments.Single(item => item.EnvironmentId == "production").State);
    }

    [Fact]
    public void Planned_environment_reads_planned_not_deployed_until_the_card_is_live_there()
    {
        var facts = Facts(production: R1, releases: [new(R1, ["WEB-1"])], cardViews: Views(R1, null, ["WEB-3"]));

        var waiting = ProductStateProjection.Card(facts, "WEB-3", new("WEB-3", null, TaskStates.Completed, ["prod"]));
        var live = ProductStateProjection.Card(facts, "WEB-1", new("WEB-1", null, TaskStates.Completed, ["Production"]));
        var planned = ProductStateProjection.Card(facts, "WEB-9", new("WEB-9", null, TaskStates.Backlog, ["staging", "qa"]));

        Assert.Equal(ProductStates.OnDevelop, waiting.State);
        Assert.Equal(["Production"], waiting.PlannedNotDeployed);
        Assert.True(waiting.Environments.Single(item => item.EnvironmentId == "production").Planned);
        Assert.Equal(ProductStates.Live, live.State);
        Assert.Empty(live.PlannedNotDeployed);
        Assert.Equal(ProductStates.Planned, planned.State);
        Assert.Equal(["Staging", "qa"], planned.PlannedNotDeployed);
    }

    [Fact]
    public void Uncut_slices_of_an_open_document_are_planned_cards_with_their_environments()
    {
        var item = new WorkbenchListItem("ledger", "Ledger", "", "active", null, At, "docs/ledger/index.html", true, null, [])
        {
            ImplementationTasks = [new() { Id = "S1", Title = "Store", Environments = ["prod"] }, new() { Title = "View" }],
        };
        var cards = new DossierCardList("demo", null, item.EntryPath, 2, 0,
            [new DossierCard("WEB-3", "id-3", "View", TaskStates.Ready, TaskStates.Ready, [], null, null, 1)]);

        var planned = ProductStateService.PlannedSlices(item, cards).ToArray();
        var document = ProductStateProjection.Document(Facts(production: R1), "ledger", null, "Ledger", item.EntryPath,
            [.. planned, new("WEB-3", "View", TaskStates.Ready, [])], []);

        Assert.Equal(["S1:Store"], planned.Select(card => $"{card.Key}:{card.Title}"));
        Assert.Equal((ProductStates.Planned, 2), (document.State, document.Counts!.Planned));
        Assert.Equal(["Production"], document.PlannedNotDeployed);
        Assert.Empty(ProductStateService.PlannedSlices(item with { Status = "documented" }, cards));
    }

    [Fact]
    public void Unknown_card_without_a_delivery_is_unknown()
    {
        Assert.Equal(ProductStates.Unknown, ProductStateProjection.Card(Facts(), "WEB-404", null).State);
    }

    [Fact]
    public void Studio_source_project_card_is_live_on_the_instance_by_ancestry_against_the_running_revision()
    {
        var instance = new ProductEnvironment(InstanceDeployService.EnvironmentId, "Production", EnvironmentKinds.Production, 0,
            R2, At.AddHours(20));
        var facts = Facts() with
        {
            Environments = [instance],
            StudioCards = new Dictionary<string, StudioCardLiveState>(StringComparer.OrdinalIgnoreCase)
            {
                ["AGT-1"] = new("live", C2.Sha, At.AddHours(21)),
                ["AGT-2"] = new("integrated-not-live"),
            },
            InstanceEnvironmentId = InstanceDeployService.EnvironmentId,
        };

        var live = ProductStateProjection.Card(facts, "AGT-1", null);
        var waiting = ProductStateProjection.Card(facts, "AGT-2", null);

        Assert.Equal((ProductStates.Live, At.AddHours(21), "r2"),
            (live.State, live.Environments[0].SinceUtc, live.Environments[0].Release?.Id));
        Assert.Equal(ProductStates.OnDevelop, waiting.State);
    }

    [Fact]
    public void Advancing_the_tip_puts_the_new_commits_first_and_keeps_release_ancestry()
    {
        var builder = new PathHistoryBuilder();
        builder.Reset(C2.Sha, [C2, C1]);
        builder.AddReachable(C1.Sha, [C1.Sha]);
        builder.Advance(C3.Sha, [C3]);

        var index = builder.Snapshot();

        Assert.Equal(C3.Sha, index.Tip);
        Assert.Equal([C3.Sha, C1.Sha], index.Changes("docs/a.md").Select(id => index.Change(id).Sha));
        Assert.True(index.Contains(C1.Sha, index.Changes("docs/a.md")[1]));
        Assert.False(index.Contains(C1.Sha, index.Changes("docs/a.md")[0]));
        Assert.Null(index.Contains(C3.Sha, index.Changes("docs/a.md")[0]));
    }

    private static ProductStateFacts Facts(ProductRelease? stage = null, ProductRelease? production = null,
        IReadOnlyList<ProductReleaseFact>? releases = null, IReadOnlyDictionary<string, CardDeploymentView>? cardViews = null)
        => new("demo", At.AddDays(1), "develop", C3.Sha,
            [
                new ProductEnvironment("stage", "Staging", EnvironmentKinds.Staging, 0, stage, stage is null ? null : At.AddHours(9)),
                new ProductEnvironment("production", "Production", EnvironmentKinds.Production, 1, production,
                    production is null ? null : At.AddHours(10)),
            ],
            releases ?? [new(R1, []), new(R2, [])],
            cardViews ?? new Dictionary<string, CardDeploymentView>(),
            new Dictionary<string, StudioCardLiveState>(), null, Builder().Snapshot());

    private static PathHistoryBuilder Builder()
    {
        var builder = new PathHistoryBuilder();
        builder.Reset(C3.Sha, [C3, C2, C1]);
        builder.AddReachable(C1.Sha, [C1.Sha]);
        builder.AddReachable(C2.Sha, [C2.Sha, C1.Sha]);
        return builder;
    }

    /// <summary>The real card projection: r1 succeeded in Production; r2 is released and, if asked, deployed there too.</summary>
    private static IReadOnlyDictionary<string, CardDeploymentView> Views(ProductRelease r1, ProductRelease? r2,
        IEnumerable<string>? integrated = null, bool r2Deployed = false)
    {
        var releases = new[] { ToRelease(r1, ["WEB-1"]) }
            .Concat(r2 is null ? [] : [ToRelease(r2, ["WEB-2"])]).ToArray();
        var deployments = new[]
        {
            new Deployment("d1", r1.Id, "production", DeploymentStates.Succeeded, At.AddHours(10), At.AddHours(10), null, [],
                DeploymentTriggers.Deploy, null, At.AddHours(10)),
        };
        var deployed = r2 is not null && r2Deployed
            ? deployments.Append(new Deployment("d2", r2.Id, "production", DeploymentStates.Succeeded, At.AddHours(11),
                At.AddHours(11), null, [], DeploymentTriggers.Deploy, null, At.AddHours(11))).ToArray()
            : deployments;
        return CardDeploymentProjection.Project("demo", [StageDeclaration, ProductionDeclaration], releases, deployed,
                integrated, (origin, target) => origin.CreatedAtUtc <= target.CreatedAtUtc)
            .ToDictionary(view => view.CardKey, StringComparer.OrdinalIgnoreCase);
    }

    private static Release ToRelease(ProductRelease release, IReadOnlyList<string> cards)
        => new(release.Id, "demo", release.Version, release.CommitSha, [], "1", "1", cards, release.CreatedAtUtc, "stable");

    private static ProductRelease Release(string id, int hour, string commit, string productVersion)
        => new(id, $"2026.12.01.{hour}", commit, At.AddHours(hour), productVersion, "v" + productVersion, 0);
}
