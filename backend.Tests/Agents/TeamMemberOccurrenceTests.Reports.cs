using AgentStudio.TeamMembers;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberOccurrenceTests
{
    [Fact]
    public void Exhausted_allowance_has_stub_and_model_free_fact_at_floor()
    {
        var activation = Warden();
        var receipt = new TeamMemberOccurrenceReceipt("key", "main", activation.TeamMemberId,
            activation.RoleId!, activation.DescriptorRevision, Now, Now,
            TeamMemberOccurrenceStates.Waiting, "team-member-allowance-exhausted",
            ["backup:backup-missing"], null)
        {
            NoCalls = [new TeamMemberNoCallAttempt(Now, "team-member-allowance-exhausted")],
            FactFloors = new Dictionary<string, int> { ["backup:backup-missing"] = 90 },
        };
        var drafts = TeamMemberOccurrenceService.RefusalDrafts(receipt, activation.Descriptor);

        Assert.Equal(2, drafts.Count);
        Assert.Equal(TeamMemberItemKinds.ReportLine, drafts[0].Draft.Kind);
        Assert.Equal(TeamMemberItemKinds.Finding, drafts[1].Draft.Kind);
        Assert.True(drafts[1].Floor >= 70);
        Assert.Contains("No model call", drafts[0].Draft.Body);
        var item = new TeamMemberItemStore(_root).Upsert("main", activation.TeamMemberId, activation.RoleId!,
            receipt.Key, drafts[1].Draft, drafts[1].Floor, Now);
        Assert.True(item.Importance >= 90);
        var reports = new TeamMemberReportStore(_root);
        var report = reports.SaveStub("main", receipt, activation.Descriptor,
            new TeamMemberItemStore(_root).List("main"), [receipt], Now);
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
              {"id":"prp_wait","teamMemberId":"operations-warden","roleId":"operations-warden",
               "occurrenceKey":"same","template":"ops-v1","state":"stub","reason":"workspace-quota-warning",
               "publishedAtUtc":"2026-11-09T06:00:00Z",
               "openItems":[{"itemId":"pit_prior","title":"Prior finding","importance":80}],
               "sourcesRead":[],"sourcesMissing":["cadence"],"tokensUsed":100,"sessionsUsed":1},
              {"id":"prp_previous","teamMemberId":"operations-warden","roleId":"operations-warden",
               "occurrenceKey":"previous","template":"ops-v1","state":"published","reason":"completed",
               "publishedAtUtc":"2026-11-09T05:00:00Z",
               "openItems":[],"sourcesRead":["prior"],"sourcesMissing":[],"tokensUsed":100,"sessionsUsed":1}
            ]
            """);
        var store = new TeamMemberReportStore(_root);
        var legacy = store.List("main");
        Assert.Equal("Prior finding", Assert.Single(legacy[0].OpenItems).Title);
        Assert.Null(legacy[0].OpenItems[0].Body);
        Assert.Empty(legacy[0].Coverage);
        var activation = Warden();
        var receipt = new TeamMemberOccurrenceReceipt("same", "main", activation.TeamMemberId, activation.RoleId!,
            activation.DescriptorRevision, Now, Now, TeamMemberOccurrenceStates.Completed, null, [], "runner", 50);
        var grounds = new TeamMemberGroundsV1(1, receipt.Key, activation.TeamMemberId, activation.RoleId!, "main",
            activation.DescriptorRevision, activation.DescriptorDigest, [], []);
        var completed = store.SaveCompleted("main", receipt, activation, grounds, [], [], Now);
        Assert.Equal("published", completed.State);
        Assert.Equal(50, completed.TokensUsed);
        Assert.Equal("prp_previous", store.SaveCompleted("main", receipt with { Key = "previous" },
            activation, grounds, [], [], Now).Id);
        var restarted = new TeamMemberReportStore(_root);
        Assert.Equal(["prp_wait", "prp_previous", completed.Id], restarted.List("main").Select(r => r.Id));
        Assert.Equal(100, restarted.List("main")[0].TokensUsed);
        Assert.Equal(["prior"], restarted.List("main")[1].SourcesRead);
        Assert.Equal(completed.Id, restarted.SaveCompleted("main", receipt, activation, grounds, [], [], Now).Id);
        var sheet = TeamMemberStatsProjection.Build(activation, [], [receipt], restarted.List("main"), Now);
        Assert.All(sheet.Windows, window =>
            Assert.Equal((1, 1), (window.Punctuality.Numerator, window.Punctuality.Denominator)));
    }

    [Fact]
    public void Every_starter_report_has_two_shadow_periods_with_explicit_coverage()
    {
        var catalogue = new TeamMemberCatalogue();
        var store = new TeamMemberReportStore(_root);
        foreach (var descriptor in catalogue.Entries.Select(e => e.Descriptor)
                     .Where(d => (d.Kind is TeamMemberKinds.TeamMember or TeamMemberKinds.Presenter)
                         && d.Operations.Contains("team-member.report.publish") && d.Id != "operations-warden"))
        {
            var template = TeamMemberReportTemplates.Find(descriptor.Report.Template)!;
            var activation = Warden() with { TeamMemberId = "prs_" + descriptor.Id,
                RoleId = descriptor.Id, Descriptor = descriptor, State = TeamMemberStates.Shadow,
                ShadowUntil = Now.AddDays(15), Scope = descriptor.Scope,
                Operations = descriptor.Operations, Attributes = descriptor.Attributes,
                Allowance = descriptor.Budget, DescriptorRevision = descriptor.Revision,
                DescriptorDigest = TeamMemberDescriptorDigest.Compute(descriptor) };
            for (var week = 0; week < 2; week++)
            {
                var at = Now.AddDays(week * 7);
                var department = template.Id == DepartmentReport.Template;
                var project = FleetOperatorPolicy.Is(activation) ? "alpha" : null;
                var area = FleetOperatorPolicy.Is(activation) ? FleetOperatorPolicy.Acceptance : null;
                var summary = department ? "One scoped observation" : template.Anchors[0] + " observed";
                var source = new TeamMemberGroundsSourceV1("source:" + descriptor.Id + ":" + week,
                    department ? "measurement" : template.SourceKinds[0], project, 100, summary, true) { Area = area };
                var grounds = new TeamMemberGroundsV1(1, "occ:" + descriptor.Id + ":" + week,
                    activation.TeamMemberId, descriptor.Id, "main", descriptor.Revision,
                    activation.DescriptorDigest, [source], []);
                var line = new TeamMemberItemDraftV1(TeamMemberItemKinds.ReportLine,
                    "Shadow coverage", summary, project,
                    [new TeamMemberEvidenceV1(source.Ref, true)], 2, 2, 0.7,
                    descriptor.Id + ":" + week, Area: area);
                var response = new TeamMemberOccurrenceResponseV1([line]);
                if (department)
                    response = response with { Status = "watch", StatusReason = "One source is still under observation.",
                        Figures = [new("First figure", 1, "observations", source.Ref),
                            new("Second figure", 2, "observations", source.Ref), new("Third figure", 3, "observations", source.Ref)] };
                Assert.Null(TeamMemberOutputValidator.Validate(response, grounds, activation,
                    [], [], [], at));
                var receipt = new TeamMemberOccurrenceReceipt(grounds.OccurrenceKey, "main", activation.TeamMemberId,
                    descriptor.Id, descriptor.Revision, at, at, TeamMemberOccurrenceStates.Completed,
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
            Assert.Equal(2, store.List("main").Count(r => r.TeamMemberId == activation.TeamMemberId));
        }
    }
}
