using AgentStudio.TeamMembers;
using AgentStudio.Shared;
using AgentStudio.Watcher;
using AgentStudio.Bus;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The fixtures pass the fixed Now to time-sensitive occurrence operations.
public sealed partial class TeamMemberOccurrenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-occurrence-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Legacy_refusal_copies_share_one_list_entry_and_keep_their_item_links()
    {
        const string occurrence = "deferred-run";
        var activation = Warden();
        var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.ReportLine, "Team member report unavailable",
            "Runner slot unavailable.", null, [], 1, 1, 0, TeamMemberFingerprint.RefusalKey(occurrence));
        var items = new TeamMemberItemStore(_root);
        var first = items.Upsert("main", activation.TeamMemberId, activation.RoleId!, occurrence, draft, 0, Now);
        var latest = first with { Id = "pit_legacy_latest", UpdatedAtUtc = Now.AddMinutes(1) };
        File.WriteAllText(Path.Combine(_root, "main.json"),
            JsonSerializer.Serialize(new[] { first, latest }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var reopened = new TeamMemberItemStore(_root);
        Assert.Equal(latest.Id, Assert.Single(reopened.List("main")).Id);
        Assert.Equal(first.Id, reopened.Find("main", first.Id)?.Id);
        var updated = reopened.Upsert("main", activation.TeamMemberId, activation.RoleId!, occurrence,
            draft with { Body = "Model route unavailable." }, 0, Now.AddMinutes(2));
        Assert.Equal(latest.Id, updated.Id);
        Assert.Equal("Model route unavailable.", Assert.Single(reopened.List("main")).Body);
    }

    [Fact]
    public void A_hard_limit_conflict_becomes_an_owner_decision_even_from_a_draft_card()
    {
        var activation = Warden();
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!, "main",
            activation.DescriptorRevision, activation.DescriptorDigest,
            [new("case:restore", "watcher-case", "Alpha", 0, "Restore test failed.", true)], [])
        {
            Goals =
            [
                new("PROJ-001", "Alpha", "AGT-G1", "Recoverability", "guardrail", "at-risk", "operations-warden",
                    2, true, null, null, null, null, null, [], 2, null),
                new("PROJ-001", "Alpha", "AGT-G2", "Ship this week", "outcome", "active", "product-manager",
                    null, false, "2026-11-15", null, null, null, null, [], 2, null),
            ],
        };
        var proposed = Draft("Alpha", "case:restore") with
        {
            Kind = TeamMemberItemKinds.Proposal,
            DraftCard = true,
            DraftPrompt = "Ship before restoring the backup.",
            GoalKeys = ["AGT-G1", "AGT-G2"],
            HardLimitConflict = true,
        };
        Assert.Null(TeamMemberGoals.PrepareDecisions(new([proposed]), grounds, Now, out var prepared));
        Assert.Null(TeamMemberOutputValidator.Validate(prepared, grounds, activation, [], [], [], Now));

        var draft = TeamMemberGoals.DescribeDecision(Assert.Single(prepared.Items), grounds);
        var store = new TeamMemberItemStore(_root);
        var item = store.Upsert("main", activation.TeamMemberId, activation.RoleId!, "occurrence", draft, 100, Now);
        Assert.Equal((TeamMemberItemKinds.DecisionRequest, "open", false), (item.Kind, item.State, item.DraftCard));
        Assert.Equal("Hold the hard limit", item.RecommendedOption);
        Assert.Contains("AGT-G1, AGT-G2", item.Body);
        Assert.Contains("AGT-G1 (rank 2)", item.Body);
        Assert.Contains("The Owner must decide", item.Body);
        Assert.Null(item.PromotedTaskKey);
        Assert.Throws<TeamMemberManagerRefusal>(() => TeamMemberManagerPolicy.RequirePromotion(item, "chief-of-staff", 0));
    }

    [Fact]
    public void Note_grounds_pack_matching_unexpired_notes_recent_use_first_within_a_fifth()
    {
        var today = DateOnly.FromDateTime(Now);
        TeamMemberNoteView Row(string id, DateOnly? expiry, string[] areas, int textLength, int age)
        {
            var note = new TeamMemberNote(id, "lesson", "AGT-1", today.AddDays(-1), expiry, areas, new string('a', textLength));
            return new(note, note.Revision, 1, Now.AddMinutes(-age));
        }
        var rows = new[]
        {
            Row("N-1", today, ["tests.gaps"], 40, 0),
            Row("N-2", null, ["review.evidence"], 40, 0),
            Row("N-3", null, ["tests.gaps"], 70, 5),
            Row("N-4", today.AddDays(1), ["tests.gaps"], 70, 1),
            Row("N-5", null, ["tests.gaps"], 1600, 9),
        };
        const int groundsBudget = 3_000;
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var (notes, bytes) = TeamMemberGroundsPolicy.NoteGrounds(rows, ["tests.gaps"], today, groundsBudget, json);
        Assert.Equal(["N-4", "N-3"], notes!.Select(entry => entry.Note.Id));
        Assert.InRange(bytes, 1, groundsBudget / 5);
        Assert.Null(TeamMemberGroundsPolicy.NoteGrounds(rows, ["tests.gaps"], today, 50, json).Notes);

        var grounds = new TeamMemberGroundsV1(1, "key", "team-member", "role", "workspace", "1", "digest", [], [])
        {
            Notes = notes,
            NoteProject = "PROJ-001",
        };
        var evidence = TeamMemberGroundsPolicy.ReceiptEvidence(grounds, json);
        Assert.Null(evidence.Notes);
        Assert.StartsWith("sha256:", evidence.NoteEvidenceDigest);
        Assert.Equal("PROJ-001", evidence.NoteProject);
        var legacy = grounds with { Notes = null, NoteProject = null };
        Assert.Same(legacy, TeamMemberGroundsPolicy.ReceiptEvidence(legacy, json));

    }

    [Fact]
    public void Decision_memory_stays_within_its_serialized_budget_and_prioritizes_open_entries()
    {
        const int groundsBudget = 2_500;
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var decided = Enumerable.Range(0, 200).Select(index => new TeamMemberDecisionV1(
            $"decision-{index}", "prs_one", "proposal", $"Use queue {index}", "Proposal text", [], Now,
            "rejected", new("rejected", "Use the existing queue.", "owner", Now.AddMinutes(index)))).ToArray();
        var open = new TeamMemberDecisionV1("open", "prs_one", "decision-request", "Choose a queue", "Question", [],
            Now, "open", null);
        var (packed, bytes) = TeamMemberGroundsPolicy.DecisionGrounds([.. decided, open], groundsBudget, json);
        Assert.Equal(["open", "decision-199"], packed!.Select(row => row.Id));
        var serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { decisions = packed }, json);
        Assert.Equal(serialized.Length - 1, bytes);
        Assert.InRange(bytes, 1, 250);
        Assert.Equal(10, TeamMemberGroundsPolicy.DecisionGrounds(decided, 30_000, json).Decisions!.Count);
    }

    [Theory]
    [InlineData(4_000)]
    [InlineData(200)]
    public void A_long_comment_does_not_hide_the_chosen_option_or_older_decisions(int length)
    {
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var comment = new string('a', length);
        TeamMemberDecisionV1 Decided(string id, string reason, string? option, int minutes) => new(id, "prs_one", "decision-request",
            "Choose a day", "Question", [], Now, "accepted", new("accepted", reason, "owner", Now.AddMinutes(minutes)) { ChosenOption = option });

        var (packed, _) = TeamMemberGroundsPolicy.DecisionGrounds(
            [Decided("older", "Fine.", null, 0), Decided("newest", comment, "On Monday", 1)], 8_000, json);

        Assert.Equal(["newest", "older"], packed!.Select(row => row.Id));
        Assert.Equal("On Monday", packed![0].ChosenOption);
        Assert.InRange(packed[0].Reason!.Length, 1, 200);
        Assert.Equal(length <= 200, packed[0].Reason == comment);
    }

    [Fact]
    public void Unresolvable_reference_and_out_of_scope_project_fail_the_receipt()
    {
        var activation = Warden();
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new TeamMemberGroundsSourceV1("card:one", "card", "Alpha", 20, "A card", false)], []);
        var missing = Draft("Alpha", "card:missing");
        Assert.Equal("reference-unresolvable", TeamMemberOutputValidator.Validate(new([missing]), grounds,
            activation, [], [], [], Now));
        var outside = Draft("Beta", "card:one");
        Assert.Equal("project-out-of-scope", TeamMemberOutputValidator.Validate(new([outside]), grounds,
            activation, [], [], [], Now));
        var dossier = Draft("Alpha", "card:one") with { Kind = TeamMemberItemKinds.Proposal,
            Evidence = [new TeamMemberEvidenceV1("card:one")], DossierKey = "AGT-MISSING",
            DossierSection = "plan" };
        Assert.Equal("dossier-reference-unresolvable", TeamMemberOutputValidator.Validate(new([dossier]),
            grounds, activation, [], [], [], Now));

        var scheduling = new TeamMemberSchedulingService(_root);
        var receipt = Assert.Single(scheduling.Sweep("main", Now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.TeamMemberId] = [new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "event:one")],
            }, _ => new TeamMemberAdmissionFacts("ok", true, ["runner-a"], true)));
        var claim = scheduling.Claim("main", receipt.Key, "runner-a", Now, "sha256:grounds", "model")!;
        var failed = scheduling.Finish("main", receipt.Key, "runner-a", claim.ClaimToken!,
            false, "reference-unresolvable", 10, 1, null)!;
        Assert.Equal((TeamMemberOccurrenceStates.Failed, "reference-unresolvable"), (failed.State, failed.Reason));
    }

    [Fact]
    public void Importance_matches_three_examples_and_preserves_fact_floor()
    {
        Assert.Equal(100, TeamMemberImportanceService.Score(5, 5, 1));
        Assert.Equal(43, TeamMemberImportanceService.Score(4, 3, 0.8));
        Assert.Equal(13, TeamMemberImportanceService.Score(2, 2, 0.6));
        Assert.Equal(95, TeamMemberImportanceService.Score(1, 1, 0, 95));
        Assert.Equal(0.7, TeamMemberImportanceService.CapConfidence(1,
            [new TeamMemberEvidenceV1("card:one", true)]));
        Assert.Equal(0.5, TeamMemberImportanceService.CapConfidence(1,
            [new TeamMemberEvidenceV1("card:one"), new TeamMemberEvidenceV1("case:one")]));
    }

    [Fact]
    public void Option_notes_are_optional_and_name_one_consequence_per_option()
    {
        var activation = Warden();
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!, "main",
            activation.DescriptorRevision, activation.DescriptorDigest,
            [new("card:one", "card", "Alpha", 20, "A card", true)], []);
        var request = Draft("Alpha", "card:one") with
        {
            Kind = TeamMemberItemKinds.DecisionRequest, Body = "Without an answer nothing changes.",
            Options = ["Daily", "Weekly"], RecommendedOption = "Daily", DeadlineUtc = Now.AddDays(1),
        };
        string? Validate(TeamMemberItemDraftV1 draft) =>
            TeamMemberOutputValidator.Validate(new([draft]), grounds, activation, [], [], [], Now);

        Assert.Null(Validate(request));
        Assert.Null(Validate(request with { OptionNotes = ["More load.", "Less data."] }));
        foreach (var notes in new string[][] { ["More load."], ["More load.", " "], ["More load.", new('x', 301)] })
            Assert.Equal("decision-option-notes-invalid", Validate(request with { OptionNotes = notes }));
        Assert.Equal("decision-option-notes-invalid", Validate(Draft("Alpha", "card:one") with { OptionNotes = ["More load."] }));
    }

    [Fact]
    public void Validator_enforces_item_lengths_and_evidence_truth()
    {
        var activation = Warden();
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new TeamMemberGroundsSourceV1("card:one", "card", "Alpha", 0, "A card", false)], []);
        var oversized = Draft("Alpha", "card:one") with
        {
            Title = new string('x', 121), Evidence = [new TeamMemberEvidenceV1("card:one")],
        };
        Assert.Equal("item-schema-invalid", TeamMemberOutputValidator.Validate(new([oversized]), grounds,
            activation, [], [], [], Now));
        var inventedMeasurement = Draft("Alpha", "card:one");
        Assert.Equal("measurement-unverified", TeamMemberOutputValidator.Validate(new([inventedMeasurement]),
            grounds, activation, [], [], [], Now));
    }

    [Fact]
    public void Watcher_fingerprint_blocks_a_duplicate_proposal_even_with_a_new_title()
    {
        var activation = Warden();
        const string fingerprint = "rep-0123456789abcdef";
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new TeamMemberGroundsSourceV1("case:one", "watcher-case", "Alpha", 0,
                "Repeated signal", true, Fingerprint: fingerprint),
             new TeamMemberGroundsSourceV1("dossier:AGT-1", "dossier", "Alpha", 0,
                "Home Dossier", false)], []);
        var proposal = Draft("Alpha", "case:one") with { Kind = TeamMemberItemKinds.Proposal,
            Title = "A differently worded proposal", DossierKey = "AGT-1", DossierSection = "plan" };
        var watcher = new WatcherProposal { Id = "WPR-1", CaseId = "WCH-1",
            DetectorClass = WatcherDetectorClasses.Repetition, Fingerprint = fingerprint,
            Project = "Alpha", Title = "Original proposal" };

        Assert.Equal("proposal-duplicate-existing", TeamMemberOutputValidator.Validate(new([proposal]),
            grounds, activation, [], [watcher], [], Now));
    }

    [Fact]
    public void TeamMember_is_an_additive_bus_participant_kind()
    {
        var participant = new AgentParticipant { Id = "persona:prs_one", Kind = "TeamMember",
            DisplayName = "Security analyst" };
        Assert.True(AgentMessageValidator.TryValidate(participant, out var error), error);
    }

    [Fact]
    public void Repeated_fingerprint_updates_one_item_and_records_score_history()
    {
        var store = new TeamMemberItemStore(_root);
        var first = store.Upsert("main", "prs_one", "operations-warden", "occ-one",
            Draft("Alpha", "card:one"), 70, Now);
        var second = store.Upsert("main", "prs_one", "operations-warden", "occ-two",
            Draft("Alpha", "card:one") with { Title = "Updated fact", Urgency = 2 }, 70,
            Now.AddHours(1));

        Assert.Equal(first.Id, second.Id);
        Assert.Single(new TeamMemberItemStore(_root).List("main"));
        Assert.Equal(2, second.History.Count);
        Assert.True(second.Importance >= second.Floor);
        var aged = Assert.Single(store.RecomputeOpen("main", Now.AddDays(35)));
        Assert.Equal(5, aged.Urgency);
        Assert.Equal(3, aged.History.Count);
    }

    [Fact]
    public void Replayed_observation_keeps_its_own_floor_after_a_later_update_raises_the_shared_floor()
    {
        var store = new TeamMemberItemStore(_root);
        // Impact 1, urgency 1 and confidence 0 compute a score of 2, so the floors decide the scores.
        var draft = Draft("Alpha", "card:one") with { Impact = 1, Urgency = 1, Confidence = 0 };
        var observedA = store.Upsert("main", "prs_one", "operations-warden", "occ-a", draft, 2, Now,
            replaySafe: true);
        var updateB = store.Upsert("main", "prs_one", "operations-warden", "occ-b",
            draft with { Title = "Later fact" }, 5, Now.AddHours(1), replaySafe: true);
        Assert.Equal((2, 2), (observedA.Floor, observedA.Importance));
        Assert.Equal((observedA.Id, 5, 5), (updateB.Id, updateB.Floor, updateB.Importance));

        var replayA = store.Upsert("main", "prs_one", "operations-warden", "occ-a", draft, 2, Now,
            replaySafe: true);

        Assert.Equal((observedA.Id, 2, 2), (replayA.Id, replayA.Floor, replayA.Importance));
        Assert.True(replayA.Importance >= replayA.Floor);
        Assert.Equal("occ-a", Assert.Single(replayA.History).OccurrenceKey);
        var stored = Assert.Single(new TeamMemberItemStore(_root).List("main"));
        Assert.Equal((5, 5, "Later fact"), (stored.Floor, stored.Importance, stored.Title));
        Assert.Equal(new[] { "occ-a", "occ-b" }, stored.History.Select(change => change.OccurrenceKey));
    }

    [Fact]
    public void Replayed_legacy_observation_without_a_recorded_floor_stays_at_or_below_its_score()
    {
        var store = new TeamMemberItemStore(_root);
        var draft = Draft("Alpha", "card:one") with { Impact = 1, Urgency = 1, Confidence = 0 };
        store.Upsert("main", "prs_one", "operations-warden", "occ-a", draft, 2, Now);
        store.Upsert("main", "prs_one", "operations-warden", "occ-b", draft, 5, Now.AddHours(1));
        // Records written before the per-occurrence floor existed carry no floor in their history.
        var file = Assert.Single(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(
            File.ReadAllText(file), @",\s*""floor"":\s*\d+(?=\s*\})", ""));
        var legacy = new TeamMemberItemStore(_root);
        Assert.All(Assert.Single(legacy.List("main")).History, change => Assert.Null(change.Floor));

        var replayA = legacy.Upsert("main", "prs_one", "operations-warden", "occ-a", draft, 2, Now,
            replaySafe: true);

        Assert.Equal((2, 2), (replayA.Floor, replayA.Importance));
    }

    [Fact]
    public void Scope_narrowing_refuses_source_areas_outside_the_teamMember_role()
    {
        var descriptor = new TeamMemberCatalogue().Find("security-officer")!.Descriptor;
        var security = Warden() with { TeamMemberId = "prs_security", RoleId = descriptor.Id,
            Descriptor = descriptor, Scope = descriptor.Scope with { Areas = ["security.permissions"] } };
        Assert.Equal("security.permissions", TeamMemberGroundsPolicy.Area(security, "permission grant changed"));
        Assert.Null(TeamMemberGroundsPolicy.Area(security, "dependency package changed"));
        Assert.Null(TeamMemberGroundsPolicy.Area(security, "runner latency changed"));
        var design = new TeamMemberCatalogue().Find("design-lead")!.Descriptor;
        Assert.Null(TeamMemberGroundsPolicy.Area(security, design.Charter));
        var filtered = TeamMemberGroundsPolicy.Filter(security,
            [new("permission:one", "card", "Alpha", 0, "permission", false)
                { Area = "security.permissions" },
             new("dependency:one", "card", "Alpha", 0, "package", false)
                { Area = "security.dependencies" }]);
        Assert.Equal("permission:one", Assert.Single(filtered).Ref);
        var excluded = security with { Scope = security.Scope with { ExcludedPaths = ["docs/private"] } };
        Assert.False(TeamMemberGroundsPolicy.PathAllowed(excluded, "docs/private/workbench.json"));
        Assert.True(TeamMemberGroundsPolicy.PathAllowed(excluded, "docs/public/workbench.json"));
        Assert.All(new TeamMemberCatalogue().Entries.Where(e => e.Descriptor.Kind != TeamMemberKinds.Manager),
            entry => Assert.False(TeamMemberGroundsPolicy.CanCloneRepository(Warden() with
            { Descriptor = entry.Descriptor, RoleId = entry.Descriptor.Id })));
        var cost = new TeamMemberCatalogue().Find("cost-controller")!.Descriptor;
        var narrowedCost = Warden() with { Descriptor = cost, RoleId = cost.Id,
            Scope = cost.Scope with { Projects = ["Alpha"] } };
        Assert.Equal("project-a", Assert.Single(TeamMemberGroundsPolicy.QuotaScopes(narrowedCost,
            [("project-a", "Alpha"), ("project-b", "Beta")])).Id);
        var presenter = new TeamMemberCatalogue().Find("presenter")!.Descriptor;
        Assert.False(TeamMemberGroundsPolicy.CanReadWorkspaceIssue(Warden() with
        { Descriptor = presenter, RoleId = presenter.Id, Scope = presenter.Scope with { Projects = ["Alpha"] } }));
    }

    [Fact]
    public void Rejected_proposal_stays_suppressed_until_new_evidence_and_deferred_updates_in_place()
    {
        var activation = Warden();
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new TeamMemberGroundsSourceV1("case:one", "watcher-case", "Alpha", 0, "Signal", true),
             new TeamMemberGroundsSourceV1("case:two", "watcher-case", "Alpha", 0, "New signal", true),
             new TeamMemberGroundsSourceV1("dossier:AGT-1", "dossier", "Alpha", 0, "Home Dossier", false)], []);
        var proposal = Draft("Alpha", "case:one") with { Kind = TeamMemberItemKinds.Proposal,
            DossierKey = "AGT-1", DossierSection = "plan" };
        var store = new TeamMemberItemStore(_root);
        var stored = store.Upsert("main", activation.TeamMemberId, activation.RoleId!, "occ-1", proposal, 0, Now, grounds);
        Assert.NotNull(store.RecordDecision("main", stored.Id, "rejected", "not now", Now));

        Assert.Equal("proposal-rejection-suppressed", TeamMemberOutputValidator.Validate(new([proposal]),
            grounds, activation, store.List("main"), [], [], Now));
        var withNewEvidence = proposal with { Evidence = [new TeamMemberEvidenceV1("case:two", true)] };
        Assert.Null(TeamMemberOutputValidator.Validate(new([withNewEvidence]), grounds, activation,
            store.List("main"), [], [], Now));

        var deferred = store.Upsert("main", activation.TeamMemberId, activation.RoleId!, "occ-2", withNewEvidence, 0, Now, grounds);
        store.RecordDecision("main", deferred.Id, "deferred", "review later", Now, Now.AddDays(7));
        var again = store.Upsert("main", activation.TeamMemberId, activation.RoleId!, "occ-3", withNewEvidence, 0, Now.AddHours(1), grounds);
        Assert.Equal((deferred.Id, "deferred"), (again.Id, again.State));
    }

    private static TeamMemberItemDraftV1 Draft(string project, string reference) => new(
        TeamMemberItemKinds.Finding, "Example fact", "A measured finding.", project,
        [new TeamMemberEvidenceV1(reference, true)], 4, 3, 0.8, "stable-fact");

    private static TeamMemberActivationV1 Warden()
    {
        var descriptor = new TeamMemberCatalogue().Find("operations-warden")!.Descriptor;
        return new TeamMemberActivationV1(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
            new TeamMemberActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, Now.AddHours(-2), "owner", Now.AddHours(-1),
            null, null, []) { RoleId = descriptor.Id };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
