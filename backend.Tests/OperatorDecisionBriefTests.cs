using AgentStudio.Magazine;
using AgentStudio.TeamMembers;
using AgentStudio.Security;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4303: operator decision-brief rendering, scope, publication and revisions.</summary>
public sealed class OperatorDecisionBriefTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 11, 28, 7, 0, 0, DateTimeKind.Utc);
    private static readonly MagazineScope Workspace = new(MagazineScopeKind.Workspace, "ws-demo");
    private static readonly HashSet<string> Audience = ["PROJ-002"];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "operator-brief-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 28, 7, 5, 0, TimeSpan.Zero));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static OperatorBriefDecision Decision(string id, string target, string status, string timing,
        string verification, string? receipt, string project = "PROJ-002", int minute = 0) => new(id, project,
        Start.AddHours(3).AddMinutes(minute), "operator", "reason " + id, target, "before " + id, "after " + id,
        receipt, "worked", status, timing, verification, "fleet.deploy", "op-04");

    private static OperatorBriefInput Night(params OperatorBriefDecision[] extra) => new("ws-demo", Start, End,
    [
        Decision("dec-deploy-64", "Deploy 64 rollback", "applied", "retrospective", "attested", "receipt:op04/deploy-64",
            minute: 1) with { Sources = [new("batch", "deploy-64"), new("card", "AGT-4073")], FrozenAdvice = "Roll back to 63",
            ComparisonRef = "comparison:op04/deploy-64", AnnotationRef = "annotation:op04/deploy-64" },
        Decision("dec-routing", "Review routing change", "applied", "prospective", "manual-green", "receipt:op04/routing-manual",
            minute: 2) with { Sources = [new("dossier", "docs/operator-persona/index.html")] },
        Decision("dec-missed", "Missed acceptance AGT-4100", "proposed", "retrospective", "none", "receipt:op04/missed", minute: 3),
        Decision("dec-unmatched", "Unmatched host restart", "applied", "retrospective", "none", null, minute: 4),
        Decision("dec-3820", "AGT-3820 recovery", "applied", "retrospective", "manual-green", "receipt:op04/agt-3820", minute: 5)
            with { Sources = [new("card", "AGT-3820")] },
        Decision("dec-secret", "Other project change", "applied", "retrospective", "attested", "receipt:op04/secret",
            project: "PROJ-SECRET", minute: 6) with { Sources = [new("card", "SECRET-1")] },
        .. extra,
    ],
    [new OperatorBriefAction("act-1", "PROJ-002", "Confirm Deploy 64 health", "rollback receipt", "owner", "high",
        End.AddHours(2)) { ReceiptRef = "receipt:op04/deploy-64" }],
    new OperatorBriefFacts(["AGT-4100 waits on review"], ["acceptance AGT-4100"], ["host-3 silent"], 31, 11, null, null,
        "72% of weekly allowance", 4, 5));

    private static OperatorBriefAuthorization Allowed => new("owner@local",
        new HashSet<string> { OperatorOperationIds.TeamMemberReportPublish }, true);

    [Fact]
    public void Render_names_affected_goals_and_reports_the_highest_priority_rank()
    {
        var brief = OperatorDecisionBrief.Render(Night(), Audience, goalsFor: decision => decision.Id == "dec-routing"
            ?
            [
                new() { Key = "AGT-G4", Rank = 4 },
                new() { Key = "AGT-G2", Rank = 2 },
            ] : []);

        Assert.Contains("Affected goals: AGT-G4, AGT-G2. Rank priority goes to AGT-G2 (rank 2).", brief.Body);
        Assert.Contains("Affected goals: None identified.", brief.Body);
    }

    [Fact]
    public void Render_LeadsWithDecisionsAndDistinguishesStates()
    {
        var brief = OperatorDecisionBrief.Render(Night(), Audience);

        Assert.Equal("operator-night-2026-11-27", brief.Slug);
        Assert.True(brief.Body.IndexOf("## Decisions taken", StringComparison.Ordinal)
            < brief.Body.IndexOf("## Outstanding human actions", StringComparison.Ordinal));
        Assert.Contains("Proposed, not applied", brief.Body);
        Assert.Contains("Retrospective (already happened)", brief.Body);
        Assert.Contains("Prospective (planned)", brief.Body);
        Assert.Contains("manual check green (not an attestation)", brief.Body);
        Assert.Contains("attested (signed attestation)", brief.Body);
        Assert.Contains("Receipt: none (unmatched action)", brief.Body);
        Assert.Contains("Cost: unknown", brief.Body);
        Assert.Contains("Frozen advice: Roll back to 63 | Actual action: after dec-deploy-64", brief.Body);
        Assert.Contains("comparison:op04/deploy-64", brief.Body);
        Assert.Contains("receipt:op04/routing-manual", brief.Body);
        // Receipts stay in the body; the sources array carries only card, dossier and batch refs.
        Assert.All(brief.Sources, s => Assert.Contains(s.Kind, MagazineLimits.SourceKinds));
        Assert.DoesNotContain(brief.Sources, s => s.Ref.StartsWith("receipt:", StringComparison.Ordinal));
        Assert.Contains(brief.Items, i => i.ItemId == "act-1");
    }

    [Fact]
    public void Render_ZeroCostIsNotUnknown()
    {
        var brief = OperatorDecisionBrief.Render(Night() with { Facts = OperatorBriefFacts.None with { CostUsd = 0m } }, Audience);
        Assert.Contains("Cost: $0.00", brief.Body);
    }

    [Fact]
    public void Render_ExcludesOutOfScopeProjectsBeforeComposition()
    {
        var brief = OperatorDecisionBrief.Render(Night(), Audience);
        Assert.DoesNotContain("Other project change", brief.Body);
        Assert.DoesNotContain("receipt:op04/secret", brief.Body);
        Assert.DoesNotContain(brief.Sources, s => s.Ref == "SECRET-1");
        Assert.DoesNotContain(brief.Items, i => i.ItemId == "dec-secret");
        Assert.Contains("5 decisions", brief.Summary);
    }

    [Fact]
    public void Render_AppliesFamilyFilterAndCapsSources()
    {
        var many = Enumerable.Range(0, 40).Select(i => Decision($"dec-x{i}", "x", "applied", "retrospective", "none",
            "receipt:x", minute: 10 + i) with { Family = "fleet.routing", Sources = [new("card", $"AGT-{5000 + i}")] }).ToArray();
        var routing = OperatorDecisionBrief.Render(Night(many), Audience, new OperatorBriefFilter(Family: "fleet.routing"));
        Assert.DoesNotContain("Deploy 64 rollback", routing.Body);
        Assert.Equal(OperatorDecisionBrief.MaxSources, routing.Sources.Count);
    }

    [Fact]
    public void Render_EmptyNightOrModelDenialIsDatedNoCallNote()
    {
        var empty = OperatorDecisionBrief.Render(new OperatorBriefInput("ws-demo", Start, End, [], [], OperatorBriefFacts.None), Audience);
        var denied = OperatorDecisionBrief.Render(Night() with { ModelDenied = true }, Audience);
        Assert.True(empty.NoCall);
        Assert.Contains("2026-11-27", empty.Title);
        Assert.Contains("Host coverage: 0 of 0", empty.Body);
        Assert.Contains("model call was denied", denied.Body);
        Assert.Empty(denied.Sources);
    }

    [Fact]
    public void Publish_UsesIfMatchSkipsIdenticalAndAppendsCorrection()
    {
        var store = new MagazineStore(_root, _clock);
        var publisher = new OperatorBriefPublisher(store);
        var first = OperatorDecisionBrief.Render(Night(), Audience);

        Assert.Equal("created", publisher.Publish(Workspace, first, Allowed).Outcome);
        var (same, outcome) = publisher.Publish(Workspace, first, Allowed);
        Assert.Equal("unchanged", outcome);
        Assert.Equal(1, same.CurrentRevision);

        var correction = Decision("dec-deploy-64b", "Deploy 64 rollback corrected", "applied", "retrospective", "attested",
            "receipt:op04/deploy-64-fix", minute: 30) with { Supersedes = "dec-deploy-64" };
        var (corrected, correctedOutcome) = publisher.Publish(Workspace, OperatorDecisionBrief.Render(Night(correction), Audience), Allowed);
        Assert.Equal("updated", correctedOutcome);
        Assert.Equal(2, corrected.Revision);
        Assert.Contains("Correction: supersedes decision dec-deploy-64", corrected.Body);
        Assert.Contains("dec-deploy-64:", store.Get(Workspace, first.Slug, 1)!.Body);
    }

    [Fact]
    public void Publish_ReconcilesReplayAfterConcurrentWrite()
    {
        var store = new MagazineStore(_root, _clock);
        var brief = OperatorDecisionBrief.Render(Night(), Audience);
        // The first delivery wrote the article but its receipt was lost; the replay finds identical content.
        store.Upsert(Workspace, brief.Slug, brief.ToRequest(), "owner@local", null);
        var (article, outcome) = new OperatorBriefPublisher(store).Publish(Workspace, brief, Allowed);
        Assert.Equal("unchanged", outcome);
        Assert.Equal(1, article.CurrentRevision);
    }

    [Fact]
    public void Publish_RefusesWithoutGrantsOrOutsideWorkspace()
    {
        var publisher = new OperatorBriefPublisher(new MagazineStore(_root, _clock));
        var brief = OperatorDecisionBrief.Render(Night(), Audience);
        Assert.Equal("operator-brief-forbidden", Assert.Throws<MagazineException>(() => publisher.Publish(Workspace, brief,
            Allowed with { Operations = new HashSet<string>() })).Code);
        Assert.Equal("operator-brief-forbidden", Assert.Throws<MagazineException>(() => publisher.Publish(Workspace, brief,
            Allowed with { MayWriteMagazine = false })).Code);
        Assert.Equal("operator-brief-scope", Assert.Throws<MagazineException>(() =>
            publisher.Publish(MagazineScope.Installation, brief, Allowed)).Code);
    }

    [Fact]
    public void ReportContribution_CarriesItemsAndArticleRef()
    {
        var brief = OperatorDecisionBrief.Render(Night(), Audience);
        var receipt = new TeamMemberOccurrenceReceipt("occ-1", "ws-demo", "fleet-operator", "fleet-operator", "1", End, End,
            "completed", null, [], null);
        var reference = OperatorDecisionBrief.ReportRef(Workspace, brief.Slug, 1);
        var report = TeamMemberReportStore.BuildOperatorBrief(receipt, brief, reference, End);
        Assert.Equal(["magazine:workspace:ws-demo/operator-night-2026-11-27@1"], report.ReportRefs);
        Assert.Equal(brief.Items.Count, report.OpenItems.Count);
    }

    [Fact]
    public void WeeklyAggregates_RetainFiftyTwoWeeksAndDoNotDoubleCountReplays()
    {
        IReadOnlyList<OperatorWeeklyAggregate> weeks = [];
        for (var week = 0; week < 60; week++)
        {
            var input = new OperatorBriefInput("ws-demo", Start.AddDays(7 * week), End.AddDays(7 * week), [], [], OperatorBriefFacts.None);
            var brief = OperatorDecisionBrief.Render(input, Audience);
            weeks = OperatorWeeklyAggregates.Fold(weeks, input, brief, OperatorDecisionBrief.ReportRef(Workspace, brief.Slug, 1));
        }
        Assert.Equal(OperatorDecisionBrief.RetainedWeeks, weeks.Count);

        var night = Night();
        var full = OperatorDecisionBrief.Render(night, Audience);
        var once = OperatorWeeklyAggregates.Fold([], night, full, OperatorDecisionBrief.ReportRef(Workspace, full.Slug, 1));
        var twice = OperatorWeeklyAggregates.Fold(once, night, full, OperatorDecisionBrief.ReportRef(Workspace, full.Slug, 2));
        Assert.Equal(5, twice.Single().Decisions);
        Assert.Equal(4, twice.Single().Applied);
        Assert.Equal(["magazine:workspace:ws-demo/operator-night-2026-11-27@2"], twice.Single().ReportRefs);

        // A correction that drops decisions replaces the night's earlier contribution.
        var corrected = night with { Decisions = [] };
        var correctedBrief = OperatorDecisionBrief.Render(corrected, Audience);
        var fixedWeek = OperatorWeeklyAggregates.Fold(twice, corrected, correctedBrief,
            OperatorDecisionBrief.ReportRef(Workspace, correctedBrief.Slug, 3)).Single();
        Assert.Equal(0, fixedWeek.Decisions);
        Assert.Equal(0, fixedWeek.Applied);
        Assert.Equal(correctedBrief.Items.Count, fixedWeek.OpenActions);
        Assert.Equal(correctedBrief.NoCall ? 1 : 0, fixedWeek.NoCallNights);
        Assert.Equal(["magazine:workspace:ws-demo/operator-night-2026-11-27@3"], fixedWeek.ReportRefs);
    }

    [Fact]
    public void PublishAndRecord_PublishesArticleAndFeedsTeamIssueOnceAcrossReplays()
    {
        var magazine = new MagazineStore(Path.Combine(_root, "magazine"), _clock);
        var reports = new TeamMemberReportStore(Path.Combine(_root, "reports"));
        var principal = new ServiceAccountPrincipal("sa-op", "fleet-operator", "tok", TeamMemberId: "fleet-operator");
        var input = Night();
        var brief = OperatorDecisionBrief.Render(input, Audience);

        var first = OperatorBriefEndpoints.PublishAndRecord(Workspace, input, brief, Allowed, magazine, reports, principal, End);
        var replay = OperatorBriefEndpoints.PublishAndRecord(Workspace, input, brief, Allowed, magazine, reports, principal, End);

        Assert.Equal("created", first.Outcome);
        Assert.Equal("unchanged", replay.Outcome);
        Assert.NotNull(magazine.Get(Workspace, OperatorDecisionBrief.Slug(Start)));
        var report = Assert.Single(new TeamMemberReportStore(Path.Combine(_root, "reports")).List("ws-demo"));
        Assert.Equal(["magazine:workspace:ws-demo/operator-night-2026-11-27@1"], report.ReportRefs);
        var week = Assert.Single(reports.FoldOperatorWeek("ws-demo", weeks => weeks));
        Assert.Equal(["magazine:workspace:ws-demo/operator-night-2026-11-27@1"], week.ReportRefs);
    }
}
