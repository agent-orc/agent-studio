using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the dates meet only the FakeTimeProvider _clock.
/// <summary>
/// AGT-5654: a live member takes over a newer role revision by itself when the revision changes
/// only knowledge, and keeps its state, settings, grants and schedule. Every other revision waits.
/// </summary>
public sealed class TeamMemberRoleTakeoverTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private const string Workspace = "main";
    private const string Warden = "operations-warden";
    private const string NewCharter = "Watch the backups first. Report gaps with evidence.";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-takeover-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly AccessSecurityStore _security;
    private readonly string _totpSecret;

    public TeamMemberRoleTakeoverTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Secrets:KeyFile"] = _root + ".kek",
            ["Security:Profile"] = "networked",
        }).Build();
        _security = new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance, _clock);
        var bootstrap = _security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var owner = _security.AuthenticateSession(bootstrap.SessionToken)!;
        _totpSecret = _security.BeginTotpEnrollment(owner);
        _security.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(_totpSecret, Now));
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private string StateFile => Path.Combine(_root, ".metadata", "team-members", Workspace + ".json");

    [Fact]
    public void A_new_charter_is_taken_over_once_with_the_owners_settings_and_the_shadow_period()
    {
        var before = Store().Activate(Workspace, Warden, new(new(Thoroughness: 2), new(TokensPerWeek: 90_000),
            new(Areas: ["operations.backups"])), SteppedUpOwner());
        var grants = Grants();
        var audit = _security.ControlPlaneAudit.HeadSequence;
        _clock.Advance(TimeSpan.FromHours(3));
        var store = Store(role => role with { Charter = NewCharter });

        var after = Assert.Single(store.TakeOverKnowledge(Workspace));

        Assert.Equal((NewCharter, "2099.1.1"), (after.Descriptor.Charter, after.DescriptorRevision));
        Assert.Equal(TeamMemberDescriptorDigest.Compute(after.Descriptor), after.DescriptorDigest);
        Assert.Equal((before.State, before.ShadowUntil, before.ActivatedAt, before.ActivationRevision + 1),
            (after.State, after.ShadowUntil, after.ActivatedAt, after.ActivationRevision));
        Assert.Equal(Json(before.Settings), Json(after.Settings));
        Assert.Equal((Json(before.Attributes), Json(before.Allowance), Json(before.Scope)),
            (Json(after.Attributes), Json(after.Allowance), Json(after.Scope)));
        Assert.Equal((2, 90_000), (after.Attributes.Thoroughness, after.Allowance.TokensPerWeek));
        Assert.Equal(before.Operations, after.Operations);
        Assert.Equal(grants, Grants());

        Assert.Equal(before.History.Count + 1, after.History.Count);
        var change = after.History[^1];
        Assert.Equal(("studio", "adopted", Now, before.State), (change.Actor, change.Action, change.At, change.State));
        Assert.Equal((before.DescriptorRevision, "2099.1.1"), (change.PreviousRevision, change.DescriptorRevision));
        Assert.Equal(["charter"], change.ChangedFields!);
        var entry = Assert.Single(_security.ControlPlaneAudit.Read(audit + 1, 100),
            row => row.Stream == ControlPlaneAuditStreams.Iam && row.Target?.StartsWith("team-member:") == true);
        Assert.Equal("team-member.adopt", entry.Operation);

        // A second start, also with a fresh store, writes nothing.
        var (saved, head) = (File.ReadAllText(StateFile), _security.ControlPlaneAudit.HeadSequence);
        Assert.Empty(store.TakeOverKnowledge(Workspace));
        Assert.Empty(Store(role => role with { Charter = NewCharter }).TakeOverKnowledge(Workspace));
        Assert.Equal((saved, head), (File.ReadAllText(StateFile), _security.ControlPlaneAudit.HeadSequence));
        var row = Entry(store);
        Assert.Null(row.AdoptableRevision);
        Assert.Null(row.NeedsOwner);
    }

    [Fact]
    public void A_revision_with_one_more_operation_changes_nothing_and_names_the_field()
    {
        var before = Store().Activate(Workspace, Warden, new(), SteppedUpOwner());
        var (saved, grants) = (File.ReadAllText(StateFile), Grants());
        var store = Store(role => role with { Charter = NewCharter, Operations = [.. role.Operations, "card.plan"] });

        Assert.Empty(store.TakeOverKnowledge(Workspace));

        Assert.Equal((saved, grants), (File.ReadAllText(StateFile), Grants()));
        var row = Entry(store);
        Assert.Equal((before.DescriptorDigest, before.Descriptor.Charter), (row.Activation!.DescriptorDigest, row.Activation.Descriptor.Charter));
        Assert.Equal(before.Operations, row.Activation.Operations);
        Assert.Equal("2099.1.1", row.AdoptableRevision);
        var field = Assert.Single(row.NeedsOwner!);
        Assert.Equal("operations", field.Field);
        Assert.Contains("card.plan", field.To!.AsArray().Select(value => (string)value!));
        Assert.Equal("operations", Assert.Single(Assert.Single(store.List(Workspace).Instances).NeedsOwner!).Field);

        // The Owner's adoption still takes the whole revision.
        var adopted = store.Adopt(Workspace, Warden, new(), SteppedUpOwner());
        Assert.Equal((NewCharter, null), (adopted.Activation!.Descriptor.Charter, adopted.NeedsOwner));
        Assert.Equal("adopt", adopted.Activation.History[^1].Action);
    }

    [Fact]
    public void An_older_catalogue_after_a_rollback_changes_nothing_and_records_why_once()
    {
        var before = Store(role => role with { Charter = NewCharter }).Activate(Workspace, Warden, new(), SteppedUpOwner());

        var held = AssertHeld(() => Store(), before);

        Assert.Equal(("catalogue-revision-older", "2099.1.1", new TeamMemberCatalogue().Find(Warden)!.Descriptor.Revision),
            (Text(held, "reason"), Text(held, "descriptorRevision"), Text(held, "catalogueRevision")));

        // The next deploy with a newer revision reaches the member as usual.
        var after = Assert.Single(Store(role => role with { Charter = "Watch the credentials first. Report gaps with evidence." }, "2099.1.2")
            .TakeOverKnowledge(Workspace));
        Assert.Equal(("2099.1.2", "2099.1.1"), (after.DescriptorRevision, after.History[^1].PreviousRevision));
    }

    [Theory]
    [InlineData("2099.1.1")]
    [InlineData("night-build")]
    public void A_catalogue_revision_without_a_known_order_changes_nothing_and_records_why_once(string running)
    {
        Store(role => role).Activate(Workspace, Warden, new(), SteppedUpOwner());
        var state = JsonNode.Parse(File.ReadAllText(StateFile))!;
        state["activations"]![0]!["descriptorRevision"] = running;
        File.WriteAllText(StateFile, state.ToJsonString());

        // The catalogue has another charter under 2099.1.1.
        var held = AssertHeld(() => Store(role => role with { Charter = NewCharter }), Entry(Store()).Activation!);

        Assert.Equal(("catalogue-revision-order-unknown", running, "2099.1.1"),
            (Text(held, "reason"), Text(held, "descriptorRevision"), Text(held, "catalogueRevision")));
    }

    [Fact]
    public void The_release_manager_keeps_the_stored_budget_until_the_owner_adopts_the_new_revision()
    {
        const string role = "release-manager";
        var old = Store(descriptor => descriptor with { Budget = descriptor.Budget with { TokensPerWeek = 25_000 } },
            "2026.12.3", role);
        old.Activate(Workspace, role, new(), SteppedUpOwner());
        var shipped = Store();
        Assert.Empty(shipped.TakeOverKnowledge(Workspace));
        var member = shipped.List(Workspace).TeamMembers.Single(row => row.Id == role);
        Assert.Equal(25_000, member.Activation!.Allowance.TokensPerWeek);
        var change = Assert.Single(member.NeedsOwner!);
        Assert.Equal(("budget.tokensPerWeek", 25_000, 300_000), (change.Field, (int)change.From!, (int)change.To!));
        Assert.Equal(300_000, shipped.Adopt(Workspace, role, new(), SteppedUpOwner()).Activation!.Allowance.TokensPerWeek);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(90_000, true)]
    public void A_role_budget_the_owner_replaced_does_not_hold_back_new_text(int? ownerTokens, bool takesOver)
    {
        Store().Activate(Workspace, Warden, new(Allowance: ownerTokens is null ? null : new(TokensPerWeek: ownerTokens)), SteppedUpOwner());
        var store = Store(role => role with { Charter = NewCharter, Budget = role.Budget with { TokensPerWeek = 220_000 } });

        Assert.Equal(takesOver, store.TakeOverKnowledge(Workspace).Count == 1);

        var row = Entry(store);
        Assert.Equal(ownerTokens ?? 200_000, row.Activation!.Allowance.TokensPerWeek);
        if (takesOver) Assert.Null(row.NeedsOwner);
        else Assert.Equal(("budget.tokensPerWeek", 200_000, 220_000), (Assert.Single(row.NeedsOwner!).Field,
            (int)row.NeedsOwner![0].From!, (int)row.NeedsOwner[0].To!));
    }

    [Fact]
    public void A_rebalanced_allowance_and_a_pause_stay()
    {
        var first = Store();
        first.Activate(Workspace, Warden, new(), SteppedUpOwner());
        first.Activate(Workspace, "quality-lead", new(), SteppedUpOwner());
        first.Rebalance(Workspace, Warden, "quality-lead", 15_000, "prs_steward", Now);
        first.Pause(Workspace, Warden, new("Holiday"), Owner());

        var after = Assert.Single(Store(role => role with { Charter = NewCharter }).TakeOverKnowledge(Workspace));

        Assert.Equal((TeamMemberStates.Paused, 185_000), (after.State, after.Allowance.TokensPerWeek));
        Assert.NotNull(after.PausedAt);
        Assert.Equal(TeamMemberStates.Paused, after.History[^1].State);
    }

    [Fact]
    public void Custom_roles_and_members_that_left_keep_their_revision()
    {
        var first = Store();
        first.Fork(Workspace, Warden, new("night-warden", "Night warden", "Watch the backups overnight."), Owner());
        first.Activate(Workspace, "night-warden", new(), SteppedUpOwner());
        first.Activate(Workspace, Warden, new(), SteppedUpOwner());
        first.Deactivate(Workspace, Warden, new(), Owner());
        var saved = File.ReadAllText(StateFile);

        var store = Store(role => role with { Charter = NewCharter });
        Assert.Empty(store.TakeOverKnowledge(Workspace));

        Assert.Equal(saved, File.ReadAllText(StateFile));
        Assert.Null(Entry(store).NeedsOwner);
    }

    [Fact]
    public void A_hired_member_keeps_its_rhythm_thinking_level_and_probation()
    {
        Store().Activate(Workspace, Warden, new(), SteppedUpOwner());
        var state = JsonNode.Parse(File.ReadAllText(StateFile))!;
        var row = state["activations"]![0]!;
        var hire = new TeamMemberHiring("list", "balanced", "Focus", "Limits", "gpt", "medium", 14, 10, "owner", "A1", null, Now, Onboarded: true);
        var hired = hire.Apply(new TeamMemberCatalogue().Find(Warden)!.Descriptor);
        row["hiring"] = JsonSerializer.SerializeToNode(hire, JsonSerializerOptions.Web);
        row["descriptor"] = JsonSerializer.SerializeToNode(hired, TeamMemberDescriptorJson.Options);
        row["descriptorDigest"] = TeamMemberDescriptorDigest.Compute(hired);
        File.WriteAllText(StateFile, state.ToJsonString());

        // The hired values differ from the catalogue on purpose and are no newer revision.
        Assert.Null(Entry(Store()).AdoptableRevision);
        Assert.Empty(Store().TakeOverKnowledge(Workspace));

        var after = Assert.Single(Store(role => role with { Charter = NewCharter }).TakeOverKnowledge(Workspace));
        Assert.Equal(("P14D", "medium", NewCharter), (after.Descriptor.Cadence.Report, after.Descriptor.Model.Thinking, after.Descriptor.Charter));
        Assert.Equal((TeamMemberStates.Shadow, false), (after.State, after.Hiring!.Kept));
        Assert.True(after.SameTerms(after.ActivationRevision - 1));
    }

    [Fact]
    public void Settings_that_no_longer_fit_the_revision_need_the_owner()
    {
        Store().Activate(Workspace, Warden, new(Scope: new(Areas: ["audit.chain"])), SteppedUpOwner());
        var store = Store(role => role with { Scope = role.Scope with { Areas = ["operations.backups"] } });
        Assert.Empty(store.TakeOverKnowledge(Workspace));
        Assert.Equal("scope.areas", Assert.Single(Entry(store).NeedsOwner!).Field);
    }

    [Fact]
    public void Sessions_before_the_new_revision_stay_part_of_the_schedule()
    {
        var open = new TeamMemberAdmissionFacts("ok", true, ["runner-a"], true);
        IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> none = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>();
        var before = Store().Activate(Workspace, Warden, new(), SteppedUpOwner());
        var scheduling = new TeamMemberSchedulingService(Path.Combine(_root, "scheduling"));
        var due = Now.Date.AddDays(1).AddHours(6.5);
        var planned = Assert.Single(scheduling.Sweep(Workspace, due, null, [before], none, _ => open));
        var after = Assert.Single(Store(role => role with { Charter = NewCharter }).TakeOverKnowledge(Workspace));

        // The planned session runs with the new revision instead of a second one for the same window.
        scheduling.Sweep(Workspace, due.AddMinutes(1), null, [after], none, _ => open);
        Assert.Equal(planned.Key, Assert.Single(scheduling.Receipts(Workspace)).Key);
        var current = after.Current(planned);
        Assert.Equal((after.DescriptorRevision, after.ActivationRevision), (current.DescriptorRevision, current.ActivationRevision));
        var claim = scheduling.Claim(Workspace, planned.Key, planned.HostId!, due.AddMinutes(1), "digest", "model", groundsReceipt: current)!;
        Assert.Equal("2099.1.1", claim.DescriptorRevision);
        scheduling.Finish(Workspace, claim.Key, claim.HostId!, claim.ClaimToken!, true, null, 1, 1, null, finishedAt: due.AddMinutes(2));
        Assert.Empty(scheduling.Sweep(Workspace, due.AddMinutes(5), null, [after], none, _ => open));

        // A change by the Owner starts a schedule of its own, as before.
        var owned = after with { ActivationRevision = after.ActivationRevision + 1, DescriptorRevision = "2099.2.1",
            History = [.. after.History, new(due, "owner", "adopt", after.State, after.ActivationRevision + 1, "2099.2.1", "digest", null)] };
        Assert.False(owned.Continues("2099.1.1"));
        Assert.False(owned.SameTerms(after.ActivationRevision));
        Assert.Equal("2099.2.1", owned.ScheduleRevision());
    }

    /// <summary>Two starts with this catalogue leave the member as it is and write one record; returns its details.</summary>
    private JsonElement AssertHeld(Func<TeamMemberActivationStore> start, TeamMemberActivationV1 before)
    {
        var (saved, grants, audit) = (File.ReadAllText(StateFile), Grants(), _security.ControlPlaneAudit.HeadSequence);

        Assert.Empty(start().TakeOverKnowledge(Workspace));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(start().TakeOverKnowledge(Workspace));

        Assert.Equal((saved, grants), (File.ReadAllText(StateFile), Grants()));
        var row = Entry(start());
        Assert.Equal((before.DescriptorDigest, before.Descriptor.Charter), (row.Activation!.DescriptorDigest, row.Activation.Descriptor.Charter));
        Assert.Null(row.AdoptableRevision);
        Assert.Null(row.NeedsOwner);
        var entry = Assert.Single(_security.ControlPlaneAudit.Read(audit + 1, 100),
            record => record.Stream == ControlPlaneAuditStreams.Iam && record.Target?.StartsWith("team-member:") == true);
        Assert.Equal(("studio", "team-member.adopt-held"), (entry.Actor, entry.Operation));
        return entry.Details!.Value.GetProperty("details");
    }

    private static string? Text(JsonElement details, string name) => details.GetProperty(name).GetString();

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    /// <summary>What the members may do now, without the text of their principals.</summary>
    private string Grants()
    {
        var member = Store().Instances(Workspace).First(row => row.Descriptor.Id == Warden).InstanceId!;
        return $"{Json(_security.TeamMemberPermissions(Workspace, Now.Date))} live {_security.HasLiveTeamMemberGrant(Workspace, member)}"
            + $" plan {_security.HasLiveTeamMemberGrant(Workspace, member, "card.plan")}";
    }

    private TeamMemberActivationStore Store(Func<TeamMemberDescriptorV1, TeamMemberDescriptorV1>? change = null, string revision = "2099.1.1", string role = Warden)
    {
        var shipped = new TeamMemberCatalogue();
        var catalogue = change is null ? shipped : new TeamMemberCatalogue(shipped.Entries.Select(entry =>
            entry.Descriptor.Id == role ? change(entry.Descriptor) with { Revision = revision } : entry.Descriptor), fromPolicy: true);
        return new(Path.GetDirectoryName(StateFile), catalogue, _security, id => id == Workspace ? id : null, _clock);
    }

    private static TeamMemberEntryV1 Entry(TeamMemberActivationStore store)
        => store.List(Workspace).TeamMembers.Single(entry => entry.Id == Warden);

    private HumanPrincipal Owner()
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        var session = _security.Login("first.owner", Password, "team-member-tests", SecondFactorCodes.CurrentTotp(_totpSecret, Now)).SessionToken;
        return _security.AuthenticateSession(session)!;
    }

    private HumanPrincipal SteppedUpOwner()
    {
        var owner = Owner();
        _clock.Advance(TimeSpan.FromSeconds(30));
        return _security.ConfirmStepUp(owner, StepUpActions.TeamMemberChange, SecondFactorCodes.CurrentTotp(_totpSecret, Now));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        File.Delete(_root + ".kek");
    }
}
