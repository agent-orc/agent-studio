using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5258: a project pin delivers the retained skill text, independent of the package text of the build.</summary>
public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    private const string PinnedSkill = "studio/dotnet";

    [Fact]
    public async Task Pinned_project_receives_the_retained_text_after_the_package_text_changes()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var pinned = RegisterAlpha(factory);
        var unpinned = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "beta", pinned.WorkspaceId, _clock);
        var pins = factory.Services.GetRequiredService<ProjectSkillPinService>();
        var packageText = "# .NET 1.0.0 before the pin\n";
        var selector = new RunSkillSelector(null, pins, () => RunSkillSelector.InstalledPackages()
            .Select(package => package.Sidecar?.Id == PinnedSkill ? package with { Bundle = packageText } : package).ToArray());

        // A card admitted before the pin keeps its frozen selection.
        var frozen = Card(pinned, "frozen-card");
        RunSkillSelector.Bind(frozen, selector.Prepare(frozen, Brief), "frozen-1");

        const string retained = "# .NET 1.0.0 retained text\n";
        factory.Services.GetRequiredService<StudioDecisionStore>().KeepVersion(StudioVersionKinds.Skill, PinnedSkill,
            "sha256:" + Sha(retained), _clock.GetUtcNow().UtcDateTime, retained);
        var route = $"/api/projects/{pinned.Id}/skill-pins/{PinnedSkill}";
        var stored = await ReadOk(owner.PutAsJsonAsync(route, new { version = "1.0.0", digest = Sha(retained) }));
        Assert.Equal((pinned.Id, PinnedSkill, "1.0.0", Sha(retained)), (stored.GetProperty("projectId").GetString(),
            stored.GetProperty("skillId").GetString(), stored.GetProperty("version").GetString(),
            stored.GetProperty("digest").GetString()));
        await ReadOk(owner.PutAsJsonAsync(
            $"/api/workspaces/{pinned.WorkspaceId}/skills/{PinnedSkill}/versions/1.0.0/status",
            new { status = "paused", reason = "Pause outside the pinned project." }));
        var live = new RunSkillSelector(null, pins, workspaceSkills: factory.Services.GetRequiredService<WorkspaceSkillStore>());
        Assert.Equal(Sha(retained), Receipt(Card(pinned, "paused-pin"), live, "paused-pin").ContentDigest);
        Assert.Equal("paused", Receipt(Card(unpinned, "paused-unpinned"), live, "paused-unpinned").Reason);

        Assert.False(string.IsNullOrEmpty(stored.GetProperty("setBy").GetString()));
        Assert.Equal(Sha(retained), (await ReadOk(owner.GetAsync(route))).GetProperty("digest").GetString());

        packageText = "# .NET 1.0.0 changed package text\n";
        var pinnedRun = Receipt(Card(pinned, "pinned-card"), selector, "pinned-1");
        var unpinnedRun = Receipt(Card(unpinned, "unpinned-card"), selector, "unpinned-1");
        Assert.Equal((Sha(retained), "1.0.0", RunSkillSelection.Included), (pinnedRun.ContentDigest, pinnedRun.Version, pinnedRun.Reason));
        Assert.Equal(Sha(packageText), unpinnedRun.ContentDigest);
        var delivered = selector.Prepare(Card(pinned, "prompt-card"), Brief);
        Assert.Contains(retained, delivered.PromptText);
        Assert.DoesNotContain(packageText, delivered.PromptText);
        Assert.Equal(Sha("# .NET 1.0.0 before the pin\n"), Receipt(frozen, selector, "frozen-2").ContentDigest);

        var detail = JsonSerializer.Deserialize<SkillLibraryDetail>((await ReadOk(owner.GetAsync(
            $"/api/workspaces/{pinned.WorkspaceId}/skills/{PinnedSkill}"))).GetRawText(), SkillJson)!;
        var shown = Assert.Single(detail.Pins);
        Assert.Equal((pinned.Id, "alpha", "1.0.0", Sha(retained)), (shown.ProjectId, shown.ProjectName, shown.Version, shown.Digest));

        using (var removed = await owner.DeleteAsync(route))
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using (var again = await owner.DeleteAsync(route))
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        using (var absent = await owner.GetAsync(route))
            Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(Sha(packageText), Receipt(Card(pinned, "after-delete"), selector, "after-delete-1").ContentDigest);
    }

    [Fact]
    public async Task Skill_pin_refuses_unknown_digests_out_of_range_versions_and_callers_without_project_write()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        const string retained = "# .NET retained text\n";
        factory.Services.GetRequiredService<StudioDecisionStore>().KeepVersion(StudioVersionKinds.Skill, PinnedSkill,
            "sha256:" + Sha(retained), _clock.GetUtcNow().UtcDateTime, retained);
        var route = $"/api/projects/{project.Id}/skill-pins/{PinnedSkill}";

        async Task Refused(object body, string error)
        {
            using var response = await owner.PutAsJsonAsync(route, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(error, (await Body(response)).GetProperty("error").GetString());
        }
        await Refused(new { version = "1.0.0", digest = new string('b', 64) }, "unknown-skill-digest");
        await Refused(new { version = "1.0.0", digest = "not-a-digest" }, "unknown-skill-digest");
        await Refused(new { version = "2.0.0", digest = Sha(retained) }, "version-out-of-range");
        await Refused(new { version = "1.0.0-beta", digest = Sha(retained) }, "version-out-of-range");
        // The text is kept for studio/dotnet only, so the same digest names nothing for another skill.
        using (var other = await owner.PutAsJsonAsync($"/api/projects/{project.Id}/skill-pins/studio/angular",
                   new { version = "1.0.0", digest = Sha(retained) }))
            Assert.Equal("unknown-skill-digest", (await Body(other)).GetProperty("error").GetString());
        using (var unknown = await owner.GetAsync(route))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invitation = security.InviteUser(new InviteUserRequest("pin.viewer", "Pin Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        scoped.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        scoped.DefaultRequestHeaders.Add("X-CSRF-Token", viewer.CsrfToken);
        using (var refused = await scoped.PutAsJsonAsync(route, new { version = "1.0.0", digest = Sha(retained) }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var refusedDelete = await scoped.DeleteAsync(route))
            Assert.Equal(HttpStatusCode.Forbidden, refusedDelete.StatusCode);
        using var status = await scoped.PutAsJsonAsync(
            $"/api/workspaces/{project.WorkspaceId}/skills/{PinnedSkill}/versions/1.0.0/status",
            new { status = "paused", reason = "Read access alone cannot pause a skill." });
        Assert.Equal(HttpStatusCode.Forbidden, status.StatusCode);
        Assert.Null(factory.Services.GetRequiredService<ProjectSkillPinService>().Find(project.Id, PinnedSkill));
        using (var read = await scoped.GetAsync(route))
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
    }

    private const string Brief = "Change backend/Features/Tasks/Y.cs.";

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private TaskInfo Card(ProjectRecord project, string id) => new()
    {
        Id = id, Key = id, TaskKey = project.DisplayName + "::" + id, Mode = "coding", ProjectName = project.DisplayName,
        WatchPath = project.StorageLocation, FolderPath = Path.Combine(project.StorageLocation, TaskStates.Ready, id),
    };

    /// <summary>The next run's receipt entry of the pinned skill, read from the written receipt file.</summary>
    private static RunSkillCandidate Receipt(TaskInfo card, RunSkillSelector selector, string attempt)
    {
        var bound = RunSkillSelector.Bind(card, selector.Prepare(card, Brief), attempt);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(attempt)))[..24];
        var receipt = JsonSerializer.Deserialize<RunSkillReceipt>(File.ReadAllText(
            Path.Combine(card.FolderPath, "results", $"skill-selection-{hash}-r1.json")), SkillJson)!;
        Assert.Equal(bound.Receipt.SelectionId, receipt.SelectionId);
        return receipt.Candidates.Single(candidate => candidate.SkillId == PinnedSkill);
    }
}
