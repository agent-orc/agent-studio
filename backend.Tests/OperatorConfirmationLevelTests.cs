using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4747 (Owner decision 06.12.2026) on the real networked host: an
/// operator API token or an operator session runs every catalogued operation
/// its role allows; the Owner's confirmation level decides whether it runs at
/// once (<c>free</c>), waits for a click (<c>click</c>), or waits for a
/// confirmation with a second factor (<c>second-factor</c>). Changing a level
/// is itself second-factor, access administration stays with the Owner, the
/// kill switch ends tokens and sessions, and audit and timeline name the actor.
/// </summary>
public sealed partial class OperatorConfirmationLevelTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "operator-levels-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private string _ownerTotpSecret = string.Empty;

    [Theory]
    [InlineData(OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardSteer, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardArchive, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardAccept, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardRoute, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardExclusive, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardImprovement, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardPromptAppend, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.StepRouteSet, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.ProviderPreferenceSet, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DistributionApply, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.RouteRequestApply, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.GateRerun, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.HostDrain, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.HostResume, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.ServiceRestart, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.StageDeploy, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.ToolUseRead, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DeployRecord, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.OperatorLogAppend, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DossierCreate, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DossierPublish, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DossierSet, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DossierMove, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.DossierDecision, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.CardAcceptOverride, OperatorConfirmationLevels.Click)]
    [InlineData(OperatorOperationIds.CardArchiveOverride, OperatorConfirmationLevels.Free)]
    [InlineData(OperatorOperationIds.ProductionPromote, OperatorConfirmationLevels.Click)]
    [InlineData(OperatorOperationIds.SecretsChange, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.KeysRotate, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.AccessChange, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.ExposureChange, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.DataDelete, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.HistoryRewrite, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.GateBypass, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.HostEnrollment, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.GrantChange, OperatorConfirmationLevels.SecondFactor)]
    [InlineData(OperatorOperationIds.CatalogueChange, OperatorConfirmationLevels.SecondFactor)]
    public void The_defaults_follow_the_owner_decision(string operation, string level)
    {
        Assert.Equal(level, OperatorConfirmationLevels.Default(operation));
        Assert.Equal(level, OperatorConfirmationLevels.Effective(operation, null));
    }

    [Fact]
    public void Every_level_gated_operation_has_an_explicit_default_and_reads_are_never_asked()
    {
        var gated = OperatorOperationCatalog.Operations.Where(operation => OperatorConfirmationLevels.Applies(operation.Id)).ToList();
        Assert.NotEmpty(gated);
        Assert.All(gated, operation => Assert.True(OperatorConfirmationLevels.HasExplicitDefault(operation.Id),
            $"'{operation.Id}' has no default level."));
        Assert.DoesNotContain(gated, operation => OperatorOperationIds.TeamMemberAll.Contains(operation.Id));
        // Changing a level, access and grants stay second-factor; a read is never asked.
        Assert.Equal(OperatorConfirmationLevels.SecondFactor,
            OperatorConfirmationLevels.Effective(OperatorOperationIds.CatalogueChange, OperatorConfirmationLevels.Free));
        Assert.Equal(OperatorConfirmationLevels.Free,
            OperatorConfirmationLevels.Effective(OperatorOperationIds.Observe, OperatorConfirmationLevels.SecondFactor));
        // A stored level below the floor never applies.
        Assert.Equal(OperatorConfirmationLevels.Click,
            OperatorConfirmationLevels.Effective(OperatorOperationIds.CardAcceptOverride, OperatorConfirmationLevels.Free));
        // An unknown stored value fails closed to the default.
        Assert.Equal(OperatorConfirmationLevels.Free, OperatorConfirmationLevels.Effective(OperatorOperationIds.CardRequeue, "maybe"));
    }

    [Fact]
    public async Task A_free_operation_runs_at_once_for_a_token_and_a_session_and_names_the_actor()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (tokenActor, tokenSecret) = OperatorToken(factory);
        var (agentId, sessionSecret) = StartSession(factory);
        var sessionActor = store.AuthenticateOperatorSession(sessionSecret, recordUse: false)!.ActorId;
        var ownerId = OwnerId(store);
        var auditStart = store.ControlPlaneAudit.HeadSequence + 1;

        // No standing grant, no terminal login: the token's role and the level free admit the requeue.
        using (var token = BearerClient(factory, tokenSecret))
            await ReadOk(Move(token, new MoveJobRequest { TargetState = TaskStates.Preparation }, apiToken: true));
        Assert.Empty(store.ListStandingGrants(agentId));
        using (var session = BearerClient(factory, sessionSecret))
            await ReadOk(Move(session, new MoveJobRequest { TargetState = TaskStates.Backlog }, apiToken: false));

        var entries = store.ControlPlaneAudit.Read(auditStart, 10_000)
            .Where(entry => entry.Operation == "POST /api/tasks/alpha-card/move").ToList();
        var byToken = Assert.Single(entries, entry => entry.Stream == ControlPlaneAuditStreams.ApiToken);
        Assert.Equal(tokenActor, byToken.Actor);
        Assert.Equal((OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.Free),
            (byToken.Details!.Value.GetProperty("operation").GetString(), byToken.Details.Value.GetProperty("level").GetString()));
        var bySession = Assert.Single(entries, entry => entry.Stream == ControlPlaneAuditStreams.OperatorAgent);
        Assert.Equal(sessionActor, bySession.Actor);
        Assert.Equal((OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.Free),
            (bySession.Details!.Value.GetProperty("operation").GetString(), bySession.Details.Value.GetProperty("level").GetString()));
        Assert.True(store.ControlPlaneAudit.VerifyChain().Ok);

        // The card timeline names the token and the session as the actors of their moves.
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-card", ProjectPath("alpha"))!;
        var events = factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath);
        var tokenEvent = Assert.Single(events, evt => evt.Actor == tokenActor && evt.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal(TimelineActors.Human(ownerId), tokenEvent.DelegatedBy);
        Assert.Contains(events, evt => evt.Actor == sessionActor && evt.Kind == TimelineEventKinds.LaneChanged);
    }

    /// <summary>AGT-5509: studio-op improvement works with an operator session, inside the projects of its role only.</summary>
    [Fact]
    public async Task An_operator_session_sets_and_removes_the_improvement_of_a_card_in_its_project_without_an_approval()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        using var client = BearerClient(factory, StartSession(factory).Secret);
        var auditStart = store.ControlPlaneAudit.HeadSequence + 1;
        var body = new { lossKey = "coding.build", targetMinutesPerCard = 20 };

        await ReadOk(client.PutAsJsonAsync("/api/tasks/alpha-card/improvement?project=alpha", body));
        var stored = scanner.FindJob("alpha-card", ProjectPath("alpha"))!.Improvement;
        Assert.Equal(("coding.build", 20d), (stored!.LossKey, stored.TargetMinutesPerCard));

        await ReadOk(client.DeleteAsync("/api/tasks/alpha-card/improvement?project=alpha"));
        Assert.Null(scanner.FindJob("alpha-card", ProjectPath("alpha"))!.Improvement);

        var entries = store.ControlPlaneAudit.Read(auditStart, 10_000)
            .Where(entry => entry.Operation.EndsWith("/api/tasks/alpha-card/improvement", StringComparison.Ordinal)).ToList();
        Assert.Equal(["PUT", "DELETE"], entries.Select(entry => entry.Operation.Split(' ')[0]));
        Assert.All(entries, entry => Assert.Equal((OperatorOperationIds.CardImprovement, OperatorConfirmationLevels.Free),
            (entry.Details!.Value.GetProperty("operation").GetString(), entry.Details.Value.GetProperty("level").GetString())));

        // The role covers alpha only: the catalogue entry adds no right in another project.
        using var put = await client.PutAsJsonAsync("/api/tasks/beta-card/improvement?project=beta", body);
        using var delete = await client.DeleteAsync("/api/tasks/beta-card/improvement?project=beta");
        foreach (var refused in new[] { put, delete })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("project-scope-denied", await Error(refused));
        }
        Assert.Null(scanner.FindJob("beta-card", ProjectPath("beta"))!.Improvement);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_click_operation_waits_for_an_owner_click_with_a_link(bool useToken)
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.Click);
        var secret = useToken ? OperatorToken(factory).Secret : StartSession(factory).Secret;
        using var client = BearerClient(factory, secret);
        var requeue = new MoveJobRequest { TargetState = TaskStates.Preparation };

        var waiting = await AssertRefused(Move(client, requeue, useToken), OperatorPolicyReasons.ApprovalRequired);
        var approvalId = waiting.GetProperty("approvalId").GetString()!;
        Assert.Equal(OperatorConfirmationLevels.Click, waiting.GetProperty("level").GetString());
        Assert.Equal(OperatorConfirmationLevels.Switch, waiting.GetProperty("levelSwitch").GetString());
        Assert.Equal($"https://studio.test/#/workspace/settings/access?approval={approvalId}", waiting.GetProperty("link").GetString());
        Assert.Contains("confirmation level click", waiting.GetProperty("message").GetString());

        // The requesting principal reads its own request while it waits.
        var own = await ReadOk(client.GetAsync($"/api/operator/approvals/{approvalId}"));
        Assert.Equal(("pending", OperatorConfirmationLevels.Click), (own.GetProperty("state").GetString(), own.GetProperty("level").GetString()));

        // A click: no step-up is needed or spent.
        var approved = await ReadOk(owner.PostAsJsonAsync($"/api/auth/iam/operator-approvals/{approvalId}/approve", new { }));
        Assert.Equal(("approved", OperatorConfirmationLevels.Click), (approved.GetProperty("state").GetString(), approved.GetProperty("level").GetString()));

        await ReadOk(Move(client, requeue, useToken, approvalId));
        Assert.Equal(TaskStates.Preparation,
            factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-card", ProjectPath("alpha"))!.State);
        var used = store.ListOperatorApprovals().Single(approval => approval.Id == approvalId);
        Assert.NotNull(used.UsedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_factor_operation_waits_for_an_owner_confirmation_with_a_step_up(bool useToken)
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.SecondFactor);
        var secret = useToken ? OperatorToken(factory).Secret : StartSession(factory).Secret;
        using var client = BearerClient(factory, secret);
        var requeue = new MoveJobRequest { TargetState = TaskStates.Preparation };

        var waiting = await AssertRefused(Move(client, requeue, useToken), OperatorPolicyReasons.ApprovalRequired);
        var approvalId = waiting.GetProperty("approvalId").GetString()!;
        Assert.Equal(OperatorConfirmationLevels.SecondFactor, waiting.GetProperty("level").GetString());

        using (var unverified = await owner.PostAsJsonAsync($"/api/auth/iam/operator-approvals/{approvalId}/approve", new { }))
            Assert.Equal("step-up-required", await Error(unverified));
        await StepUpAsync(factory, owner);
        await ReadOk(owner.PostAsJsonAsync($"/api/auth/iam/operator-approvals/{approvalId}/approve", new { }));
        await ReadOk(Move(client, requeue, useToken, approvalId));
    }

    [Fact]
    public async Task A_request_waiting_at_click_is_decided_with_a_second_factor_once_the_owner_raised_its_level()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.Click);
        using var client = BearerClient(factory, OperatorToken(factory).Secret);
        var approvalId = (await AssertRefused(Move(client, new MoveJobRequest { TargetState = TaskStates.Preparation }, apiToken: true),
            OperatorPolicyReasons.ApprovalRequired)).GetProperty("approvalId").GetString()!;
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.SecondFactor);

        using var unverified = await owner.PostAsJsonAsync($"/api/auth/iam/operator-approvals/{approvalId}/approve", new { });
        Assert.Equal("step-up-required", await Error(unverified));
    }

    [Fact]
    public async Task Changing_a_level_needs_the_owners_session_and_a_fresh_second_factor()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        var auditStart = store.ControlPlaneAudit.HeadSequence + 1;
        const string path = "/api/auth/iam/operator-confirmation-levels/" + OperatorOperationIds.CardArchive;

        using (var unverified = await owner.PutAsJsonAsync(path, new { level = OperatorConfirmationLevels.Click }))
            Assert.Equal("step-up-required", await Error(unverified));
        Assert.Equal(OperatorConfirmationLevels.Free, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));

        await StepUpAsync(factory, owner);
        var changed = await ReadOk(owner.PutAsJsonAsync(path, new { level = OperatorConfirmationLevels.Click, note = "Owner reads archives this week" }));
        Assert.Equal((OperatorConfirmationLevels.Click, OperatorConfirmationLevels.Free),
            (changed.GetProperty("level").GetString(), changed.GetProperty("defaultLevel").GetString()));
        Assert.Equal(OperatorConfirmationLevels.Click, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));
        // The step-up is single use.
        using (var again = await owner.PutAsJsonAsync(path, new { level = OperatorConfirmationLevels.Free }))
            Assert.Equal("step-up-required", await Error(again));

        await StepUpAsync(factory, owner);
        using (var fixedLevel = await owner.PutAsJsonAsync("/api/auth/iam/operator-confirmation-levels/" + OperatorOperationIds.AccessChange,
                   new { level = OperatorConfirmationLevels.Free }))
            Assert.Equal((HttpStatusCode.Conflict, "confirmation-level-fixed"), (fixedLevel.StatusCode, await Error(fixedLevel)));
        using (var belowFloor = await owner.PutAsJsonAsync("/api/auth/iam/operator-confirmation-levels/" + OperatorOperationIds.CardAcceptOverride,
                   new { level = OperatorConfirmationLevels.Free }))
            Assert.Equal((HttpStatusCode.Conflict, "confirmation-level-below-floor"), (belowFloor.StatusCode, await Error(belowFloor)));

        var listed = await owner.GetFromJsonAsync<JsonElement>("/api/auth/iam/operator-confirmation-levels");
        var archive = listed.EnumerateArray().Single(entry => entry.GetProperty("operation").GetString() == OperatorOperationIds.CardArchive);
        Assert.Equal(OperatorConfirmationLevels.Click, archive.GetProperty("level").GetString());

        var change = Assert.Single(store.ControlPlaneAudit.Read(auditStart, 10_000),
            entry => entry.Stream == ControlPlaneAuditStreams.Iam && entry.Operation == "operator-confirmation-level.change");
        Assert.Equal(TimelineActors.Human(OwnerId(store)), change.Actor);

        // A level survives a restart: it is installation data, not code.
        var reloaded = new AccessSecurityStore(factory.Services.GetRequiredService<IConfiguration>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AccessSecurityStore>.Instance, _clock);
        Assert.Equal(OperatorConfirmationLevels.Click, reloaded.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));
    }

    /// <summary>AGT-5883: the Owner chooses every level for the archive override; a stored level wins over the default.</summary>
    [Fact]
    public async Task The_owner_chooses_every_level_for_the_archive_override()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        Assert.Equal(OperatorConfirmationLevels.Free, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchiveOverride));

        foreach (var level in new[] { OperatorConfirmationLevels.Click, OperatorConfirmationLevels.SecondFactor, OperatorConfirmationLevels.Free })
        {
            await SetLevel(factory, owner, OperatorOperationIds.CardArchiveOverride, level);
            Assert.Equal(level, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchiveOverride));
        }
        var view = (await owner.GetFromJsonAsync<JsonElement>("/api/auth/iam/operator-confirmation-levels")).EnumerateArray()
            .Single(entry => entry.GetProperty("operation").GetString() == OperatorOperationIds.CardArchiveOverride);
        Assert.Equal((OperatorConfirmationLevels.Free, true), (view.GetProperty("floor").GetString(), view.GetProperty("changeable").GetBoolean()));
    }

    [Fact]
    public async Task Access_administration_and_the_levels_stay_with_the_owner()
    {
        using var factory = BuildFactory();
        var (_, tokenSecret) = OperatorToken(factory);
        var (_, sessionSecret) = StartSession(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ordinary = store.CreateApiToken(new CreateApiTokenRequest("reader", StudioRoles.Viewer, ["alpha"]), OwnerId(store));
        using (var viewer = BearerClient(factory, ordinary.Secret))
            await AssertRefused(viewer.DeleteAsync("/api/auth/iam/bindings/rb_owner"), "token-route-denied");
        foreach (var secret in new[] { tokenSecret, sessionSecret })
        {
            using var client = BearerClient(factory, secret);
            await AssertRefused(client.PutAsJsonAsync("/api/auth/iam/operator-confirmation-levels/" + OperatorOperationIds.DataDelete,
                new { level = OperatorConfirmationLevels.Free }), "token-route-denied");
            await AssertRefused(client.GetAsync("/api/auth/iam/operator-confirmation-levels"), "token-route-denied");
            await AssertRefused(client.DeleteAsync("/api/auth/iam/bindings/rb_owner"), "token-route-denied");
            await AssertRefused(client.PostAsJsonAsync("/api/auth/api-tokens",
                new { name = "second", role = StudioRoles.Operator, projects = new[] { "alpha" } }), "token-route-denied");
            await AssertRefused(client.PostAsJsonAsync("/api/auth/iam/operator-approvals/apr_x/approve", new { }), "token-route-denied");

            // The principal reads its own roles and the levels without access administration.
            var access = await ReadOk(client.GetAsync(OperatorConfirmationLevelEndpoints.AccessPath));
            Assert.Contains(access.GetProperty("levels").EnumerateArray(), entry =>
                entry.GetProperty("operation").GetString() == OperatorOperationIds.CardAcceptOverride
                && entry.GetProperty("level").GetString() == OperatorConfirmationLevels.Click);
            Assert.NotEmpty(access.GetProperty("roles").EnumerateArray());
        }
    }

    [Fact]
    public async Task The_kill_switch_revokes_every_operator_token_and_session_and_keeps_other_tokens()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (_, operatorSecret) = OperatorToken(factory);
        var viewer = store.CreateApiToken(new CreateApiTokenRequest("read only", StudioRoles.Viewer, ["alpha"]), OwnerId(store));
        var (_, sessionSecret) = StartSession(factory);

        var ended = store.EndOperatorAccess(null, OperatorKillActor.Owner(OwnerId(store)));
        Assert.Single(ended.ApiTokenIds);

        foreach (var secret in new[] { operatorSecret, sessionSecret })
        {
            using var client = BearerClient(factory, secret);
            using var response = await client.GetAsync("/api/tasks/alpha-card");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using (var reader = BearerClient(factory, viewer.Secret))
            await ReadOk(reader.GetAsync("/api/tasks/alpha-card"));
        Assert.NotNull(store.ListApiTokens().Single(token => token.Name == "ops token").RevokedAt);
    }

    [Fact]
    public async Task An_out_of_band_kill_refuses_operator_tokens_until_it_is_applied()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (_, secret) = OperatorToken(factory);
        File.WriteAllText(store.OperatorKillRequestPath, "{}");
        try
        {
            using var client = BearerClient(factory, secret);
            using var response = await client.GetAsync("/api/tasks/alpha-card");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var applied = store.EnforceOperatorKill(_clock.GetUtcNow().UtcDateTime);
            Assert.Single(applied.ApiTokenIds);
        }
        finally { File.Delete(store.OperatorKillRequestPath); }
        using var after = BearerClient(factory, secret);
        using var refused = await after.GetAsync("/api/tasks/alpha-card");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    /// <summary>
    /// A card move as studio-op sends it: an API token first takes the card's
    /// attention lease and sends the revision it returned; a repeat names the
    /// Owner's approval. The approval binds method, path, query and body.
    /// </summary>
    private static async Task<HttpResponseMessage> Move(HttpClient client, MoveJobRequest body, bool apiToken, string? approvalId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/tasks/alpha-card/move?project=alpha") { Content = JsonContent.Create(body) };
        if (apiToken)
        {
            var attention = await ReadOk(client.PostAsync("/api/tasks/alpha-card/attention?project=alpha", null));
            request.Headers.TryAddWithoutValidation("If-Match", attention.GetProperty("revision").GetString());
        }
        if (approvalId is not null) request.Headers.Add(OperatorApprovalHeaders.Approval, approvalId);
        return await client.SendAsync(request);
    }

    private async Task SetLevel(WebApplicationFactory<Program> factory, HttpClient owner, string operation, string level)
    {
        await StepUpAsync(factory, owner);
        await ReadOk(owner.PutAsJsonAsync("/api/auth/iam/operator-confirmation-levels/" + operation, new { level }));
    }

    private static string OwnerId(AccessSecurityStore store) => store.ListUsers().Single(user => user.Username == "first.owner").Id;

    /// <summary>An operator API token for project alpha, as the Owner creates it in Settings &gt; Access.</summary>
    private static (string Actor, string Secret) OperatorToken(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var created = store.CreateApiToken(new CreateApiTokenRequest("ops token", StudioRoles.Operator, ["alpha"]), OwnerId(store));
        return (store.AuthenticateServiceAccount(created.Secret, recordOperatorUse: false)!.ActorId, created.Secret);
    }

    private static (string AgentId, string Secret) StartSession(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = OwnerId(store);
        var agent = store.CreateOperatorAgent(new CreateOperatorAgentRequest("ops console", null,
            [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject("alpha"))]), ownerId);
        return (agent.Id, store.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), ownerId).Secret);
    }

    private static async Task<JsonElement> AssertRefused(Task<HttpResponseMessage> request, string reason)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{(int)response.StatusCode} {body}");
        var root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal(reason, root.GetProperty("error").GetString());
        return root;
    }

    private static async Task<JsonElement> ReadOk(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string?> Error(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

    private async Task StepUpAsync(WebApplicationFactory<Program> factory, HttpClient owner)
        => await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));

    private string CurrentCode()
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        return SecondFactorCodes.CurrentTotp(_ownerTotpSecret, _clock.GetUtcNow().UtcDateTime);
    }

    private async Task<HttpClient> OwnerClientAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateStepUpClient();
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            username = "first.owner", password = Password, secondFactorCode = CurrentCode(),
        });
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", (await response.Content.ReadFromJsonAsync<AuthStatusResponse>())!.CsrfToken!);
        return client;
    }

    private WebApplicationFactory<Program> BuildFactory()
    {
        foreach (var project in new[] { "alpha", "beta" })
        {
            foreach (var state in TaskStates.All)
                Directory.CreateDirectory(Path.Combine(ProjectPath(project), state));
            var card = Path.Combine(ProjectPath(project), TaskStates.Backlog, project + "-card");
            Directory.CreateDirectory(card);
            File.WriteAllText(Path.Combine(card, "task.json"), JsonSerializer.Serialize(new
            {
                id = project + "-card", title = project + " card", state = TaskStates.Backlog, order = 1, agent = "codex", kind = "task",
            }));
            File.WriteAllText(Path.Combine(card, "prompt.md"), "Fixture card.");
        }
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider, _clock));
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = "networked",
                ["AllowedHosts"] = "studio.test",
                ["DeliveryChain:Guarded"] = "false",
                ["Secrets:KeyFile"] = Path.Combine(_workspace + "-keys", "secrets.kek"),
                ["Secrets:KeyEnvironmentVariable"] = "AGENT_STUDIO_TEST_UNSET_KEK_" + Guid.NewGuid().ToString("N"),
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = ProjectPath("alpha"),
                ["WatchPaths:0:RootPath"] = ProjectPath("alpha"),
                ["WatchPaths:1:Name"] = "beta",
                ["WatchPaths:1:Path"] = ProjectPath("beta"),
                ["WatchPaths:1:RootPath"] = ProjectPath("beta"),
            }));
        });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = store.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var owner = store.AuthenticateSession(bootstrap.SessionToken)!;
        _ownerTotpSecret = store.BeginTotpEnrollment(owner);
        store.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(_ownerTotpSecret,
            factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime));
        return factory;
    }

    private string ProjectPath(string project) => Path.Combine(_workspace, "projects", project);

    private static HttpClient BearerClient(WebApplicationFactory<Program> factory, string token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public void Dispose()
    {
        DeleteTemporaryDirectory(_workspace);
        DeleteTemporaryDirectory(_workspace + "-keys");
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        for (var attempt = 0; attempt < 10 && Directory.Exists(path); attempt++)
        {
            try { Directory.Delete(path, true); }
            catch (IOException) when (attempt < 9) { Thread.Sleep(100); }
        }
    }
}
