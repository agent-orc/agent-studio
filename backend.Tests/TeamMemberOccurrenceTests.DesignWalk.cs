using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberOccurrenceTests
{
    [Fact]
    [Trait("Category", "Guard")]
    public void Design_walk_compares_fixture_pairs_and_persists_two_proposals_and_the_full_report()
    {
        var friday = Now.Date.AddDays(4);
        var due = friday.AddHours(7);
        var id = DesignWalkCapture.Id(friday);
        var descriptor = new TeamMemberCatalogue().Find(DesignWalkCapture.Role)!.Descriptor;
        var activation = Warden() with
        {
            TeamMemberId = descriptor.Id, RoleId = descriptor.Id, Descriptor = descriptor,
            DescriptorRevision = descriptor.Revision, Scope = descriptor.Scope,
            Operations = descriptor.Operations, Allowance = descriptor.Budget,
        };
        var fixture = Path.Combine(_root, id);
        Directory.CreateDirectory(Path.Combine(fixture, "reference"));
        var references = Path.Combine(RepositoryRoot.Find(), "docs", "design", "reference");
        using var routeDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(references, "routes.json")));
        var views = routeDocument.RootElement.GetProperty("views").EnumerateArray()
            .Select(view => view.GetProperty("view").GetString()!).ToArray();
        File.WriteAllText(Path.Combine(fixture, "routes.json"), JsonSerializer.Serialize(new
        {
            width = 1440, height = 900, views = views.Select(view => new { view }),
        }));
        File.WriteAllText(Path.Combine(fixture, "rules.md"), """
            ```design-rules
            [{"id":"DR-13","kind":"soft","statement":"Fill the viewport."},
             {"id":"DR-14","kind":"soft","statement":"Totals match."},
             {"id":"DR-1","kind":"hard","statement":"No left edge."}]
            ```
            """);
        File.WriteAllText(Path.Combine(fixture, "skill.md"), "Studio design skill fixture");
        foreach (var view in views)
        foreach (var theme in DesignWalkCapture.Themes)
        {
            File.Copy(Path.Combine(references, $"{view}-{theme}.png"), Path.Combine(fixture, $"{view}-{theme}.png"));
            File.Copy(Path.Combine(references, $"{view}-{theme}.png"), Path.Combine(fixture, "reference", $"{view}-{theme}.png"));
        }
        var capture = new DesignWalkCapture(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DesignWalk:ArtifactRoot"] = _root }).Build());
        Assert.Null(capture.Read(id));
        File.WriteAllText(Path.Combine(fixture, "walk-id"), id);
        var images = Assert.IsType<DesignWalkInput>(capture.Read(id));
        Assert.Equal(72, images.Images.Count);
        Assert.Equal(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(references, "overview-light.png"))),
            images.Images[1].Base64);
        Assert.DoesNotContain("DR-1", images.SoftRules.Keys);
        Assert.Null(DesignWalkCapture.Due(friday.AddHours(6).AddMinutes(29)));
        Assert.Equal(id, DesignWalkCapture.Due(friday.AddHours(6).AddMinutes(30)));
        Assert.Null(DesignWalkCapture.Due(friday.AddDays(1).AddHours(7)));

        var scheduling = new TeamMemberSchedulingService(Path.Combine(_root, "schedule"));
        Assert.Equal(due, TeamMemberSchedulingService.NextWake("main", activation, [], Now, TimeZoneInfo.Utc)?.AtUtc);
        Assert.Empty(scheduling.Sweep("main", due.AddSeconds(-1), null, [activation], new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(),
            _ => new("ok", true, ["runner"], true)));
        var receipt = Assert.Single(scheduling.Sweep("main", due, null, [activation], new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(),
            _ => new("ok", true, ["runner"], true)));
        Assert.Contains("cadence", receipt.TriggerRefs);
        var previous = new DesignWalkReport(DesignWalkCapture.Id(friday.AddDays(-7)),
            [new("taskboard", "light", "DR-13", "Board header stops before the right edge.")],
            new Dictionary<string, int> { ["DR-13"] = 1 }, null, null);
        var walk = new DesignWalkGrounds(id, images.Views, images.SoftRules.Keys.ToArray(), "Alpha", previous);
        var prompts = new RuntimePromptService(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["PromptTemplates:OverridePath"] = _root }).Build(),
            NullLogger<RuntimePromptService>.Instance);
        var prompt = DesignWalkSession.Prompt(prompts, walk, images);
        Assert.Contains(previous.Findings[0].Region, prompt);
        Assert.EndsWith("Studio design skill (studio/design)\nStudio design skill fixture", prompt);

        var modelResponse = JsonSerializer.Deserialize<TeamMemberOccurrenceResponseV1>("""
            {"items":[],"designWalkFindings":[
                {"view":"taskboard","theme":"light","ruleId":"DR-13","region":"Board surface stops short of the right edge."},
                {"view":"taskboard","theme":"dark","ruleId":"DR-14","region":"Column total omits the last visible row."},
                {"view":"chat","theme":"light","ruleId":"DR-13","region":"Chat panel leaves a wide gutter."},
                {"view":"team","theme":"dark","ruleId":"DR-14","region":"Header count differs from the rows."}
            ]}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var malformed = modelResponse with { DesignWalkFindings = [new("taskboard", "light", "DR-1", "Hard rule.")] };
        Assert.Equal("design-walk-finding-invalid", DesignWalkSession.Prepare(malformed, walk, activation,
            [], [], [], due, true, out _));
        Assert.Null(DesignWalkSession.Prepare(modelResponse, walk, activation, [], [], [], due, true, out var output));

        var proposals = output.Items.Where(item => item.Kind == TeamMemberItemKinds.Proposal).ToArray();
        Assert.Equal(2, proposals.Length);
        Assert.DoesNotContain(proposals, item => item.Title.EndsWith("team", StringComparison.Ordinal));
        var sources = output.Items.SelectMany(item => item.Evidence).Distinct().Select(evidence =>
            new TeamMemberGroundsSourceV1(evidence.Ref, "design-walk", null, 100, evidence.Ref, true))
            .Append(new("dossier:AGT-5042", "dossier", "Alpha", 100, "Walk", false)).ToArray();
        var grounds = new TeamMemberGroundsV1(1, receipt.Key, activation.TeamMemberId, descriptor.Id, "main",
            descriptor.Revision, activation.DescriptorDigest, sources, ["cadence"])
            { ReportTemplate = DepartmentReport.Template, DesignWalk = walk };
        Assert.Null(TeamMemberOutputValidator.Validate(output, grounds, activation, [], [], [], due));

        var itemRoot = Path.Combine(_root, "items");
        var store = new TeamMemberItemStore(itemRoot);
        foreach (var draft in output.Items)
        {
            var item = store.Upsert("main", activation.TeamMemberId, descriptor.Id, receipt.Key, draft, 0, due, grounds);
            Assert.Equal(item.Id, store.Upsert("main", activation.TeamMemberId, descriptor.Id, receipt.Key, draft, 0,
                due, grounds, replaySafe: true).Id);
        }
        var board = new TeamMemberItemStore(itemRoot).List("main").Single(item => item.Title.EndsWith("taskboard", StringComparison.Ordinal));
        var evidence = Assert.IsType<DesignWalkProposalEvidence>(board.DesignWalk);
        Assert.Equal(id, evidence.TriggeredBy);
        Assert.Equal(["DR-13", "DR-14"], evidence.RuleIds);
        Assert.Equal(4, evidence.Screenshots.Count);
        Assert.All(evidence.Screenshots, path => Assert.True(File.Exists(Path.Combine(_root, path))));
        var reports = new TeamMemberReportStore(Path.Combine(_root, "reports"));
        var report = reports.SaveCompleted("main", receipt, activation, grounds, store.List("main"), [], due, response: output);
        var result = Assert.IsType<DesignWalkReport>(report.DesignWalk);
        Assert.Equal(modelResponse.DesignWalkFindings, result.Findings);
        Assert.Equal(2, result.CountsByRule["DR-13"]);
        Assert.Equal(2, result.CountsByRule["DR-14"]);
        Assert.Equal(1, result.ChangeByRule!["DR-13"]);
        Assert.Equal(previous.Id, result.PreviousWalkId);
        Assert.Equal(report.Id, reports.SaveCompleted("main", receipt, activation, grounds,
            store.List("main"), [], due, response: output).Id);
    }
}
