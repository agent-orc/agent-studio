using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5883 (Owner decision 02.01.2027): an operator principal archives a card
/// from any lane with a written reason, unintegrated delivery included, while
/// the Owner keeps <c>card.archive-override</c> at level <c>free</c>. Every
/// test uses the real move route with the guarded delivery chain.
/// </summary>
public sealed partial class OperatorApprovalFlowTests
{
    private static readonly (string Name, string State)[] DeliveredCards =
    [
        ("pending-escalated", TaskStates.Escalated), ("pending-backlog", TaskStates.Backlog),
        ("pending-completed", TaskStates.Completed),
    ];

    [Theory]
    [InlineData("token")]
    [InlineData("admin-account")]
    [InlineData("operator-account")]
    [InlineData("team-member")]
    [InlineData("session")]
    public async Task At_level_free_an_operator_principal_archives_from_every_lane_with_a_reason(string kind)
    {
        using var factory = DeliveryFactory(("never-escalated", TaskStates.Escalated));
        var (client, actor) = await ArchivePrincipalAsync(factory, kind);
        using var _ = client;

        foreach (var (card, lane) in DeliveredCards.Prepend(("never-escalated", TaskStates.Escalated)))
        {
            using (var missing = await ArchiveMove(client, kind, card, new { targetState = TaskStates.Archive }))
                Assert.Equal((HttpStatusCode.BadRequest, OperatorArchivePolicy.ReasonRequired), (missing.StatusCode, await Error(missing)));
            Assert.Equal(lane, CardState(factory, card));

            await ReadOk(ArchiveMove(client, kind, card, new { targetState = TaskStates.Archive, reason = StaleReason }));

            Assert.Equal(TaskStates.Archive, CardState(factory, card));
            var row = Assert.Single(Timeline(factory, card), evt => evt.Kind == "archive_override");
            Assert.Equal((actor, StaleReason), (row.Actor, row.Details!["reason"]));
            Assert.False(row.Details.ContainsKey("approvedBy"));
            Assert.DoesNotContain("Owner", row.Summary);
            Assert.Contains($"Integration status: {row.Details["integrationStatus"]}.", row.Summary);
            Assert.Contains("Delivery ref: ", row.Summary);
        }
        var log = await factory.Services.GetRequiredService<OperatorCoordinationStore>().ReadAsync("alpha", 0, CancellationToken.None);
        Assert.Equal(4, log.Count(entry => entry.Kind == "did" && entry.Actor == actor
            && entry.Text.Contains(StaleReason) && entry.Text.Contains("Integration status: ") && entry.Text.Contains("Delivery ref: ")));

        // A repeated archive changes nothing and writes no second record.
        await ReadOk(ArchiveMove(client, kind, "pending-completed", new { targetState = TaskStates.Archive, reason = StaleReason }));
        Assert.Single(Timeline(factory, "pending-completed"), evt => evt.Kind == "archive_override");

        // A plain move brings the card back; a team member needs a grant for it, so the Owner moves that card.
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(kind == "team-member" ? Move(owner, "pending-completed", new { targetState = TaskStates.Backlog })
            : ArchiveMove(client, kind, "pending-completed", new { targetState = TaskStates.Backlog }));
        Assert.Equal(TaskStates.Backlog, CardState(factory, "pending-completed"));
    }

    [Theory]
    [InlineData("token")]
    [InlineData("admin-account")]
    [InlineData("operator-account")]
    [InlineData("session")]
    public async Task At_level_free_an_explicit_override_flag_archives_by_the_same_rule(string kind)
    {
        using var factory = DeliveryFactory();
        var (client, _) = await ArchivePrincipalAsync(factory, kind);
        using var disposable = client;

        using (var missing = await ArchiveMove(client, kind, "pending-escalated", new { targetState = TaskStates.Archive, archiveOverride = true }))
            Assert.Equal((HttpStatusCode.BadRequest, OperatorArchivePolicy.ReasonRequired), (missing.StatusCode, await Error(missing)));
        await ReadOk(ArchiveMove(client, kind, "pending-escalated",
            new { targetState = TaskStates.Archive, archiveOverride = true, reason = StaleReason }));
        Assert.Equal(TaskStates.Archive, CardState(factory, "pending-escalated"));
    }

