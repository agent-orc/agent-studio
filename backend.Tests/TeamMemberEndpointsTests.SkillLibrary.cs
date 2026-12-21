using System.Net;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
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
    public async Task Skill_delivery_events_import_receipts_and_count_only_distinct_deliveries_in_visible_projects()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var other = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "beta", project.WorkspaceId, _clock);
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var folder = Path.Combine(project.StorageLocation, TaskStates.Backlog, "skill-events");
        var task = new TaskInfo { Id = "skill-events", ProjectName = project.DisplayName,
            WatchPath = project.StorageLocation, FolderPath = folder };
        var results = Path.Combine(folder, "results");
        var candidate = new RunSkillCandidate("studio/dotnet", "1.0.0", "digest", 100, RunSkillSelection.Included);
        RunSkillSelection Selection(string attempt, string reason) => new(
            new("selection", task.Id, attempt, "coding", "developer", "1", null, null, null, 1,
                [candidate with { Reason = reason }]), []);
        var selection = Selection("live-attempt", RunSkillSelection.Included);
        selection.WriteReceipt(results);
        selection.WriteReceipt(results);
        selection.WriteDeliveryEvidence(results, "delivered");
        selection.WriteDeliveryEvidence(results, "delivered");
        var failed = Selection("failed-attempt", RunSkillSelection.OmittedBudget);
        failed.WriteReceipt(results);
        failed.WriteDeliveryEvidence(results, "failed", RunSkillSelection.Overflow);
        var historical = Selection("old-attempt", "excluded-trigger");
        RunSkillSelection.WriteAtomic(Path.Combine(results, "skill-selection-000000000000000000000000-r1.json"),
            historical.Receipt);
        RunSkillSelection.WriteAtomic(Path.Combine(results, "skill-selection-000000000000000000000000-r2.json"),
            historical.Revise([candidate with { Reason = RunSkillSelection.Extension }]));
        store.ImportSkillReceipts(task);
        store.ImportSkillReceipts(task);
        store.RecordSkillEvidence(other.Id, new(Selection("other-attempt", RunSkillSelection.Included).Receipt,
            "delivered", null, _clock.GetUtcNow()));

        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invitation = security.InviteUser(new InviteUserRequest("skill.viewer", "Skill Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");

        var route = $"/api/workspaces/{project.WorkspaceId}/skills/studio/dotnet/deliveries";
        var page = await ReadOk(owner.GetAsync(route + "?pageSize=1"));
        Assert.Equal(7, page.GetProperty("total").GetInt32());
        Assert.Equal(3, page.GetProperty("delivered").GetInt32());
        Assert.Single(page.GetProperty("events").EnumerateArray());
        var visible = await ReadOk(scoped.GetAsync(route + "?mode=coding&version=1.0.0"));
        Assert.Equal(6, visible.GetProperty("total").GetInt32());
        Assert.Equal(2, visible.GetProperty("delivered").GetInt32());
        var events = visible.GetProperty("events").EnumerateArray().ToArray();
        Assert.All(events, entry => Assert.Equal(project.Id, entry.GetProperty("projectId").GetString()));
        Assert.Equal(2, events.Count(entry => entry.GetProperty("source").GetString() == "imported"));
        Assert.Equal(1, events.Count(entry => entry.GetProperty("event").GetString() == "failed"));
        var hidden = await ReadOk(scoped.GetAsync(route + "?projectId=" + other.Id));
        Assert.Empty(hidden.GetProperty("events").EnumerateArray());
        Assert.Equal(0, hidden.GetProperty("delivered").GetInt32());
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
