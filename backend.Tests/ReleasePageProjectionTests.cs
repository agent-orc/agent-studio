using AgentStudio.Deploy;
using AgentStudio.Git;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: pure projections over fixed release records (AGT-4788).
public sealed class ReleasePageProjectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "release-pages-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static readonly DateTime T0 = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

    private static Release ReleaseOf(string id, string version, char commit, DateTime at, string channel = "default",
        params string[] keys)
        => new(id, "demo", version, new string(commit, 40), [], "process", "variables", keys, at, channel);

    [Fact]
    public void Cards_group_by_plan_with_plans_by_title_and_cards_without_a_plan_last()
    {
        var notes = new ReleaseNotesResponse("r2", "2026.12.08.1", false,
        [
            new ReleaseNote("SHOP-4", "Checkout keeps the basket"),
            new ReleaseNote("SHOP-1", "Customers can keep items in a basket.", Edited: true),
            new ReleaseNote("SHOP-3", "Faster search"),
            new ReleaseNote("SHOP-2", "Rename the basket table", Maintenance: true),
            new ReleaseNote("SHOP-5", "Update the build image", Maintenance: true),
        ]);
        var basket = new ReleaseCardPlan("docs/basket/index.html", "basket", "Basket");
        var plans = new Dictionary<string, ReleaseCardPlan>
        {
            ["SHOP-1"] = basket, ["SHOP-2"] = basket, ["SHOP-4"] = basket,
            ["SHOP-3"] = new("docs/archive-search/index.html", null, "Archive search"),
        };
        var titles = new Dictionary<string, string> { ["SHOP-1"] = "Add basket", ["SHOP-3"] = "Faster search" };

        var grouped = ReleasePageProjection.Plans(notes, titles, plans);

        Assert.Equal(["Archive search", "Basket", ReleasePageProjection.WithoutPlanTitle], grouped.Select(plan => plan.Title));
        Assert.Equal(["SHOP-1", "SHOP-4", "SHOP-2"], grouped[1].Cards.Select(card => card.Key));
        Assert.Equal(new ReleasePageCard("SHOP-1", "Add basket", "Customers can keep items in a basket.", false, true),
            grouped[1].Cards[0]);
        Assert.True(grouped[1].Cards[2].Maintenance);
        Assert.Equal(("docs/basket/index.html", "basket"), (grouped[1].DossierPath, grouped[1].DossierId));
        Assert.Null(grouped[2].DossierPath);
        Assert.Equal([new ReleasePageCard("SHOP-5", "SHOP-5", "Update the build image", true, false)], grouped[2].Cards);
    }

    [Fact]
    public void A_release_without_unplanned_cards_has_no_empty_group()
    {
        var notes = new ReleaseNotesResponse("r", "v", true, [new ReleaseNote("SHOP-1", "Add basket")]);
        var grouped = ReleasePageProjection.Plans(notes, new Dictionary<string, string>(),
            new Dictionary<string, ReleaseCardPlan> { ["SHOP-1"] = new("docs/basket/index.html", null, "Basket") });
        Assert.Equal(["Basket"], grouped.Select(plan => plan.Title));
    }

    [Fact]
    public void Previous_release_is_the_newest_earlier_release_of_the_same_channel_and_kind_at_another_commit()
    {
        var oldest = ReleaseOf("a", "2026.12.06.1", 'a', T0.AddDays(-2));
        var other = ReleaseOf("b", "2026.12.07.1", 'b', T0.AddDays(-1), channel: "hotfix");
        var instance = ReleaseOf(InstanceDeployService.ReleaseIdPrefix + "c", "0.9.6", 'c', T0.AddHours(-3));
        var sameCommit = ReleaseOf("d", "2026.12.08.0", 'e', T0.AddHours(-1));
        var current = ReleaseOf("e", "2026.12.08.1", 'e', T0);
        var later = ReleaseOf("f", "2026.12.08.2", 'f', T0.AddHours(1));
        Release[] releases = [later, current, sameCommit, instance, other, oldest];

        Assert.Equal("a", ReleasePageProjection.Previous(releases, current)?.Id);
        Assert.Null(ReleasePageProjection.Previous(releases, oldest));
        Assert.Null(ReleasePageProjection.Previous(releases, instance));
        Assert.Equal("e", ReleasePageProjection.Previous(releases, later)?.Id);
    }

    [Fact]
    public void A_version_finds_its_newest_release_and_an_id_finds_its_release()
    {
        var first = ReleaseOf("a", "0.9.6", 'a', T0);
        var again = ReleaseOf("b", "0.9.6", 'b', T0.AddHours(1));
        Assert.Equal("b", ReleasePageProjection.Find([first, again], "0.9.6")?.Id);
        Assert.Equal("a", ReleasePageProjection.Find([first, again], "a")?.Id);
        Assert.Null(ReleasePageProjection.Find([first, again], "0.9.7"));
    }

    [Fact]
    public void Live_in_lists_the_environments_whose_current_release_it_is_with_the_time_it_went_live()
    {
        var release = ReleaseOf("r", "2026.12.08.1", 'a', T0);
        var older = ReleaseOf("o", "2026.12.07.1", 'b', T0.AddDays(-1));
        static DeployEnvironment Environment(string id, int order, string kind) => new(id, "demo", id, order, kind);
        Deployment Run(string environment, DateTime finished) => new("run-" + environment, "r", environment,
            DeploymentStates.Succeeded, finished.AddMinutes(-5), finished, null, [], DeploymentTriggers.Deploy, null,
            finished.AddMinutes(-6));
        var statuses = new[]
        {
            new EnvironmentStatus(Environment("production", 2, EnvironmentKinds.Production), release,
                Run("production", T0.AddHours(3)), null, [], EnvironmentHealth.Healthy),
            new EnvironmentStatus(Environment("stage", 1, EnvironmentKinds.Staging), release, Run("stage", T0.AddHours(1)),
                null, [], EnvironmentHealth.Healthy),
            new EnvironmentStatus(Environment("dev", 0, EnvironmentKinds.Other), older, null, release, [],
                EnvironmentHealth.Healthy),
            new EnvironmentStatus(Environment("preview-shop-1", -1, EnvironmentKinds.Preview), release, null, null, [],
                EnvironmentHealth.Healthy),
            new EnvironmentStatus(Environment("studio", 3, EnvironmentKinds.Production), release, null, null, [],
                EnvironmentHealth.Healthy) { Instance = new InstanceEnvironmentFacts(T0.AddHours(4), null) },
        };

        Assert.Equal(
            [("stage", (DateTime?)T0.AddHours(1)), ("production", T0.AddHours(3)), ("studio", T0.AddHours(4))],
            ReleasePageProjection.LiveIn(statuses, "r").Select(item => (item.EnvironmentId, item.SinceUtc)));
    }

    [Theory]
    [InlineData("docs/concepts/designated-topics/deploy.md", "document", "current-state", "wiki", "concepts/designated-topics/deploy.md")]
    [InlineData("docs/operations/setup/github-app.md", "document", "guide", "wiki", "operations/setup/github-app.md")]
    [InlineData("docs/quality/angular-components.md", "document", "guide", "wiki", "quality/angular-components.md")]
    [InlineData("docs/system/domains/tasks.md", "document", "reference", "wiki", "system/domains/tasks.md")]
    [InlineData("docs/operator-persona/index.html", "document", "dossier", "wiki", "operator-persona/index.html")]
    [InlineData("docs/repo-metadata.md", "document", "document", "wiki", "repo-metadata.md")]
    [InlineData("AGENTS.md", "instruction", "agent-doc", "steering", null)]
    [InlineData("frontend/AGENTS.md", "instruction", "agent-doc", "steering", null)]
    [InlineData(".github/copilot-instructions.md", "instruction", "agent-doc", "steering", null)]
    [InlineData(".agents/skills/task-api/SKILL.md", "instruction", "skill", "none", null)]
    [InlineData("agent-rules/core.md", "instruction", "rule", "none", null)]
    [InlineData("prompts/runtime/coding.md", "instruction", "prompt", "prompts", null)]
    [InlineData("backend/Policies/prompt-rules/card-writing-guide.md", "instruction", "prompt", "prompts", null)]
    [InlineData("backend/Policies/team-members/dispatcher.role.v1.json", "instruction", "charter", "none", null)]
    [InlineData("backend/Policies/team-members/historian.team-member.json", "team-member", "team-member", "team-member", "historian")]
    public void Paths_sort_into_documents_instructions_and_teamMembers(string path, string group, string kind,
        string link, string? target)
        => Assert.Equal(new ReleaseChangedPath(group, kind, path, "changed", null, link, target),
            ReleaseChangeClassifier.Classify(new GitPathChange("M", path)));

    [Theory]
    [InlineData("docs/assets/diagram.png")]
    [InlineData("docs/operator-persona/workbench.json")]
    [InlineData("prompts/runtime/coding.meta.json")]
    [InlineData("backend/Policies/team-members/revisions.lock.json")]
    [InlineData("backend/Policies/team-members/dispatcher.grants.v1.json")]
    [InlineData("backend/Features/Deploy/DeployService.cs")]
    public void Assets_sidecars_and_product_code_are_not_listed(string path)
        => Assert.Null(ReleaseChangeClassifier.Classify(new GitPathChange("M", path)));

    [Fact]
    public void A_removed_document_keeps_its_path_but_has_no_page_to_open()
        => Assert.Equal(new ReleaseChangedPath("document", "guide", "docs/operations/old.md", "removed", null, "none", null),
            ReleaseChangeClassifier.Classify(new GitPathChange("D", "docs/operations/old.md")));

    [Fact]
    public void Name_status_output_reads_additions_removals_and_renames()
        => Assert.Equal(
            [
                new GitPathChange("A", "docs/new.md"),
                new GitPathChange("R", "docs/after.md", "docs/before.md"),
                new GitPathChange("D", "docs/gone.md"),
                new GitPathChange("M", "AGENTS.md"),
                new GitPathChange("A", "docs/copy.md"),
            ],
            GitService.ParseNameStatus(
                "A\0docs/new.md\0R087\0docs/before.md\0docs/after.md\0D\0docs/gone.md\0M\0AGENTS.md\0C100\0docs/new.md\0docs/copy.md\0"));

    [Fact]
    public void Changelog_section_is_generated_from_the_release_page()
    {
        var page = new ReleasePageView(
            new ReleasePageRef("r2", "2026.12.08.1", new string('b', 40), "default", T0),
            new ReleasePageRef("r1", "2026.12.07.3", new string('a', 40), "default", T0.AddDays(-1)), false,
            [new ReleasePageEnvironment("production", "Production", EnvironmentKinds.Production, T0.AddHours(2))],
            [
                new ReleasePagePlan("docs/basket/index.html", "basket", "Basket",
                [
                    new ReleasePageCard("SHOP-1", "Add basket", "Customers can keep items\nin a basket.", false, true),
                    new ReleasePageCard("SHOP-2", "Rename table", "Rename table", true, false),
                ]),
                new ReleasePagePlan(null, null, ReleasePageProjection.WithoutPlanTitle,
                    [new ReleasePageCard("SHOP-3", "Faster search", "Faster search", false, false)]),
            ],
            new ReleasePageChanges(ReleasePageChangeStates.Ready, null,
                [
                    new ReleaseChangedPath("document", "guide", "docs/operations/setup/start.md", "renamed",
                        "docs/operations/setup/first-steps.md", "wiki", "operations/setup/start.md"),
                    new ReleaseChangedPath("document", "current-state", "docs/concepts/designated-topics/deploy.md", "added",
                        null, "wiki", "concepts/designated-topics/deploy.md"),
                ],
                [new ReleaseChangedPath("instruction", "agent-doc", "AGENTS.md", "changed", null, "steering", null)],
                [
                    new ReleaseTeamMemberRevision("historian", "Historian", "2026.11.1", "2026.12.1", "changed"),
                    new ReleaseTeamMemberRevision("scout", "Scout", null, "2026.12.1", "added"),
                ]));

        Assert.Equal("""
            ## [2026.12.08.1] - 2026-12-08

            <!-- generated-release-section: 2026.12.08.1 -->

            Generated from the release record: commit `bbbbbbbbb`, channel `default`, compared with 2026.12.07.3 (`aaaaaaaaa`). Edit release notes in the Studio, not here.

            ### Basket

            Plan: `docs/basket/index.html`

            - Customers can keep items in a basket. (SHOP-1)
            - Maintenance: Rename table (SHOP-2)

            ### Without a plan

            - Faster search (SHOP-3)

            ### Documents and guides

            - Renamed guide `docs/operations/setup/first-steps.md` to `docs/operations/setup/start.md`
            - Added current state `docs/concepts/designated-topics/deploy.md`

            ### Instructions

            - Changed agent doc `AGENTS.md`

            ### Team members

            - Historian (`historian`): revision 2026.11.1 to 2026.12.1
            - Scout (`scout`): added at revision 2026.12.1

            """.ReplaceLineEndings("\n"), ReleaseChangelogSection.Render(page));
        Assert.DoesNotContain('—', ReleaseChangelogSection.Render(page));
    }

    [Theory]
    [InlineData(ReleasePageChangeStates.FirstRelease, "This is the first release of its channel")]
    [InlineData(ReleasePageChangeStates.Unavailable, "Documents, instructions and team members: not compared (Git is down).")]
    public void Changelog_section_says_why_changes_are_missing(string state, string expected)
    {
        var page = new ReleasePageView(new ReleasePageRef("r1", "0.9.6", "abc1234", "default", T0), null, true, [], [],
            new ReleasePageChanges(state, "Git is down", [], [], []));
        var section = ReleaseChangelogSection.Render(page);
        Assert.Contains("No cards are attributed to this release.", section);
        Assert.Contains(expected, section);
    }

    [Fact]
    public async Task The_diff_of_two_release_commits_is_computed_off_the_read_once_and_stored_for_every_later_read()
    {
        var from = new string('a', 40);
        var to = new string('b', 40);
        var diffs = 0;
        var store = new DeployStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build());
        var teamMembers = new Dictionary<(string Commit, string Path), string>
        {
            [(from, "backend/Policies/team-members/historian.team-member.json")] = """{"title":"Historian","revision":"2026.11.1"}""",
            [(to, "backend/Policies/team-members/historian.team-member.json")] = """{"title":"Historian","revision":"2026.12.1"}""",
            [(to, "backend/Policies/team-members/scout.team-member.json")] = """{"title":"Scout","revision":"2026.12.1"}""",
        };
        IReadOnlyList<string>? pathspecs = null;
        var index = new ReleaseChangeIndex(store, new FakeTimeProvider(new DateTimeOffset(T0)), NullLogger.Instance,
            (repo, a, b, specs) =>
            {
                diffs++;
                pathspecs = specs;
                return a == from && b == to
                    ? [
                        new GitPathChange("M", "docs/operations/setup/runbook.md"),
                        new GitPathChange("R", "docs/operations/setup/start.md", "docs/operations/setup/first-steps.md"),
                        new GitPathChange("A", ".agents/skills/release/SKILL.md"),
                        new GitPathChange("M", "backend/Policies/team-members/historian.team-member.json"),
                        new GitPathChange("A", "backend/Policies/team-members/scout.team-member.json"),
                        new GitPathChange("M", "backend/Policies/team-members/revisions.lock.json"),
                        new GitPathChange("M", "docs/assets/diagram.png"),
                    ]
                    : null;
            },
            (repo, commit, path) => teamMembers.GetValueOrDefault((commit, path)));

        var first = index.Read("demo", "/repo", from, to);
        Assert.Equal((null, ReleasePageChangeStates.Pending), (first.Changes, first.State));
        await index.WhenIdle("demo", from, to);
        var (changes, state, _) = index.Read("demo", "/repo", from, to);

        Assert.Equal(ReleasePageChangeStates.Ready, state);
        Assert.Same(ReleaseChangeClassifier.Pathspecs, pathspecs);
        Assert.Equal(["docs/operations/setup/runbook.md", "docs/operations/setup/start.md", ".agents/skills/release/SKILL.md"],
            changes!.Paths.Select(path => path.Path));
        Assert.Equal(
            [
                new ReleaseTeamMemberRevision("historian", "Historian", "2026.11.1", "2026.12.1", "changed"),
                new ReleaseTeamMemberRevision("scout", "Scout", null, "2026.12.1", "added"),
            ],
            changes.TeamMembers);
        Assert.Equal(1, diffs);
        Assert.Equal(changes.Paths, new ReleaseChangeIndex(store, new FakeTimeProvider(), NullLogger.Instance,
            (_, _, _, _) => throw new InvalidOperationException("A stored set is never compared again."),
            (_, _, _) => null).Read("demo", "/repo", from, to).Changes!.Paths);
    }

    [Fact]
    public async Task A_failed_comparison_reads_as_unavailable_and_a_missing_repository_never_starts_one()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(T0));
        var diffs = 0;
        var index = new ReleaseChangeIndex(new DeployStore(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build()), clock, NullLogger.Instance,
            (_, _, _, _) => { diffs++; return null; }, (_, _, _) => null);
        var from = new string('c', 40);
        var to = new string('d', 40);

        Assert.Equal(ReleasePageChangeStates.Unavailable, index.Read("demo", null, from, to).State);
        Assert.Equal(ReleasePageChangeStates.Unavailable, index.Read("demo", "/repo", "refs/heads/main", to).State);
        Assert.Equal(0, diffs);
        Assert.Equal(ReleasePageChangeStates.Pending, index.Read("demo", "/repo", from, to).State);
        await index.WhenIdle("demo", from, to);
        Assert.Equal(ReleasePageChangeStates.Unavailable, index.Read("demo", "/repo", from, to).State);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(ReleasePageChangeStates.Pending, index.Read("demo", "/repo", from, to).State);
        await index.WhenIdle("demo", from, to);
        Assert.Equal(2, diffs);
    }
}
