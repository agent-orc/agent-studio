using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4743 (Owner decision 06.12.2026): archiving is routine for the
/// operator role. An operator token or session archives a card that holds no
/// unintegrated delivery with a one-line reason; a card whose delivery is not
/// in the integration branch waits for the Owner, who confirms it on the card.
/// The guarded delivery chain is on, as in production.
/// </summary>
public sealed partial class OperatorApprovalFlowTests
{
    private const string StaleReason = "Never ran; superseded by the card summary rework.";

    [Fact]
    public async Task An_operator_token_archives_a_never_run_backlog_card_with_a_reason_and_restores_it()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var (_, secret) = store.CreateApiToken(new CreateApiTokenRequest("ops token", StudioRoles.Operator, ["alpha"]), ownerId);
        var actor = store.AuthenticateServiceAccount(secret, recordOperatorUse: false)!.ActorId;
        using var agent = BearerClient(factory, secret);

        using (var missing = await TokenMove(agent, "alpha-card", new { targetState = TaskStates.Archive }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal(OperatorArchivePolicy.ReasonRequired, await Error(missing));
        }
        using (var multiline = await TokenMove(agent, "alpha-card", new { targetState = TaskStates.Archive, reason = "Stale card\nsecond line" }))
            Assert.Equal(OperatorArchivePolicy.ReasonRequired, await Error(multiline));
        Assert.Equal(TaskStates.Backlog, CardState(factory, "alpha-card"));

        await ReadOk(TokenMove(agent, "alpha-card", new { targetState = TaskStates.Archive, reason = StaleReason }));

        Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-card"));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-card", ProjectPath("alpha"))!;
        var moved = factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath)
            .Last(evt => evt.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal((actor, TaskStates.Archive, StaleReason),
            (moved.Actor, moved.Details!["to"], moved.Details["reason"]));
        var log = await factory.Services.GetRequiredService<OperatorCoordinationStore>().ReadAsync("alpha", 0, CancellationToken.None);
        var entry = Assert.Single(log, item => item.Kind == "did");
        Assert.Equal((actor, $"Archived alpha-card: {StaleReason}"), (entry.Actor, entry.Text));

        // Restore keeps its path: the archived card goes back to the Backlog.
        await ReadOk(TokenMove(agent, "alpha-card", new { targetState = TaskStates.Backlog }));
        Assert.Equal(TaskStates.Backlog, CardState(factory, "alpha-card"));
    }

    [Fact]
    public async Task An_operator_archive_of_unintegrated_delivery_is_refused_and_the_Owner_confirms_it_on_the_card()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory(("alpha-done", TaskStates.Completed));
        var folder = Path.Combine(ProjectPath("alpha"), TaskStates.Completed, "alpha-done");
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "alpha-done", title = "alpha-done", state = TaskStates.Completed, order = 9, agent = "codex", kind = "task",
            requiresIntegration = true,
            commits = new[] { new { sha = new string('a', 40), message = "Delivery" } },
        }));
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var (_, secret) = store.CreateApiToken(new CreateApiTokenRequest("ops token", StudioRoles.Operator, ["alpha"]), ownerId);
        var actor = store.AuthenticateServiceAccount(secret, recordOperatorUse: false)!.ActorId;
        using var agent = BearerClient(factory, secret);

        using (var refused = await TokenMove(agent, "alpha-done", new { targetState = TaskStates.Archive, reason = StaleReason }))
        {
            var body = await refused.Content.ReadAsStringAsync();
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, body);
            var root = JsonDocument.Parse(body).RootElement;
            Assert.Equal(OperatorArchivePolicy.NeedsOwner, root.GetProperty("error").GetString());
            Assert.True(root.GetProperty("requested").GetBoolean());
            Assert.Contains("the Owner confirms it in the card detail", root.GetProperty("message").GetString());
        }
        Assert.Equal(TaskStates.Completed, CardState(factory, "alpha-done"));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-done", ProjectPath("alpha"))!;
        var request = Assert.IsType<TaskArchiveRequest>(OperatorArchivePolicy.OpenRequest(card));
        Assert.Equal((actor, StaleReason), (request.RequestedBy, request.Reason));
        Assert.Single(factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath),
            evt => evt.Kind == TimelineEventKinds.ArchiveRequested && evt.Actor == actor);
        var facts = new ArchiveRequestFactSource(factory.Services.GetRequiredService<TaskScannerService>())
            .Collect(_clock.GetUtcNow().UtcDateTime);
        var fact = Assert.Single(facts);
        Assert.Equal(("alpha-done", "/tasks/alpha-done"), (fact.CardKey, fact.Evidence[0].Href));

        // The Owner confirms in Studio: one archive override with the operator's reason, no terminal sign-in.
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/tasks/alpha-done/move?project=alpha", new
        {
            targetState = TaskStates.Archive, archiveOverride = true,
            reason = $"Owner confirmed the archive request of {actor}: {StaleReason}",
        }));
        Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-done"));
        Assert.Empty(new ArchiveRequestFactSource(factory.Services.GetRequiredService<TaskScannerService>())
            .Collect(_clock.GetUtcNow().UtcDateTime));
    }

    [Fact]
    public async Task An_operator_session_archives_under_its_standing_grant()
    {
        _guardedDelivery = true;
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var (agentId, sessionId, sessionToken) = StartSession(factory, new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject("alpha")));
        using var agent = BearerClient(factory, sessionToken);
        Task<HttpResponseMessage> Archive() => Move(agent, "alpha-card", new { targetState = TaskStates.Archive, reason = StaleReason });

        await AssertRefused(Archive(), OperatorPolicyReasons.GrantRequired);
        var login = store.Login("first.owner", Password, "archive grant", CurrentCode());
        var human = store.AuthenticateSession(login.SessionToken)!;
        store.VerifyStepUp(human, CurrentCode());
        store.CreateStandingGrant(new CreateStandingGrantRequest(agentId, [OperatorOperationIds.CardArchive],
            new StandingGrantScope(OperatorScopeKinds.Project, "alpha"), 30, null, null, "Routine archive"), human);

        await ReadOk(Archive());
        Assert.Equal(TaskStates.Archive, CardState(factory, "alpha-card"));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("alpha-card", ProjectPath("alpha"))!;
        var moved = factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath)
            .Last(evt => evt.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal(($"operator-agent:{agentId}/session:{sessionId}", StaleReason), (moved.Actor, moved.Details!["reason"]));
    }

    /// <summary>An API token writes a card under its attention lease and the revision it returned.</summary>
    private static async Task<HttpResponseMessage> TokenMove(HttpClient client, string card, object body)
    {
        var attention = await ReadOk(client.PostAsync($"/api/tasks/{card}/attention?project=alpha", null));
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tasks/{card}/move?project=alpha") { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", attention.GetProperty("revision").GetString());
        return await client.SendAsync(request);
    }
}
