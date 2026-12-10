using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4748: the levels page saves several levels with one second factor, and
/// the Owner confirms several waiting requests with one second factor.
/// </summary>
public sealed partial class OperatorConfirmationLevelTests
{
    private const string LevelsPath = "/api/auth/iam/operator-confirmation-levels";
    private const string DecidePath = "/api/auth/iam/operator-approvals/decide";

    [Fact]
    public async Task Saving_several_levels_spends_one_second_factor_and_audits_each_change()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        var auditStart = store.ControlPlaneAudit.HeadSequence + 1;
        var save = new
        {
            changes = new[]
            {
                new { operation = OperatorOperationIds.CardArchive, level = OperatorConfirmationLevels.Click },
                new { operation = OperatorOperationIds.GateRerun, level = OperatorConfirmationLevels.SecondFactor },
            },
            note = "Owner reviews archives and reruns this week",
        };

        using (var unverified = await owner.PutAsJsonAsync(LevelsPath, save))
            Assert.Equal("step-up-required", await Error(unverified));
        Assert.Equal(OperatorConfirmationLevels.Free, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));

        await StepUpAsync(factory, owner);
        var saved = await ReadOk(owner.PutAsJsonAsync(LevelsPath, save));
        Assert.Equal([OperatorOperationIds.CardArchive, OperatorOperationIds.GateRerun],
            saved.EnumerateArray().Select(entry => entry.GetProperty("operation").GetString()));
        Assert.Equal(OperatorConfirmationLevels.Click, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));
        Assert.Equal(OperatorConfirmationLevels.SecondFactor, store.OperatorConfirmationLevel(OperatorOperationIds.GateRerun));
        var ownerActor = TimelineActors.Human(OwnerId(store));
        Assert.All(saved.EnumerateArray(), entry => Assert.Equal(OwnerId(store), entry.GetProperty("changedBy").GetString()));

        var changes = store.ControlPlaneAudit.Read(auditStart, 10_000)
            .Where(entry => entry.Stream == ControlPlaneAuditStreams.Iam && entry.Operation == "operator-confirmation-level.change").ToList();
        Assert.Equal(2, changes.Count);
        Assert.All(changes, entry => Assert.Equal(ownerActor, entry.Actor));

        // One save spent the one step-up.
        using var again = await owner.PutAsJsonAsync(LevelsPath,
            new { changes = new[] { new { operation = OperatorOperationIds.CardArchive, level = OperatorConfirmationLevels.Free } } });
        Assert.Equal("step-up-required", await Error(again));
    }

    [Fact]
    public async Task A_save_with_one_refused_change_changes_nothing_and_keeps_the_second_factor()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        await StepUpAsync(factory, owner);

        using (var fixedLevel = await owner.PutAsJsonAsync(LevelsPath, new
        {
            changes = new[]
            {
                new { operation = OperatorOperationIds.CardArchive, level = OperatorConfirmationLevels.Click },
                new { operation = OperatorOperationIds.AccessChange, level = OperatorConfirmationLevels.Free },
            },
        }))
            Assert.Equal((HttpStatusCode.Conflict, "confirmation-level-fixed"), (fixedLevel.StatusCode, await Error(fixedLevel)));
        using (var duplicate = await owner.PutAsJsonAsync(LevelsPath, new
        {
            changes = new[]
            {
                new { operation = OperatorOperationIds.CardArchive, level = OperatorConfirmationLevels.Click },
                new { operation = OperatorOperationIds.CardArchive, level = OperatorConfirmationLevels.Free },
            },
        }))
            Assert.Equal((HttpStatusCode.BadRequest, "duplicate-confirmation-level-change"), (duplicate.StatusCode, await Error(duplicate)));
        using (var unknown = await owner.PutAsJsonAsync(LevelsPath,
                   new { changes = new[] { new { operation = "card.teleport", level = OperatorConfirmationLevels.Click } } }))
            Assert.Equal((HttpStatusCode.BadRequest, "operation-not-catalogued"), (unknown.StatusCode, await Error(unknown)));
        using (var empty = await owner.PutAsJsonAsync(LevelsPath, new { changes = Array.Empty<object>() }))
            Assert.Equal((HttpStatusCode.BadRequest, "invalid-confirmation-level-changes"), (empty.StatusCode, await Error(empty)));
        Assert.Equal(OperatorConfirmationLevels.Free, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));

        // The refused saves did not spend the step-up.
        await ReadOk(owner.PutAsJsonAsync(LevelsPath,
            new { changes = new[] { new { operation = OperatorOperationIds.CardArchive, level = OperatorConfirmationLevels.Click } } }));
        Assert.Equal(OperatorConfirmationLevels.Click, store.OperatorConfirmationLevel(OperatorOperationIds.CardArchive));
    }

    [Fact]
    public async Task The_owner_confirms_several_waiting_requests_with_one_second_factor()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.SecondFactor);
        var requeue = new MoveJobRequest { TargetState = TaskStates.Preparation };
        using var token = BearerClient(factory, OperatorToken(factory).Secret);
        using var session = BearerClient(factory, StartSession(factory).Secret);
        var byToken = (await AssertRefused(Move(token, requeue, apiToken: true), OperatorPolicyReasons.ApprovalRequired))
            .GetProperty("approvalId").GetString()!;
        var bySession = (await AssertRefused(Move(session, new MoveJobRequest { TargetState = TaskStates.Backlog }, apiToken: false),
            OperatorPolicyReasons.ApprovalRequired)).GetProperty("approvalId").GetString()!;
        var auditStart = store.ControlPlaneAudit.HeadSequence + 1;
        var body = new
        {
            approve = true,
            items = new[] { new { id = byToken, note = (string?)"Requeue after the outage" }, new { id = bySession, note = (string?)null },
                new { id = "apr_unknown", note = (string?)null } },
        };

        // Without a fresh second factor nothing is decided.
        using (var unverified = await owner.PostAsJsonAsync(DecidePath, body))
            Assert.Equal("step-up-required", await Error(unverified));
        Assert.All(store.ListOperatorApprovals(), approval => Assert.Null(approval.DecidedAt));

        await StepUpAsync(factory, owner);
        var outcomes = (await ReadOk(owner.PostAsJsonAsync(DecidePath, body))).EnumerateArray().ToList();
        Assert.Equal([byToken, bySession, "apr_unknown"], outcomes.Select(outcome => outcome.GetProperty("id").GetString()));
        Assert.Equal("approved", outcomes[0].GetProperty("approval").GetProperty("state").GetString());
        Assert.Equal("Requeue after the outage", outcomes[0].GetProperty("approval").GetProperty("decisionNote").GetString());
        Assert.Equal("approved", outcomes[1].GetProperty("approval").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, outcomes[2].GetProperty("approval").ValueKind);
        Assert.Equal(OperatorApprovalReasons.NotFound, outcomes[2].GetProperty("error").GetString());
        var decisions = store.ControlPlaneAudit.Read(auditStart, 10_000)
            .Where(entry => entry.Stream == ControlPlaneAuditStreams.Iam && entry.Operation == "operator-approval.approve").ToList();
        Assert.Equal(2, decisions.Count);

        // A request decided before is answered with its refusal; the one step-up was spent.
        var repeat = (await ReadOk(owner.PostAsJsonAsync(DecidePath, new { approve = false, items = new[] { new { id = byToken } } })))
            .EnumerateArray().Single();
        Assert.Equal("approval-decided", repeat.GetProperty("error").GetString());
        Assert.NotNull(store.ListOperatorApprovals().Single(approval => approval.Id == byToken).Approved);

        // Each approved request runs once with its approval.
        await ReadOk(Move(token, requeue, apiToken: true, byToken));
    }

    [Fact]
    public async Task Click_requests_are_confirmed_together_without_a_second_factor()
    {
        using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        using var owner = await OwnerClientAsync(factory);
        await SetLevel(factory, owner, OperatorOperationIds.CardRequeue, OperatorConfirmationLevels.Click);
        using var token = BearerClient(factory, OperatorToken(factory).Secret);
        using var session = BearerClient(factory, StartSession(factory).Secret);
        var first = (await AssertRefused(Move(token, new MoveJobRequest { TargetState = TaskStates.Preparation }, apiToken: true),
            OperatorPolicyReasons.ApprovalRequired)).GetProperty("approvalId").GetString()!;
        var second = (await AssertRefused(Move(session, new MoveJobRequest { TargetState = TaskStates.Backlog }, apiToken: false),
            OperatorPolicyReasons.ApprovalRequired)).GetProperty("approvalId").GetString()!;

        var outcomes = (await ReadOk(owner.PostAsJsonAsync(DecidePath,
            new { approve = false, items = new[] { new { id = first }, new { id = second } } }))).EnumerateArray().ToList();
        Assert.All(outcomes, outcome => Assert.Equal("rejected", outcome.GetProperty("approval").GetProperty("state").GetString()));
        Assert.All(store.ListOperatorApprovals(), approval => Assert.False(approval.Approved));

        using (var missingDecision = await owner.PostAsJsonAsync(DecidePath, new { items = new[] { new { id = first } } }))
            Assert.Equal((HttpStatusCode.BadRequest, "invalid-approval-decisions"), (missingDecision.StatusCode, await Error(missingDecision)));
        using (var duplicate = await owner.PostAsJsonAsync(DecidePath, new { approve = true, items = new[] { new { id = first }, new { id = first } } }))
            Assert.Equal((HttpStatusCode.BadRequest, "duplicate-approval-decision"), (duplicate.StatusCode, await Error(duplicate)));
    }

    [Fact]
    public async Task Bulk_levels_and_bulk_decisions_stay_with_the_owners_session()
    {
        using var factory = BuildFactory();
        var (_, tokenSecret) = OperatorToken(factory);
        var (_, sessionSecret) = StartSession(factory);
        foreach (var secret in new[] { tokenSecret, sessionSecret })
        {
            using var client = BearerClient(factory, secret);
            await AssertRefused(client.PutAsJsonAsync(LevelsPath,
                new { changes = new[] { new { operation = OperatorOperationIds.DataDelete, level = OperatorConfirmationLevels.Free } } }),
                "token-route-denied");
            await AssertRefused(client.PostAsJsonAsync(DecidePath, new { approve = true, items = new[] { new { id = "apr_x" } } }),
                "token-route-denied");
        }
    }
}
