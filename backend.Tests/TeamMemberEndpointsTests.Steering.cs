using System.Net;
using System.Net.Http.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Steering_requires_a_current_owner_preview_and_live_scoped_grant()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var activations = factory.Services.GetRequiredService<TeamMemberActivationStore>();
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var path = $"/api/workspaces/{workspace}/team-members";
        const string repository = "git.example.test/team/builds";
        const string approved = ".agent-studio/project.yml";
        var configKey = $"Steering:Workspaces:{workspace}";
        await ReadOk(owner.PutAsJsonAsync($"/api/projects/{project.Id}", new { repositoryUrl = $"https://{repository}.git" }));
        config[$"{configKey}:ProjectId"] = project.Id;
        config[$"{configKey}:Repository"] = repository;
        config[$"{configKey}:AllowedPaths:0"] = approved;

        async Task<SteeringActivationPreview> Preview() =>
            (await owner.GetFromJsonAsync<SteeringActivationPreview>($"{path}/steering/activation-preview"))!;
        Assert.Null((await Preview()).Scope); // Unknown visibility fails closed.
        settings.SetRepositoryVisibility(project.DisplayName, "private");
        var sha = new string('a', 40);
        Assert.True(PublishedGateEvidenceStore.Append(project.StorageLocation, new PublishedGateEvidence(
            project.Id, "develop", sha, "pre-develop-build", "alpha-card", "Ok", "fixture", sha, _clock.GetUtcNow())));

        var now = _clock.GetUtcNow();
        var stage = new GateStageEvidence(project.Id, sha, "build", "fixture", "project", null,
            1, 1, null, null, 0, 100, 1, 1000, 1000, GateStageOutcome.Passed);
        factory.Services.GetRequiredService<GateRunLedger>().Append(new GateRunLedgerRow(
            "steering-fixture", "build", project.DisplayName, [], sha, null, now, null, null, now, now,
            "Ok", 100, 0, [new GateRunSpan("build", "build", "fixture", now, now, 100, "Ok") { Stage = stage }],
            null, 0, null, null, null));

        var preview = await Preview();
        Assert.Equal(project.Id, preview.Scope!.ProjectId);
        Assert.Equal(approved, Assert.Single(preview.Scope.AllowedPaths));
        Assert.Contains(preview.Evidence, entry => entry is { Source: "verification-receipts", RetainedCount: 1 });
        Assert.Contains(preview.Evidence, entry => entry is { Source: "gate-stage-receipts", RetainedCount: 1 });
        Assert.Contains(preview.Evidence, entry => entry is { Source: "fleet-operator-cases", Status: "missing", RetainedCount: 0 });
        Assert.Contains(preview.Evidence, entry => entry is { Source: "reliability-reports", Status: "missing" });
        Assert.Null(activations.List(workspace).TeamMembers.Single(entry => entry.Id == SteeringPolicy.Id).Activation);
        Assert.Null(security.FindTeamMemberPrincipal(workspace, SteeringPolicy.Id));

        var invitation = security.InviteUser(new InviteUserRequest("steering.viewer", "Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        using var denied = await scoped.GetAsync($"{path}/steering/activation-preview");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        Task<HttpResponseMessage> Activate(string? confirmation) => owner.PostAsJsonAsync($"{path}/steering/activate",
            new { steeringConfirmation = confirmation });
        using var unverified = await Activate(preview.Confirmation);
        Assert.Equal(HttpStatusCode.Forbidden, unverified.StatusCode);
        Assert.Equal("step-up-required", (await Body(unverified)).GetProperty("error").GetString());
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        config[$"{configKey}:AllowedPaths:1"] = ".agent-studio/build/canary.sh";
        using var stale = await Activate(preview.Confirmation);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        preview = await Preview();
        var activation = await ReadOk(Activate(preview.Confirmation));
        Assert.Equal("shadow", activation.GetProperty("state").GetString());
        Assert.Equal("build.gates", activation.GetProperty("steering").GetProperty("area").GetString());
        using var reused = await owner.PostAsJsonAsync($"{path}/security-officer/activate", new { });
        Assert.Equal(HttpStatusCode.Forbidden, reused.StatusCode);

        var principal = security.FindTeamMemberPrincipal(workspace, SteeringPolicy.Id)!;
        var card = new SteeringRequest(principal.Id, workspace, project.Id, "build.gates", SteeringPolicy.Create,
            activation.GetProperty("activationRevision").GetInt32(), preview.Confirmation!, [approved],
            ExpectedRevision: sha, CurrentRevision: sha, CardsUsed: 0, SteeringUpdatesUsed: 0,
            CardChange: SteeringCardChange.BuildData);
        var observation = card with { Operation = SteeringPolicy.Read, Paths = [], EvidenceSource = "verification-receipts" };
        Assert.True(activations.AdmitSteering(observation));
        Assert.False(activations.AdmitSteering(observation with { PrincipalId = "unissued" }));
        Assert.False(activations.AdmitSteering(observation with { EvidenceSource = "credentials" }));
        Assert.False(activations.AdmitSteering(observation with { Operation = SteeringPolicy.Publish }));
        Assert.True(activations.AdmitSteering(observation with { Operation = SteeringPolicy.Publish, Redacted = true }));
        Assert.False(activations.AdmitSteering(card)); // Shadow cannot open a card.
        Assert.Throws<SecurityOperationException>(() => security.MintTeamMemberOccurrenceSession(workspace, SteeringPolicy.Id, "occ"));

        _clock.Advance(TimeSpan.FromDays(1));
        using var currentOwner = await OwnerClientAsync(factory);
        Assert.True(activations.AdmitSteering(card, recordUse: true));
        Assert.True(activations.AdmitSteering(card with { Operation = SteeringPolicy.Steer }));
        Assert.False(activations.AdmitSteering(card with { WorkspaceId = "elsewhere" }));
        Assert.False(activations.AdmitSteering(card with { ProjectId = "PROJ-999" }));
        Assert.False(activations.AdmitSteering(card with { Area = "build.other" }));
        Assert.False(activations.AdmitSteering(card with { CardsUsed = 1 }));
        Assert.False(activations.AdmitSteering(card with { CurrentRevision = new string('b', 40) }));
        Assert.False(activations.AdmitSteering(card with { Paths = [approved, ".agent-studio/build/../project.yml"] }));
        Assert.False(activations.AdmitSteering(card with { Paths = [approved, "backend/Host/Program.cs"] }));
        Assert.False(activations.AdmitSteering(card with { Operation = OperatorOperationIds.GateBypass }));
        foreach (var forbidden in Enum.GetValues<SteeringCardChange>().Where(change => change != SteeringCardChange.BuildData))
            Assert.False(activations.AdmitSteering(card with { CardChange = forbidden }));

        settings.SetRepositoryVisibility(project.DisplayName, "public");
        Assert.False(activations.AdmitSteering(card));
        settings.SetRepositoryVisibility(project.DisplayName, "private");
        await ReadOk(currentOwner.PostAsJsonAsync($"{path}/steering/pause", new { }));
        Assert.False(activations.AdmitSteering(observation));
        await ReadOk(currentOwner.PostAsJsonAsync($"{path}/steering/resume", new { }));
        Assert.True(activations.AdmitSteering(observation));

        var grant = Assert.Single(security.ListStandingGrants(principal.Id));
        security.RevokeStandingGrant(grant.Id, new("Pilot revoked"), principal.CreatedBy!);
        Assert.False(activations.AdmitSteering(observation));
        Assert.False(activations.AdmitSteering(card));
        await ReadOk(currentOwner.PostAsJsonAsync($"{path}/steering/deactivate", new { }));
        await ReadOk(currentOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var reactivated = await ReadOk(currentOwner.PostAsJsonAsync($"{path}/steering/activate",
            new { steeringConfirmation = preview.Confirmation }));
        observation = observation with { ActivationRevision = reactivated.GetProperty("activationRevision").GetInt32() };
        Assert.True(activations.AdmitSteering(observation));
        await ReadOk(currentOwner.PostAsJsonAsync($"{path}/stop-all", new { }));
        Assert.False(activations.AdmitSteering(observation));
    }
}
