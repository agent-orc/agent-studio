using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using AgentStudio.Git;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// AGT-4788: release pages compare two real release commits of the fixture repository.
public sealed partial class DeployServiceTests
{
    private const string ReleasePageRoute = "/api/projects/{projectName}/deploy/release-pages/{version}";

    // MachineBound: the fixture repository runs real git; ReleasePageProjectionTests prove the same rules without it.
    [Fact, Trait("Category", "MachineBound")]
    public async Task Release_page_lists_what_changed_between_the_two_release_commits_without_git_on_the_read()
    {
        var (deploy, _, store) = Build();
        var (first, second) = TwoReleasesWithDocumentChanges(deploy);
        var index = new ReleaseChangeIndex(store, _git!, _clock, NullLogger<ReleaseChangeIndex>.Instance);
        var pages = new ReleasePageService(deploy, index, _git!, _scanner!);
        // The Deploy area reads the status first; that read owns the declaration refresh.
        deploy.Status("demo");

        ReleasePageView pending;
        using (var scope = GitReadRequestGuard.BeginRead("GET", ReleasePageRoute))
        {
            pending = pages.Page("demo", second.Version)!;
            Assert.Equal(0, scope.Spawns);
        }
        Assert.Equal(ReleasePageChangeStates.Pending, pending.Changes.State);
        Assert.Equal(first.Version, pending.Previous!.Version);
        Assert.Null(pages.Changelog("demo", second.Version)!.Markdown);

        await index.WhenIdle("demo", first.CommitSha, second.CommitSha);
        ReleasePageView page;
        using (var scope = GitReadRequestGuard.BeginRead("GET", ReleasePageRoute))
        {
            page = pages.Page("demo", second.Version)!;
            Assert.Equal(0, scope.Spawns);
        }

        Assert.Equal(ReleasePageChangeStates.Ready, page.Changes.State);
        Assert.Equal(
            [
                ("docs/concepts/designated-topics/deploy.md", ReleaseChangeKinds.CurrentState, "added"),
                ("docs/operations/setup/runbook.md", ReleaseChangeKinds.Guide, "changed"),
                ("docs/operations/setup/start.md", ReleaseChangeKinds.Guide, "renamed"),
            ],
            page.Changes.Documents.Select(item => (item.Path, item.Kind, item.Status)));
        Assert.Equal("docs/operations/setup/first-steps.md",
            page.Changes.Documents.Single(item => item.Status == "renamed").OldPath);
        Assert.Equal(
            [
                (".agents/skills/release/SKILL.md", ReleaseChangeKinds.Skill, "added"),
                ("AGENTS.md", ReleaseChangeKinds.AgentDoc, "changed"),
            ],
            page.Changes.Instructions.Select(item => (item.Path, item.Kind, item.Status)));
        Assert.Equal(new ReleaseTeamMemberRevision("historian", "Historian", "2026.11.1", "2026.12.1", "changed"),
            page.Changes.TeamMembers.Single());
        Assert.Equal([("Demo plan", "demo-plan"), (ReleasePageProjection.WithoutPlanTitle, null)],
            page.Plans.Select(plan => (plan.Title, plan.DossierId)));
        Assert.Equal(["DEMO-1"], page.Plans[0].Cards.Select(card => card.Key));
        Assert.Equal("Show what shipped", page.Plans[0].Cards[0].Note);
        Assert.NotNull(store.ReadReleaseChanges("demo", first.CommitSha, second.CommitSha));

        var section = pages.Changelog("demo", second.Version)!.Markdown!;
        Assert.StartsWith($"## [{second.Version}] - {second.CreatedAtUtc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}\n\n"
            + ReleaseChangelogSection.Marker(second.Version), section);
        Assert.Contains("### Demo plan\n\nPlan: `docs/demo-plan/index.html`\n\n- Show what shipped (DEMO-1)\n", section);
        Assert.Contains("### Without a plan\n\n- Maintenance: Fix the badge (DEMO-2)\n", section);
        Assert.Contains("- Added current state `docs/concepts/designated-topics/deploy.md`\n", section);
        Assert.Contains("- Renamed guide `docs/operations/setup/first-steps.md` to `docs/operations/setup/start.md`\n", section);
        Assert.Contains("- Historian (`historian`): revision 2026.11.1 to 2026.12.1\n", section);

        Assert.Equal(ReleasePageChangeStates.FirstRelease, pages.Page("demo", first.Version)!.Changes.State);
        Assert.Equal(second.Id, pages.Page("demo", second.Id)!.Release.ReleaseId);
        Assert.Null(pages.Page("demo", "1999.01.01.1"));
        Assert.Equal([second.Version, first.Version], pages.List("demo")!.Select(item => item.Release.Version));
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Release_page_routes_answer_the_page_the_markdown_section_and_the_changelog_file()
    {
        var (deploy, _, _) = Build();
        var (first, second) = TwoReleasesWithDocumentChanges(deploy);
        File.WriteAllText(Path.Combine(_repo, ReleasePageService.ChangelogFileName), "# Changelog\n\n## [0.9.5]\n\n- Hand-written history.\n");
        await using var factory = LocalFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        // As the Deploy area does, the status read refreshes the declarations before the pages are read.
        (await client.GetAsync("/api/projects/demo/deploy/status")).Dispose();

        using var list = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/release-pages"));
        Assert.Equal(second.Version, list.RootElement[0].GetProperty("release").GetProperty("version").GetString());
        Assert.Equal(2, list.RootElement[0].GetProperty("cardCount").GetInt32());

        using (var pending = await client.GetAsync($"/api/projects/demo/deploy/release-pages/{second.Version}/changelog?format=markdown"))
            Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
        await factory.Services.GetRequiredService<ReleaseChangeIndex>().WhenIdle("demo", first.CommitSha, second.CommitSha);

        using var page = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/demo/deploy/release-pages/{second.Version}"));
        Assert.Equal("ready", page.RootElement.GetProperty("changes").GetProperty("state").GetString());
        Assert.Equal("wiki", page.RootElement.GetProperty("changes").GetProperty("documents")[0].GetProperty("link").GetString());
        Assert.Equal("concepts/designated-topics/deploy.md",
            page.RootElement.GetProperty("changes").GetProperty("documents")[0].GetProperty("linkTarget").GetString());

        using var markdown = await client.GetAsync($"/api/projects/demo/deploy/release-pages/{second.Version}/changelog?format=markdown");
        Assert.Equal(HttpStatusCode.OK, markdown.StatusCode);
        Assert.Equal("text/markdown", markdown.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith($"## [{second.Version}]", await markdown.Content.ReadAsStringAsync());

        using var changelog = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/changelog"));
        Assert.Contains("- Hand-written history.", changelog.RootElement.GetProperty("content").GetString());
        using var unknown = await client.GetAsync("/api/projects/demo/deploy/release-pages/1999.01.01.1");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    /// <summary>
    /// Two releases: the second changes a guide, renames one, adds a current
    /// state page and a skill, changes AGENTS.md, bumps a team member revision and
    /// product code, and carries one card with a plan and one without.
    /// </summary>
    private (Release First, Release Second) TwoReleasesWithDocumentChanges(DeployService deploy)
    {
        WriteRepoFile("docs/operations/setup/runbook.md", "# Runbook\n");
        WriteRepoFile("docs/operations/setup/first-steps.md", "# First steps\n\nInstall, configure and start the Studio.\n");
        WriteRepoFile("docs/demo-plan/workbench.json", """{"id":"demo-plan","title":"Demo plan"}""");
        WriteRepoFile("docs/demo-plan/index.html", "<h1>Demo plan</h1>");
        WriteRepoFile("backend/Policies/team-members/historian.team-member.json",
            """{"id":"historian","title":"Historian","revision":"2026.11.1"}""");
        WriteRepoFile("AGENTS.md", "# Agents\n");
        var first = CreateRelease(deploy, Artifact('a'), Commit("first release"));

        WriteRepoFile("docs/operations/setup/runbook.md", "# Runbook\n\nA new step.\n");
        File.Move(Path.Combine(_repo, "docs/operations/setup/first-steps.md"), Path.Combine(_repo, "docs/operations/setup/start.md"));
        WriteRepoFile("docs/concepts/designated-topics/deploy.md", "# Deploy\n");
        WriteRepoFile("backend/Policies/team-members/historian.team-member.json",
            """{"id":"historian","title":"Historian","revision":"2026.12.1"}""");
        WriteRepoFile(".agents/skills/release/SKILL.md", "# Release\n");
        WriteRepoFile("AGENTS.md", "# Agents\n\nOne more rule.\n");
        WriteRepoFile("backend/Program.cs", "// product code is not listed\n");
        var secondSha = Commit("second release");
        Card("DEMO-1", secondSha, title: "Show what shipped");
        SetDossier("DEMO-1", "docs/demo-plan/index.html");
        Card("DEMO-2", secondSha, title: "Fix the badge");
        var second = CreateRelease(deploy, Artifact('b'), secondSha);
        Assert.Equal(["DEMO-1", "DEMO-2"], second.CardKeys);
        return (first, second);
    }

    private void WriteRepoFile(string relativePath, string content)
    {
        var path = Path.Combine(_repo, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>A feature card whose primary Dossier is <paramref name="dossierPath"/>.</summary>
    private void SetDossier(string key, string dossierPath)
    {
        var path = Path.Combine(_watch, "6-completed", key.ToLowerInvariant(), "task.json");
        var task = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        task["dossier"] = new JsonObject { ["path"] = dossierPath };
        task["taskType"] = "feature";
        File.WriteAllText(path, task.ToJsonString());
    }
}