    [Theory]
    [InlineData("token")]
    [InlineData("admin-account")]
    public async Task At_level_click_the_request_waits_on_the_card_and_the_Owner_confirms_it(string kind)
    {
        using var factory = DeliveryFactory();
        SetArchiveLevel(factory, OperatorOperationIds.CardArchiveOverride, OperatorConfirmationLevels.Click);
        var (client, actor) = await ArchivePrincipalAsync(factory, kind);
        using var _ = client;

        using (var refused = await ArchiveMove(client, kind, "pending-completed", new { targetState = TaskStates.Archive, reason = StaleReason }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal((OperatorArchivePolicy.NeedsOwner, true, OperatorConfirmationLevels.Click), (body.GetProperty("error").GetString(),
                body.GetProperty("requested").GetBoolean(), body.GetProperty("level").GetString()));
        }
        Assert.Equal(TaskStates.Completed, CardState(factory, "pending-completed"));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("pending-completed", ProjectPath("alpha"))!;
        Assert.Equal(actor, OperatorArchivePolicy.OpenRequest(card)!.RequestedBy);

        using var owner = await OwnerClientAsync(factory);
        await ReadOk(Move(owner, "pending-completed", new { targetState = TaskStates.Archive, archiveOverride = true, reason = StaleReason }));
        Assert.Equal(TaskStates.Archive, CardState(factory, "pending-completed"));
    }

    [Fact]
    public async Task The_override_flag_never_passes_a_raised_archive_level()
    {
        using var factory = DeliveryFactory();
        SetArchiveLevel(factory, OperatorOperationIds.CardArchive, OperatorConfirmationLevels.Click);
        var body = new { targetState = TaskStates.Archive, archiveOverride = true, reason = StaleReason };

        var (token, _) = await ArchivePrincipalAsync(factory, "token");
        using (token)
            await AssertRefused(ArchiveMove(token, "token", "pending-completed", body), OperatorPolicyReasons.ApprovalRequired);
        var (account, _) = await ArchivePrincipalAsync(factory, "admin-account");
        using (account)
        using (var refused = await ArchiveMove(account, "admin-account", "pending-completed", body))
            Assert.Equal((HttpStatusCode.Conflict, OperatorArchivePolicy.NeedsOwner), (refused.StatusCode, await Error(refused)));
        Assert.Equal(TaskStates.Completed, CardState(factory, "pending-completed"));
    }

    [Theory]
    [InlineData(IamRoles.Developer)]
    [InlineData(IamRoles.Viewer)]
    public async Task A_service_account_without_the_admin_or_operator_role_discards_no_delivery(string role)
    {
        using var factory = DeliveryFactory();
        using var client = BearerClient(factory, ServiceAccount(factory, role).Secret);

        foreach (var (card, lane) in DeliveredCards)
        {
            using (var plain = await Move(client, card, new { targetState = TaskStates.Archive, reason = StaleReason }))
                Assert.True(plain.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden, $"{card}: {plain.StatusCode}");
            using (var flagged = await Move(client, card, new { targetState = TaskStates.Archive, archiveOverride = true, reason = StaleReason }))
                Assert.Equal(HttpStatusCode.Forbidden, flagged.StatusCode);
            Assert.Equal(lane, CardState(factory, card));
        }
    }

    [Fact]
    public async Task The_Owner_archives_unintegrated_delivery_from_escalated_and_backlog()
    {
        using var factory = DeliveryFactory();
        using var owner = await OwnerClientAsync(factory);
        foreach (var card in new[] { "pending-escalated", "pending-backlog" })
        {
            await ReadOk(Move(owner, card, new { targetState = TaskStates.Archive, archiveOverride = true, reason = StaleReason }));
            Assert.Equal(TaskStates.Archive, CardState(factory, card));
            Assert.Single(Timeline(factory, card), evt => evt.Kind == "archive_override");
        }
    }

    [Fact]
    public async Task A_card_with_a_live_run_is_still_refused_without_a_run_intent()
    {
        using var factory = DeliveryFactory();
        // The startup sweep returns unleased Progress cards to Ready, so the running card appears after startup.
        var folder = Directory.CreateDirectory(Path.Combine(ProjectPath("alpha"), TaskStates.Progress, "running-card")).FullName;
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "running-card", title = "running-card", state = TaskStates.Progress, order = 10, agent = "codex", kind = "task",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        var card = scanner.FindJob("running-card", ProjectPath("alpha"))!;
        Assert.Equal(TaskStates.Progress, card.State);
        Assert.True(factory.Services.GetRequiredService<RunLeaseService>().TryAcquire(
            new RunLeaseAcquireRequest(card.TaskKey, "runner_remote", "remote", "remote-host", 60, "stable")).Granted);
        var (client, _) = await ArchivePrincipalAsync(factory, "admin-account");
        using var disposable = client;

        using var refused = await Move(client, "running-card", new { targetState = TaskStates.Archive, reason = StaleReason });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("runIntent", await Error(refused));
        Assert.Equal(TaskStates.Progress, CardState(factory, "running-card"));
    }

    [Fact]
    public async Task An_automated_actor_without_an_admission_gets_a_plain_refusal()
    {
        using var factory = DeliveryFactory();
        var outcome = await factory.Services.GetRequiredService<TaskTransitionService>().MoveAsync("pending-completed",
            TaskStates.Archive, ProjectPath("alpha"), cause: TimelineActors.ServiceAccount("sa_runner"), reason: StaleReason,
            archiveOverride: true, archiveAdmission: new FreeArchiveAdmission(TimelineActors.ServiceAccount("sa_other")));

        Assert.Equal(MoveJobStatus.ArchiveOverrideRefused, outcome.Status);
        var result = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(TaskEndpointHelpers.MoveResult(outcome));
        Assert.Equal(403, result.StatusCode);
        Assert.Equal(TaskStates.Completed, CardState(factory, "pending-completed"));
    }

    /// <summary>A guarded host with one card per lane whose attributed commit is not integrated.</summary>
    private WebApplicationFactory<Program> DeliveryFactory(params (string Name, string State)[] extraCards)
    {
        _guardedDelivery = true;
        var factory = BuildFactory([.. DeliveredCards, .. extraCards]);
        foreach (var (name, lane) in DeliveredCards)
            File.WriteAllText(Path.Combine(ProjectPath("alpha"), lane, name, "task.json"), JsonSerializer.Serialize(new
            {
                id = name, title = name, state = lane, order = 9, agent = "codex", kind = "task", requiresIntegration = true,
                commits = new[] { new { sha = new string('a', 40), message = "Delivery" } },
            }));
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        return factory;
    }

    private async Task<(HttpClient Client, string Actor)> ArchivePrincipalAsync(WebApplicationFactory<Program> factory, string kind)
    {
        if (kind == "team-member") return await TeamMemberClientAsync(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var (secret, actor) = kind switch
        {
            "admin-account" => ServiceAccount(factory, IamRoles.Admin),
            "operator-account" => ServiceAccount(factory, IamRoles.OperatorAgent),
            "session" => Named(StartSession(factory, new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject("alpha"))).Token),
            _ => Named(store.CreateApiToken(new CreateApiTokenRequest("ops token", StudioRoles.Operator, ["alpha"]), ownerId).Secret),
        };
        return (BearerClient(factory, secret), actor);

        (string, string) Named(string bearer) => (bearer, store.AuthenticateServiceAccount(bearer, recordOperatorUse: false)!.ActorId);
    }

    private static (string Secret, string Actor) ServiceAccount(WebApplicationFactory<Program> factory, string role)
    {
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var ownerId = store.ListUsers().Single(user => user.Username == "first.owner").Id;
        var account = store.CreateServiceAccount(new CreateServiceAccountRequest("plain " + role, null,
            [new IamGrantRequest(role, IamScope.ForProject("alpha"))]), ownerId);
        return (store.CreateServiceAccountToken(account.Id, new CreateServiceAccountTokenRequest("test", null), ownerId).Secret,
            TimelineActors.ServiceAccount(account.Id));
    }

    private void SetArchiveLevel(WebApplicationFactory<Program> factory, string operation, string level)
    {
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var human = store.AuthenticateSession(store.Login("first.owner", Password, "archive level", CurrentCode()).SessionToken)!;
        human = store.ConfirmStepUp(human, StepUpActions.ConfirmationLevelChange, CurrentCode());
        store.SetOperatorConfirmationLevel(operation, new SetOperatorConfirmationLevelRequest(level, null), human);
    }

    private IReadOnlyList<TimelineEvent> Timeline(WebApplicationFactory<Program> factory, string card)
        => factory.Services.GetRequiredService<TimelineLog>().ReadAll(
            factory.Services.GetRequiredService<TaskScannerService>().FindJob(card, ProjectPath("alpha"))!.FolderPath);

    /// <summary>An API token needs the card's attention lease and revision; the other principals do not.</summary>
    private static Task<HttpResponseMessage> ArchiveMove(HttpClient client, string kind, string card, object body)
        => kind == "token" ? TokenMove(client, card, body) : Move(client, card, body);
}
