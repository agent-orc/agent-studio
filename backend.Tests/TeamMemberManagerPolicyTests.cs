using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Shared;
using AgentStudio.Operator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TeamMemberManagerPolicyTests
{
    private static readonly DateTime Now = new(2026, 11, 13, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Manager_bounds_refuse_with_stable_codes()
    {
        Assert.Equal("manager-role-forbidden", Refused(() =>
            TeamMemberManagerPolicy.RequireRole("budget-steward", "card.requeue")));
        var card = new TaskInfo { State = TaskStates.Backlog,
            CreationSource = "persona-proposal:pit_one", Tags = [] };
        Assert.Equal("daily-move-limit", Refused(() =>
            TeamMemberManagerPolicy.RequireMove(card, TaskStates.Ready, null, 5)));
        Assert.Equal("manager-lane-forbidden", Refused(() =>
            TeamMemberManagerPolicy.RequireMove(card, TaskStates.Progress, null, 0)));
        Assert.Equal("proposal-origin-required", Refused(() =>
            TeamMemberManagerPolicy.RequireMove(card with { CreationSource = "human" },
                TaskStates.Ready, null, 0)));
        Assert.Equal("weekly-rebalance-limit", Refused(() =>
            TeamMemberManagerPolicy.RequireRebalance(26, 100, 100, 0, 0)));
        Assert.Equal("weekly-rebalance-limit", Refused(() =>
            TeamMemberManagerPolicy.RequireRebalance(20, 100, 100, 10, 0)));
    }

    [Fact]
    public void Promotion_refuses_fourth_and_own_draft()
    {
        var item = Item();
        Assert.Equal("daily-promotion-limit", Refused(() =>
            TeamMemberManagerPolicy.RequirePromotion(item, "chief-of-staff", 3)));
        Assert.Equal("own-draft-forbidden", Refused(() =>
            TeamMemberManagerPolicy.RequirePromotion(item with { TeamMemberId = "chief-of-staff" },
                "chief-of-staff", 0)));
    }

    [Fact]
    public void Grounds_serialize_only_typed_item_fields()
    {
        var catalogue = new TeamMemberCatalogue().Find("chief-of-staff")!;
        var descriptor = catalogue.Descriptor;
        var activation = new TeamMemberActivationV1("chief-of-staff", TeamMemberSources.Catalogue,
            TeamMemberStates.Active, 1, descriptor.Revision, catalogue.Digest, descriptor,
            new TeamMemberActivationSettingsV1(null, null, null), descriptor.Attributes,
            descriptor.Budget, descriptor.Scope, descriptor.Operations, Now, "owner", Now,
            null, null, []) { RoleId = descriptor.Id };
        var receipt = new TeamMemberOccurrenceReceipt("occ", "main", activation.TeamMemberId,
            descriptor.Id, descriptor.Revision, Now, Now, TeamMemberOccurrenceStates.Admitted,
            null, [], null);
        var grounds = TeamMemberManagerPolicy.Grounds(receipt, activation, [Item()]);
        var json = JsonSerializer.Serialize(grounds);
        Assert.Single(grounds.ManagerItems);
        Assert.DoesNotContain("untrusted body", json, StringComparison.Ordinal);
        Assert.DoesNotContain("repository content", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"State\"", json, StringComparison.Ordinal);
        Assert.Contains("fingerprint", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Importance_adjustment_refuses_floor_and_large_delta()
    {
        var store = new TeamMemberItemStore((string?)null);
        var item = store.Upsert("main", "security-a", "security", "occ",
            new TeamMemberItemDraftV1(TeamMemberItemKinds.Finding, "Title", "Body", null,
                [new TeamMemberEvidenceV1("fact:one")], 1, 1, 0.5, "fingerprint"),
            90, Now);
        Assert.Equal("adjustment-out-of-bounds", Refused(() =>
            store.Adjust("main", item.Id, -16, "reason", "manager", Now)));
        Assert.Equal("importance-floor-or-ceiling", Refused(() =>
            store.Adjust("main", item.Id, -1, "reason", "manager", Now)));
        var raised = store.Adjust("main", item.Id, 10, "reason", "manager", Now);
        Assert.Equal(100, raised.Importance);
        store.RecomputeOpen("main", Now.AddDays(1));
        Assert.Equal(100, store.Find("main", item.Id)!.Importance);
        Assert.Equal(item.Importance, store.UndoManagerItem("main", item.Id, 100,
            item.Importance, false, "owner", Now).Importance);
    }

    [Fact]
    public void Owner_attention_lease_refuses_manager_acquisition()
    {
        var root = Path.Combine(Path.GetTempPath(), "team-member-manager-attention-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = root }).Build();
            var attention = new OperatorCoordinationStore(config,
                new FakeTimeProvider(new DateTimeOffset(Now)));
            Assert.NotNull(attention.Acquire("card-one", "human:owner", true));
            Assert.Null(attention.Acquire("card-one", "persona:chief/session:one", false));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static TeamMemberItemV1 Item() => new("pit_one", "scout-one", "scout",
        TeamMemberItemKinds.Proposal, "repository content", "untrusted body", null,
        [new TeamMemberEvidenceV1("case:one")], 3, 3, 0.5, 0, 27,
        "fingerprint", "draft", Now, Now, []);

    private static string Refused(Action action)
        => Assert.Throws<TeamMemberManagerRefusal>(action).Code;
}
