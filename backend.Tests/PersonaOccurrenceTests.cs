using AgentStudio.Personas;
using AgentStudio.Shared;
using AgentStudio.Watcher;
using AgentStudio.Bus;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

public sealed class PersonaOccurrenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "persona-occurrence-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Legacy_refusal_copies_share_one_list_entry_and_keep_their_item_links()
    {
        const string occurrence = "deferred-run";
        var activation = Warden();
        var draft = new PersonaItemDraftV1(PersonaItemKinds.ReportLine, "Persona report unavailable",
            "Runner slot unavailable.", null, [], 1, 1, 0, PersonaFingerprint.RefusalKey(occurrence));
        var items = new PersonaItemStore(_root);
        var first = items.Upsert("main", activation.PersonaId, activation.RoleId!, occurrence, draft, 0, Now);
        var latest = first with { Id = "pit_legacy_latest", UpdatedAtUtc = Now.AddMinutes(1) };
        File.WriteAllText(Path.Combine(_root, "main.json"),
            JsonSerializer.Serialize(new[] { first, latest }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var reopened = new PersonaItemStore(_root);
        Assert.Equal(latest.Id, Assert.Single(reopened.List("main")).Id);
        Assert.Equal(first.Id, reopened.Find("main", first.Id)?.Id);
        var updated = reopened.Upsert("main", activation.PersonaId, activation.RoleId!, occurrence,
            draft with { Body = "Model route unavailable." }, 0, Now.AddMinutes(2));
        Assert.Equal(latest.Id, updated.Id);
        Assert.Equal("Model route unavailable.", Assert.Single(reopened.List("main")).Body);
    }

    [Fact]
    public void A_hard_limit_conflict_becomes_an_owner_decision_even_from_a_draft_card()
    {
        var activation = Warden();
        var grounds = new PersonaGroundsV1(1, "key", activation.PersonaId, activation.RoleId!, "main",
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
            Kind = PersonaItemKinds.Proposal,
            DraftCard = true,
            DraftPrompt = "Ship before restoring the backup.",
            GoalKeys = ["AGT-G1", "AGT-G2"],
            HardLimitConflict = true,
        };
        Assert.Null(PersonaGoals.PrepareDecisions(new([proposed]), grounds, Now, out var prepared));
        Assert.Null(PersonaOutputValidator.Validate(prepared, grounds, activation, [], [], [], Now));

        var draft = PersonaGoals.DescribeDecision(Assert.Single(prepared.Items), grounds);
        var store = new PersonaItemStore(_root);
        var item = store.Upsert("main", activation.PersonaId, activation.RoleId!, "occurrence", draft, 100, Now);
        Assert.Equal((PersonaItemKinds.DecisionRequest, "open", false), (item.Kind, item.State, item.DraftCard));
        Assert.Equal("Hold the hard limit", item.RecommendedOption);
        Assert.Contains("AGT-G1, AGT-G2", item.Body);
        Assert.Contains("AGT-G1 (rank 2)", item.Body);
        Assert.Contains("The Owner must decide", item.Body);
        Assert.Null(item.PromotedTaskKey);
        Assert.Throws<PersonaManagerRefusal>(() => PersonaManagerPolicy.RequirePromotion(item, "chief-of-staff", 0));
    }

    [Fact]
    public void Note_grounds_pack_matching_unexpired_notes_recent_use_first_within_a_fifth()
    {
        var today = DateOnly.FromDateTime(Now);
        PersonaNoteView Row(string id, DateOnly? expiry, string[] areas, int textLength, int age)
        {
            var note = new PersonaNote(id, "lesson", "AGT-1", today.AddDays(-1), expiry, areas, new string('a', textLength));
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
        var (notes, bytes) = PersonaGroundsPolicy.NoteGrounds(rows, ["tests.gaps"], today, groundsBudget, json);
        Assert.Equal(["N-4", "N-3"], notes!.Select(entry => entry.Note.Id));
        Assert.InRange(bytes, 1, groundsBudget / 5);
        Assert.Null(PersonaGroundsPolicy.NoteGrounds(rows, ["tests.gaps"], today, 50, json).Notes);

        var grounds = new PersonaGroundsV1(1, "key", "persona", "role", "workspace", "1", "digest", [], [])
        {
            Notes = notes,
            NoteProject = "PROJ-001",
        };
        var evidence = PersonaGroundsPolicy.ReceiptEvidence(grounds, json);
        Assert.Null(evidence.Notes);
        Assert.StartsWith("sha256:", evidence.NoteEvidenceDigest);
        Assert.Equal("PROJ-001", evidence.NoteProject);
        var legacy = grounds with { Notes = null, NoteProject = null };
        Assert.Same(legacy, PersonaGroundsPolicy.ReceiptEvidence(legacy, json));

    }

    [Fact]
    public void Decision_memory_stays_within_its_serialized_budget_and_prioritizes_open_entries()
    {
        const int groundsBudget = 2_500;
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var decided = Enumerable.Range(0, 200).Select(index => new PersonaDecisionV1(
            $"decision-{index}", "prs_one", "proposal", $"Use queue {index}", "Proposal text", [], Now,
            "rejected", new("rejected", "Use the existing queue.", "owner", Now.AddMinutes(index)))).ToArray();
        var open = new PersonaDecisionV1("open", "prs_one", "decision-request", "Choose a queue", "Question", [],
            Now, "open", null);
        var (packed, bytes) = PersonaGroundsPolicy.DecisionGrounds([.. decided, open], groundsBudget, json);
        Assert.Equal(["open", "decision-199"], packed!.Select(row => row.Id));
        var serialized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { decisions = packed }, json);
        Assert.Equal(serialized.Length - 1, bytes);
        Assert.InRange(bytes, 1, 250);
        Assert.Equal(10, PersonaGroundsPolicy.DecisionGrounds(decided, 30_000, json).Decisions!.Count);
    }

    [Fact]
    public void Unresolvable_reference_and_out_of_scope_project_fail_the_receipt()
    {
        var activation = Warden();
        var grounds = new PersonaGroundsV1(1, "key", activation.PersonaId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new PersonaGroundsSourceV1("card:one", "card", "Alpha", 20, "A card", false)], []);
        var missing = Draft("Alpha", "card:missing");
        Assert.Equal("reference-unresolvable", PersonaOutputValidator.Validate(new([missing]), grounds,
            activation, [], [], [], Now));
        var outside = Draft("Beta", "card:one");
        Assert.Equal("project-out-of-scope", PersonaOutputValidator.Validate(new([outside]), grounds,
            activation, [], [], [], Now));
        var dossier = Draft("Alpha", "card:one") with { Kind = PersonaItemKinds.Proposal,
            Evidence = [new PersonaEvidenceV1("card:one")], DossierKey = "AGT-MISSING",
            DossierSection = "plan" };
        Assert.Equal("dossier-reference-unresolvable", PersonaOutputValidator.Validate(new([dossier]),
            grounds, activation, [], [], [], Now));

        var scheduling = new PersonaSchedulingService(_root);
        var receipt = Assert.Single(scheduling.Sweep("main", Now, null, [activation],
            new Dictionary<string, IReadOnlyList<PersonaTrigger>>
            {
                [activation.PersonaId] = [new PersonaTrigger(Now, PersonaSchedulingService.ManualRunTrigger, "event:one")],
            }, _ => new PersonaAdmissionFacts("ok", true, ["runner-a"], true)));
        var claim = scheduling.Claim("main", receipt.Key, "runner-a", Now, "sha256:grounds", "model")!;
        var failed = scheduling.Finish("main", receipt.Key, "runner-a", claim.ClaimToken!,
            false, "reference-unresolvable", 10, 1, null)!;
        Assert.Equal((PersonaOccurrenceStates.Failed, "reference-unresolvable"), (failed.State, failed.Reason));
    }

    [Fact]
    public void Importance_matches_three_examples_and_preserves_fact_floor()
    {
        Assert.Equal(100, PersonaImportanceService.Score(5, 5, 1));
        Assert.Equal(43, PersonaImportanceService.Score(4, 3, 0.8));
        Assert.Equal(13, PersonaImportanceService.Score(2, 2, 0.6));
        Assert.Equal(95, PersonaImportanceService.Score(1, 1, 0, 95));
        Assert.Equal(0.7, PersonaImportanceService.CapConfidence(1,
            [new PersonaEvidenceV1("card:one", true)]));
        Assert.Equal(0.5, PersonaImportanceService.CapConfidence(1,
            [new PersonaEvidenceV1("card:one"), new PersonaEvidenceV1("case:one")]));
    }

    [Fact]
    public void Validator_enforces_item_lengths_and_evidence_truth()
    {
        var activation = Warden();
        var grounds = new PersonaGroundsV1(1, "key", activation.PersonaId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new PersonaGroundsSourceV1("card:one", "card", "Alpha", 0, "A card", false)], []);
        var oversized = Draft("Alpha", "card:one") with
        {
            Title = new string('x', 121), Evidence = [new PersonaEvidenceV1("card:one")],
        };
        Assert.Equal("item-schema-invalid", PersonaOutputValidator.Validate(new([oversized]), grounds,
            activation, [], [], [], Now));
        var inventedMeasurement = Draft("Alpha", "card:one");
        Assert.Equal("measurement-unverified", PersonaOutputValidator.Validate(new([inventedMeasurement]),
            grounds, activation, [], [], [], Now));
    }

    [Fact]
    public void Watcher_fingerprint_blocks_a_duplicate_proposal_even_with_a_new_title()
    {
        var activation = Warden();
        const string fingerprint = "rep-0123456789abcdef";
        var grounds = new PersonaGroundsV1(1, "key", activation.PersonaId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new PersonaGroundsSourceV1("case:one", "watcher-case", "Alpha", 0,
                "Repeated signal", true, Fingerprint: fingerprint),
             new PersonaGroundsSourceV1("dossier:AGT-1", "dossier", "Alpha", 0,
                "Home Dossier", false)], []);
        var proposal = Draft("Alpha", "case:one") with { Kind = PersonaItemKinds.Proposal,
            Title = "A differently worded proposal", DossierKey = "AGT-1", DossierSection = "plan" };
        var watcher = new WatcherProposal { Id = "WPR-1", CaseId = "WCH-1",
            DetectorClass = WatcherDetectorClasses.Repetition, Fingerprint = fingerprint,
            Project = "Alpha", Title = "Original proposal" };

        Assert.Equal("proposal-duplicate-existing", PersonaOutputValidator.Validate(new([proposal]),
            grounds, activation, [], [watcher], [], Now));
    }

    [Fact]
    public void Persona_is_an_additive_bus_participant_kind()
    {
        var participant = new AgentParticipant { Id = "persona:prs_one", Kind = "Persona",
            DisplayName = "Security analyst" };
        Assert.True(AgentMessageValidator.TryValidate(participant, out var error), error);
    }

    [Fact]
    public void Repeated_fingerprint_updates_one_item_and_records_score_history()
    {
        var store = new PersonaItemStore(_root);
        var first = store.Upsert("main", "prs_one", "operations-warden", "occ-one",
            Draft("Alpha", "card:one"), 70, Now);
        var second = store.Upsert("main", "prs_one", "operations-warden", "occ-two",
            Draft("Alpha", "card:one") with { Title = "Updated fact", Urgency = 2 }, 70,
            Now.AddHours(1));

        Assert.Equal(first.Id, second.Id);
        Assert.Single(new PersonaItemStore(_root).List("main"));
        Assert.Equal(2, second.History.Count);
        Assert.True(second.Importance >= second.Floor);
        var aged = Assert.Single(store.RecomputeOpen("main", Now.AddDays(35)));
        Assert.Equal(5, aged.Urgency);
        Assert.Equal(3, aged.History.Count);
    }

    [Fact]
    public void Replayed_observation_keeps_its_own_floor_after_a_later_update_raises_the_shared_floor()
    {
        var store = new PersonaItemStore(_root);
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
        var stored = Assert.Single(new PersonaItemStore(_root).List("main"));
        Assert.Equal((5, 5, "Later fact"), (stored.Floor, stored.Importance, stored.Title));
        Assert.Equal(new[] { "occ-a", "occ-b" }, stored.History.Select(change => change.OccurrenceKey));
    }

    [Fact]
    public void Replayed_legacy_observation_without_a_recorded_floor_stays_at_or_below_its_score()
    {
        var store = new PersonaItemStore(_root);
        var draft = Draft("Alpha", "card:one") with { Impact = 1, Urgency = 1, Confidence = 0 };
        store.Upsert("main", "prs_one", "operations-warden", "occ-a", draft, 2, Now);
        store.Upsert("main", "prs_one", "operations-warden", "occ-b", draft, 5, Now.AddHours(1));
        // Records written before the per-occurrence floor existed carry no floor in their history.
        var file = Assert.Single(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(
            File.ReadAllText(file), @",\s*""floor"":\s*\d+(?=\s*\})", ""));
        var legacy = new PersonaItemStore(_root);
        Assert.All(Assert.Single(legacy.List("main")).History, change => Assert.Null(change.Floor));

        var replayA = legacy.Upsert("main", "prs_one", "operations-warden", "occ-a", draft, 2, Now,
            replaySafe: true);

        Assert.Equal((2, 2), (replayA.Floor, replayA.Importance));
    }

    [Fact]
    public void Exhausted_allowance_has_stub_and_model_free_fact_at_floor()
    {
        var activation = Warden();
        var receipt = new PersonaOccurrenceReceipt("key", "main", activation.PersonaId,
            activation.RoleId!, activation.DescriptorRevision, Now, Now,
            PersonaOccurrenceStates.Waiting, "persona-allowance-exhausted",
            ["backup:backup-missing"], null)
        {
            NoCalls = [new PersonaNoCallAttempt(Now, "persona-allowance-exhausted")],
            FactFloors = new Dictionary<string, int> { ["backup:backup-missing"] = 90 },
        };
        var drafts = PersonaOccurrenceService.RefusalDrafts(receipt, activation.Descriptor);

        Assert.Equal(2, drafts.Count);
        Assert.Equal(PersonaItemKinds.ReportLine, drafts[0].Draft.Kind);
        Assert.Equal(PersonaItemKinds.Finding, drafts[1].Draft.Kind);
        Assert.True(drafts[1].Floor >= 70);
        Assert.Contains("No model call", drafts[0].Draft.Body);
        var item = new PersonaItemStore(_root).Upsert("main", activation.PersonaId, activation.RoleId!,
            receipt.Key, drafts[1].Draft, drafts[1].Floor, Now);
        Assert.True(item.Importance >= 90);
        var reports = new PersonaReportStore(_root);
        var report = reports.SaveStub("main", receipt, activation.Descriptor,
            new PersonaItemStore(_root).List("main"), [receipt], Now);
        Assert.Equal("stub", report.State);
        Assert.Contains(report.OpenItems, row => row.ItemId == item.Id && row.Importance >= 90);
        Assert.Contains("backup:backup-missing", report.SourcesMissing);
        Assert.Equal(report.Id, reports.SaveStub("main", receipt, activation.Descriptor,
            [], [receipt], Now.AddMinutes(1)).Id);
    }

    [Fact]
    public void Legacy_refusal_and_published_report_remain_readable_and_deduplicate_independently()
    {
        // clock-independent: Fixture dates are compared only to the fixed Now.
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(_root).FullName, "main.json"), """
            [
              {"id":"prp_wait","personaId":"operations-warden","roleId":"operations-warden",
               "occurrenceKey":"same","template":"ops-v1","state":"stub","reason":"workspace-quota-warning",
               "publishedAtUtc":"2026-11-09T06:00:00Z",
               "openItems":[{"itemId":"pit_prior","title":"Prior finding","importance":80}],
               "sourcesRead":[],"sourcesMissing":["cadence"],"tokensUsed":100,"sessionsUsed":1},
              {"id":"prp_previous","personaId":"operations-warden","roleId":"operations-warden",
               "occurrenceKey":"previous","template":"ops-v1","state":"published","reason":"completed",
               "publishedAtUtc":"2026-11-09T05:00:00Z",
               "openItems":[],"sourcesRead":["prior"],"sourcesMissing":[],"tokensUsed":100,"sessionsUsed":1}
            ]
            """);
        var store = new PersonaReportStore(_root);
        var legacy = store.List("main");
        Assert.Equal("Prior finding", Assert.Single(legacy[0].OpenItems).Title);
        Assert.Null(legacy[0].OpenItems[0].Body);
        Assert.Empty(legacy[0].Coverage);
        var activation = Warden();
        var receipt = new PersonaOccurrenceReceipt("same", "main", activation.PersonaId, activation.RoleId!,
            activation.DescriptorRevision, Now, Now, PersonaOccurrenceStates.Completed, null, [], "runner", 50);
        var grounds = new PersonaGroundsV1(1, receipt.Key, activation.PersonaId, activation.RoleId!, "main",
            activation.DescriptorRevision, activation.DescriptorDigest, [], []);
        var completed = store.SaveCompleted("main", receipt, activation, grounds, [], [], Now);
        Assert.Equal("published", completed.State);
        Assert.Equal(50, completed.TokensUsed);
        Assert.Equal("prp_previous", store.SaveCompleted("main", receipt with { Key = "previous" },
            activation, grounds, [], [], Now).Id);
        var restarted = new PersonaReportStore(_root);
        Assert.Equal(["prp_wait", "prp_previous", completed.Id], restarted.List("main").Select(r => r.Id));
        Assert.Equal(100, restarted.List("main")[0].TokensUsed);
        Assert.Equal(["prior"], restarted.List("main")[1].SourcesRead);
        Assert.Equal(completed.Id, restarted.SaveCompleted("main", receipt, activation, grounds, [], [], Now).Id);
        var sheet = PersonaStatsProjection.Build(activation, [], [receipt], restarted.List("main"), Now);
        Assert.All(sheet.Windows, window =>
            Assert.Equal((1, 1), (window.Punctuality.Numerator, window.Punctuality.Denominator)));
    }

    [Fact]
    public void Every_starter_report_has_two_shadow_periods_with_explicit_coverage()
    {
        var catalogue = new PersonaCatalogue();
        var store = new PersonaReportStore(_root);
        foreach (var descriptor in catalogue.Entries.Select(e => e.Descriptor)
                     .Where(d => (d.Kind is PersonaKinds.Persona or PersonaKinds.Presenter) && d.Id is not ("operations-warden" or SteeringPolicy.Id or CardStewardRole.Id)))
        {
            var template = PersonaReportTemplates.Find(descriptor.Report.Template)!;
            var activation = Warden() with { PersonaId = "prs_" + descriptor.Id,
                RoleId = descriptor.Id, Descriptor = descriptor, State = PersonaStates.Shadow,
                ShadowUntil = Now.AddDays(15), Scope = descriptor.Scope,
                Operations = descriptor.Operations, Attributes = descriptor.Attributes,
                Allowance = descriptor.Budget, DescriptorRevision = descriptor.Revision,
                DescriptorDigest = PersonaDescriptorDigest.Compute(descriptor) };
            for (var week = 0; week < 2; week++)
            {
                var at = Now.AddDays(week * 7);
                var department = template.Id == DepartmentReport.Template;
                var project = FleetOperatorPolicy.Is(activation) ? "alpha" : null;
                var area = FleetOperatorPolicy.Is(activation) ? FleetOperatorPolicy.Acceptance : null;
                var summary = department ? "One scoped observation" : template.Anchors[0] + " observed";
                var source = new PersonaGroundsSourceV1("source:" + descriptor.Id + ":" + week,
                    department ? "measurement" : template.SourceKinds[0], project, 100, summary, true) { Area = area };
                var grounds = new PersonaGroundsV1(1, "occ:" + descriptor.Id + ":" + week,
                    activation.PersonaId, descriptor.Id, "main", descriptor.Revision,
                    activation.DescriptorDigest, [source], []);
                var line = new PersonaItemDraftV1(PersonaItemKinds.ReportLine,
                    "Shadow coverage", summary, project,
                    [new PersonaEvidenceV1(source.Ref, true)], 2, 2, 0.7,
                    descriptor.Id + ":" + week, Area: area);
                var response = new PersonaOccurrenceResponseV1([line]);
                if (department)
                    response = response with { Status = "watch", StatusReason = "One source is still under observation.",
                        Figures = [new("First figure", 1, "observations", source.Ref),
                            new("Second figure", 2, "observations", source.Ref), new("Third figure", 3, "observations", source.Ref)] };
                Assert.Null(PersonaOutputValidator.Validate(response, grounds, activation,
                    [], [], [], at));
                var receipt = new PersonaOccurrenceReceipt(grounds.OccurrenceKey, "main", activation.PersonaId,
                    descriptor.Id, descriptor.Revision, at, at, PersonaOccurrenceStates.Completed,
                    null, [], "runner", 120, 30);
                var report = store.SaveCompleted("main", receipt, activation, grounds, [], [], at, response: response);
                Assert.Equal((descriptor.Report.Template, "shadow", 150L),
                    (report.Template, report.State, report.TokensUsed));
                Assert.Equal(template.Anchors.Count, report.Coverage.Count);
                if (department)
                {
                    Assert.Equal(response.Status, report.Status);
                    Assert.Equal(3, report.Figures!.Count);
                }
                else
                {
                    Assert.Contains(report.Coverage, row => row.EndsWith(":observed", StringComparison.Ordinal));
                    Assert.Contains(report.Coverage, row => row.EndsWith(":no-evidence", StringComparison.Ordinal));
                }
                Assert.Equal(report.Id, store.SaveCompleted("main", receipt, activation, grounds, [], [], at, response: response).Id);
            }
            Assert.Equal(2, store.List("main").Count(r => r.PersonaId == activation.PersonaId));
        }
    }

    [Fact]
    public void Scope_narrowing_refuses_source_areas_outside_the_persona_role()
    {
        var descriptor = new PersonaCatalogue().Find("security-officer")!.Descriptor;
        var security = Warden() with { PersonaId = "prs_security", RoleId = descriptor.Id,
            Descriptor = descriptor, Scope = descriptor.Scope with { Areas = ["security.permissions"] } };
        Assert.Equal("security.permissions", PersonaGroundsPolicy.Area(security, "permission grant changed"));
        Assert.Null(PersonaGroundsPolicy.Area(security, "dependency package changed"));
        Assert.Null(PersonaGroundsPolicy.Area(security, "runner latency changed"));
        var design = new PersonaCatalogue().Find("design-lead")!.Descriptor;
        Assert.Null(PersonaGroundsPolicy.Area(security, design.Charter));
        var filtered = PersonaGroundsPolicy.Filter(security,
            [new("permission:one", "card", "Alpha", 0, "permission", false)
                { Area = "security.permissions" },
             new("dependency:one", "card", "Alpha", 0, "package", false)
                { Area = "security.dependencies" }]);
        Assert.Equal("permission:one", Assert.Single(filtered).Ref);
        var excluded = security with { Scope = security.Scope with { ExcludedPaths = ["docs/private"] } };
        Assert.False(PersonaGroundsPolicy.PathAllowed(excluded, "docs/private/workbench.json"));
        Assert.True(PersonaGroundsPolicy.PathAllowed(excluded, "docs/public/workbench.json"));
        Assert.All(new PersonaCatalogue().Entries.Where(e => e.Descriptor.Kind != PersonaKinds.Manager),
            entry => Assert.False(PersonaGroundsPolicy.CanCloneRepository(Warden() with
            { Descriptor = entry.Descriptor, RoleId = entry.Descriptor.Id })));
        var cost = new PersonaCatalogue().Find("cost-controller")!.Descriptor;
        var narrowedCost = Warden() with { Descriptor = cost, RoleId = cost.Id,
            Scope = cost.Scope with { Projects = ["Alpha"] } };
        Assert.Equal("project-a", Assert.Single(PersonaGroundsPolicy.QuotaScopes(narrowedCost,
            [("project-a", "Alpha"), ("project-b", "Beta")])).Id);
        var presenter = new PersonaCatalogue().Find("presenter")!.Descriptor;
        Assert.False(PersonaGroundsPolicy.CanReadWorkspaceIssue(Warden() with
        { Descriptor = presenter, RoleId = presenter.Id, Scope = presenter.Scope with { Projects = ["Alpha"] } }));
    }

    [Fact]
    public void Rejected_proposal_stays_suppressed_until_new_evidence_and_deferred_updates_in_place()
    {
        var activation = Warden();
        var grounds = new PersonaGroundsV1(1, "key", activation.PersonaId, activation.RoleId!,
            "main", activation.DescriptorRevision, activation.DescriptorDigest,
            [new PersonaGroundsSourceV1("case:one", "watcher-case", "Alpha", 0, "Signal", true),
             new PersonaGroundsSourceV1("case:two", "watcher-case", "Alpha", 0, "New signal", true),
             new PersonaGroundsSourceV1("dossier:AGT-1", "dossier", "Alpha", 0, "Home Dossier", false)], []);
        var proposal = Draft("Alpha", "case:one") with { Kind = PersonaItemKinds.Proposal,
            DossierKey = "AGT-1", DossierSection = "plan" };
        var store = new PersonaItemStore(_root);
        var stored = store.Upsert("main", activation.PersonaId, activation.RoleId!, "occ-1", proposal, 0, Now, grounds);
        Assert.NotNull(store.RecordDecision("main", stored.Id, "rejected", "not now", Now));

        Assert.Equal("proposal-rejection-suppressed", PersonaOutputValidator.Validate(new([proposal]),
            grounds, activation, store.List("main"), [], [], Now));
        var withNewEvidence = proposal with { Evidence = [new PersonaEvidenceV1("case:two", true)] };
        Assert.Null(PersonaOutputValidator.Validate(new([withNewEvidence]), grounds, activation,
            store.List("main"), [], [], Now));

        var deferred = store.Upsert("main", activation.PersonaId, activation.RoleId!, "occ-2", withNewEvidence, 0, Now, grounds);
        store.RecordDecision("main", deferred.Id, "deferred", "review later", Now, Now.AddDays(7));
        var again = store.Upsert("main", activation.PersonaId, activation.RoleId!, "occ-3", withNewEvidence, 0, Now.AddHours(1), grounds);
        Assert.Equal((deferred.Id, "deferred"), (again.Id, again.State));
    }

    private static PersonaItemDraftV1 Draft(string project, string reference) => new(
        PersonaItemKinds.Finding, "Example fact", "A measured finding.", project,
        [new PersonaEvidenceV1(reference, true)], 4, 3, 0.8, "stable-fact");

    private static PersonaActivationV1 Warden()
    {
        var descriptor = new PersonaCatalogue().Find("operations-warden")!.Descriptor;
        return new PersonaActivationV1(descriptor.Id, PersonaSources.Catalogue, PersonaStates.Active, 1,
            descriptor.Revision, PersonaDescriptorDigest.Compute(descriptor), descriptor,
            new PersonaActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, Now.AddHours(-2), "owner", Now.AddHours(-1),
            null, null, []) { RoleId = descriptor.Id };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
