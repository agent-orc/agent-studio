using System.Net;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Tasks;
using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5076: the Skill library lists the installed skill packages and the cards whose runs used them.</summary>
public sealed partial class TeamMemberEndpointsTests
{
    private static readonly JsonSerializerOptions SkillJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Skill_library_lists_every_installed_skill_package_with_its_sidecar_fields()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = RegisterAlpha(factory).WorkspaceId;

        var skills = JsonSerializer.Deserialize<SkillLibraryEntry[]>(
            (await ReadOk(owner.GetAsync($"/api/workspaces/{workspace}/skills"))).GetRawText(), SkillJson)!;

        Assert.Equal(["design/editorial", "design/playful", "studio/angular", "studio/design", "studio/dotnet"], skills.Select(skill => skill.Id));
        Assert.All(skills, skill => Assert.Null(skill.Error));
        var dotnet = skills.Single(skill => skill.Id == "studio/dotnet");
        Assert.Equal(("studio-dotnet", "area-best-practice", "1.0.0", "quality-lead"),
            (dotnet.Package, dotnet.Kind, dotnet.Version, dotnet.OwnerRoleId));
        Assert.Equal(["developer"], dotnet.Roles);
        Assert.Equal(["coding"], dotnet.Modes);
        Assert.Contains("backend/**", dotnet.Paths);
        Assert.Equal(["coding", "concept"], skills.Single(skill => skill.Id == "studio/design").Modes);

        using var unknown = await owner.GetAsync("/api/workspaces/no-such-workspace/skills");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Skill_detail_lists_the_cards_whose_runs_recorded_the_skill_newest_first()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var (id, title) in new[] { ("skill-older", "Older card"), ("skill-newer", "Newer card") })
        {
            var folder = Path.Combine(project.StorageLocation, TaskStates.Backlog, id);
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id, title, state = TaskStates.Backlog, createdAt = now.AddDays(-5),
            }));
        }
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        StudioDecisionVersion Skill(string id, string number) =>
            new(StudioVersionKinds.Skill, id, "sha256:" + new string('a', 64)) { Number = number };
        store.StartRun(StudioRunIds.Coding(project.Id, "skill-older", "run-1"), [Skill("studio/dotnet", "1.0.0")], now.AddDays(-3));
        store.StartRun(StudioRunIds.Coding(project.Id, "skill-older", "run-2"), [Skill("studio/dotnet", "1.0.0")], now.AddDays(-2));
        store.StartRun(StudioRunIds.Coding(project.Id, "skill-newer", "run-1"), [Skill("studio/dotnet", "1.0.0")], now.AddDays(-1));
        store.StartRun(StudioRunIds.Coding(project.Id, "angular-card", "run-1"), [Skill("studio/angular", "1.0.0")], now);
        store.StartRun(StudioRunIds.Coding("other-project", "foreign-card", "run-1"), [Skill("studio/dotnet", "1.0.0")], now);
        var route = $"/api/workspaces/{project.WorkspaceId}/skills/";

        var used = JsonSerializer.Deserialize<SkillLibraryDetail>(
            (await ReadOk(owner.GetAsync(route + "studio/dotnet"))).GetRawText(), SkillJson)!;
        Assert.Equal("studio/dotnet", used.Skill.Id);
        Assert.Equal(["skill-newer", "skill-older"], used.Usage.Select(card => card.CardKey));
        var older = used.Usage[1];
        Assert.Equal((project.Id, "Older card", TaskStates.Backlog, 2, now.AddDays(-2)),
            (older.ProjectId, older.Title, older.State, older.Runs, older.LastUsedUtc));
        Assert.Equal(["1.0.0"], older.Versions);

        var unused = JsonSerializer.Deserialize<SkillLibraryDetail>(
            (await ReadOk(owner.GetAsync(route + "studio/design"))).GetRawText(), SkillJson)!;
        Assert.Equal("studio/design", unused.Skill.Id);
        Assert.Empty(unused.Usage);

        using var unknown = await owner.GetAsync(route + "studio/unknown");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public void Catalogue_discovers_fixture_packages_and_rejects_duplicate_ids()
    {
        var catalogue = SkillCatalogue.Load(typeof(TeamMemberEndpointsTests).Assembly);
        var entries = SkillLibrary.Entries(catalogue);

        var added = Assert.Single(catalogue, package => package.Package == "new-package");
        Assert.Equal("# Fixture skill\n\n\n## references/guide.md\n\nFixture reference.\n", added.Bundle);
        Assert.Equal("fixture/new", entries[0].Id);
        Assert.Null(entries[0].Error);
        Assert.DoesNotContain(entries, entry => entry.Package == "no-sidecar");

        var duplicates = entries.Where(entry => entry.Package.StartsWith("duplicate-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, duplicates.Length);
        Assert.All(duplicates, entry =>
        {
            Assert.Equal("duplicate-skill-id", entry.Error);
            Assert.Null(entry.Id);
        });
        var selection = RunSkillSelector.Select("T-1", "coding", null, ["backend/X.cs", "frontend/X.scss"], catalogue);
        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal("studio/design", candidate.SkillId);
        Assert.Equal("included", candidate.Reason);
        Assert.Equal("studio/design", Assert.Single(selection.Packages).SkillId);

        var broken = entries.Single(entry => entry.Package == "broken");
        Assert.Equal("schemaVersion must be 1.", broken.Error);
        Assert.Null(broken.Id);
        Assert.Empty(broken.Roles);
        Assert.False(string.IsNullOrWhiteSpace(entries.Single(entry => entry.Package == "unparsable").Error));
        Assert.Equal("Delivery file is missing: references/guide.md",
            entries.Single(entry => entry.Package == "missing-file").Error);
    }
}
