using System.Net;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Tasks;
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

        Assert.Equal(["studio/angular", "studio/design", "studio/dotnet", "studio/operator", "studio/task-api"], skills.Select(skill => skill.Id));
        Assert.All(skills, skill => Assert.Null(skill.Error));
        Assert.All(skills.Where(skill => skill.Id is "studio/operator" or "studio/task-api"), skill =>
            Assert.Equal("1.0.0", skill.Version));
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
    public void An_invalid_or_missing_sidecar_is_an_error_row_with_the_validator_message()
    {
        var invalid = JsonSerializer.Serialize(new
        {
            schemaVersion = 2, id = "studio/broken", version = "1.0.0", kind = "area-best-practice",
            ownerRoleId = "quality-lead", roles = new[] { "developer" },
            triggers = new { anyOf = new[] { new { paths = new[] { "backend/**" } } }, modes = new[] { "coding" } },
            deliveryFiles = Array.Empty<string>(),
        });

        var entries = SkillLibrary.Entries([
            new("broken", invalid), new("unparsable", "{\"id\": "), new("empty", null),
            new("studio-dotnet", AgentStudio.Runner.RunSkillSelector.ReadResource("studio-dotnet.skill.json")),
        ]);

        Assert.Null(entries[0].Error);
        Assert.Equal(["studio-dotnet", "broken", "empty", "unparsable"], entries.Select(entry => entry.Package));
        var broken = entries.Single(entry => entry.Package == "broken");
        Assert.Equal("schemaVersion must be 1.", broken.Error);
        Assert.Null(broken.Id);
        Assert.Empty(broken.Roles);
        Assert.Equal("skill.json is missing.", entries.Single(entry => entry.Package == "empty").Error);
        Assert.False(string.IsNullOrWhiteSpace(entries.Single(entry => entry.Package == "unparsable").Error));
    }
}
