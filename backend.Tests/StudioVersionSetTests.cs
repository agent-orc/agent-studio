using System.Net.Http.Json;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed timestamps only order the stored entries.

/// <summary>AGT-4975: how run version sets enter decision records.</summary>
public sealed class StudioVersionSetTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("studio-versions-").FullName;

    private StudioDecisionStore Store(out StudioVersionCapture capture)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        services.AddSingleton(new BuildIdentity(1, "studio", "v1", "1.0.0", new string('c', 40), false, null, "",
            new("runner", "1.0.0", "v1", new string('c', 40), ""), new("chat", "1.0.0", "v1", new string('c', 40), "")));
        services.AddSingleton<StudioVersionCapture>();
        services.AddSingleton(provider => new StudioDecisionStore(config,
            provider.GetRequiredService<ProjectRegistry>(), provider.GetRequiredService<StudioVersionCapture>()));
        var provider = services.BuildServiceProvider();
        capture = provider.GetRequiredService<StudioVersionCapture>();
        return provider.GetRequiredService<StudioDecisionStore>();
    }

    private static StudioDecisionVersion Team(string version) => new(StudioVersionKinds.Team, "ws:alpha", version);

    [Fact]
    public async Task Delivered_skills_and_rule_enter_the_coding_run_and_review_decision_and_open_by_qualified_id()
    {
        var store = Store(out var capture);
        var selected = RunSkillSelector.Select("T-1", "coding", null, ["frontend/src/component.scss", "backend/Thing.cs"]);
        var design = selected.Packages.Single(package => package.SkillId == "studio/design");
        Assert.NotNull(design.RuleSource);
        var run = StudioRunIds.Coding("alpha", "T-1", "attempt");
        capture.StartCodingRun("alpha", "T-1", "attempt", null, null, null, null, selected, At);
        capture.StartCodingRun("alpha", "T-1", "attempt", null, null, null, null,
            RunSkillSelector.Select("T-1", "coding", null, []), At.AddMinutes(1));

        var versions = store.RunVersions(run);
        var skills = versions.Where(entry => entry.Kind == StudioVersionKinds.Skill).ToArray();
        Assert.Equal(3, skills.Length);
        Assert.All(skills, entry =>
        {
            var package = selected.Packages.Single(package => package.SkillId == entry.Id);
            var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(package.Text!)));
            Assert.Equal("sha256:" + expected, entry.Version);
            Assert.Equal("1.0.0", entry.Number);
        });
        Assert.Equal(StudioVersionIdentity.AgentRole("developer", selected.Receipt.RoleRevision),
            Assert.Single(versions, entry => entry.Kind == StudioVersionKinds.AgentRole));
        var rule = Assert.Single(versions, entry => entry.Kind == StudioVersionKinds.Rule);
        Assert.Equal((DesignReviewReferences.RulesPath, design.RuleSource.Commit), (rule.Id, rule.Version));
        Assert.Matches("^[0-9a-f]{40,64}$", rule.Version);
        Assert.Equal(design.RuleSource.Text, store.KeptVersion(rule.Kind, rule.Id, rule.Version)?.Content);

        capture.StartVisualReview("alpha", "T-1", "review-attempt", null, null, null, null, design.RuleSource, At);
        var visual = StudioRunIds.VisualReview("alpha", "T-1", "review-attempt");
        Assert.Equal(rule, Assert.Single(store.RunVersions(visual), entry => entry.Kind == StudioVersionKinds.Rule));
        ReviewDecisionLog.Append(_root, new(At, "T-1", "alpha", ReviewDecisionKind.AcceptAsDone, "Passed", "Review the delivery.", "", "")
        {
            CodingVersionRun = run,
            VisualVersionRun = visual,
        }, store);
        var journal = Assert.Single(ReviewDecisionLog.ReadAll(_root, "alpha"));
        var decision = store.Read(journal.DecisionId!)!;
        Assert.Equal(run, Assert.Single(decision.Deciders).RunId);
        Assert.Equal(versions.ToArray(), decision.Versions.ToArray());
        Assert.Equal(versions.ToArray(), store.RunVersions(run).ToArray());
        Assert.NotEmpty(Assert.Single(decision.Deciders).ReadSources!);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new ProjectRegistry(builder.Configuration, NullLogger<ProjectRegistry>.Instance));
        builder.Services.AddSingleton<StudioVersionReader>();
        await using var app = builder.Build();
        app.MapStudioVersionEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var designVersion = skills.Single(entry => entry.Id == design.SkillId);
        var kept = await client.GetFromJsonAsync<StudioVersionContent>($"/api/versions/skill/studio/design/{designVersion.Version}");
        Assert.True(kept?.Retained);
        Assert.Equal(design.Text, kept!.Content);
        var encoded = await client.GetFromJsonAsync<StudioVersionContent>(
            $"/api/versions/skill/studio/design/{Uri.EscapeDataString(designVersion.Version)}");
        Assert.Equal(kept, encoded);
    }

    [Fact]
    public void Reference_changes_create_one_skill_change_and_the_original_text_stays_readable()
    {
        var store = Store(out var capture);
        var selected = RunSkillSelector.Select("T-1", "coding", null, ["backend/Thing.cs"]);
        var dotnet = selected.Packages.Single(package => package.SkillId == "studio/dotnet");
        RunSkillSelection WithReference(string reference) => selected with
        {
            Packages = selected.Packages.Select(package => package == dotnet
                ? dotnet with { Text = RunSkillSelector.AppendDeliveryFiles(dotnet.Text!, ["references/project.md"], _ => reference) }
                : package).ToArray(),
        };
        capture.StartCodingRun("alpha", "T-1", "first", null, null, null, null, WithReference("First text"), At);
        capture.StartCodingRun("alpha", "T-1", "second", null, null, null, null, WithReference("New text"), At.AddMinutes(1));
        capture.StartCodingRun("alpha", "T-1", "third", null, null, null, null, WithReference("New text"), At.AddMinutes(2));
        var first = store.RunVersions(StudioRunIds.Coding("alpha", "T-1", "first"))
            .Single(entry => entry.Kind == StudioVersionKinds.Skill);
        var second = store.RunVersions(StudioRunIds.Coding("alpha", "T-1", "second"))
            .Single(entry => entry.Kind == StudioVersionKinds.Skill);
        var change = Assert.Single(store.ChangeHistory(StudioVersionKinds.Skill, dotnet.SkillId)).Change;
        Assert.Equal((first.Version, second.Version), (change!.BeforeVersion, change.AfterVersion));
        Assert.EndsWith("## Skill reference: references/project.md\n\nFirst text",
            store.KeptVersion(first.Kind, first.Id, first.Version)?.Content);
    }

    [Fact]
    public void A_restarted_run_keeps_its_first_capture_and_a_decision_takes_only_that_team_version()
    {
        var store = Store(out _);
        store.StartRun("team-member:ws:one", [Team("t1"), new(StudioVersionKinds.Prompt, "p", "v1")], At);
        store.StartRun("team-member:ws:one", [Team("t2")], At.AddMinutes(1));

        var step = new StudioDecisionStep("recommendation", At, StudioDecisionStatuses.Open, "track", null,
            [new StudioDecisionDecider("team-member", "member", "track", At).WithRun("team-member:ws:one")
                .WithSources([new("document", "doc:1", "sha256:aa")]) with { Model = "gpt-6-sol", ThinkingLevel = "high" }]);
        var id = store.Create("version-single", "alpha", "Which?", [], new(), step)!;

        var record = store.Read(id)!;
        Assert.Equal("t1", Assert.Single(record.Versions, entry => entry.Kind == StudioVersionKinds.Team).Version);
        Assert.Contains(new StudioDecisionVersion(StudioVersionKinds.Document, "doc:1", "sha256:aa"), record.Versions);
        Assert.Contains(new StudioDecisionVersion(StudioVersionKinds.Model, "gpt-6-sol", "gpt-6-sol:high"), record.Versions);
        // The run's own set holds what it read and used, before the decision consumed it.
        Assert.Equal(record.Versions.Where(entry => entry.Kind != StudioVersionKinds.Platform).ToArray(),
            store.RunVersions("team-member:ws:one").ToArray());
    }

    [Fact]
    public void A_decision_of_several_runs_keeps_every_team_version_they_captured()
    {
        var store = Store(out _);
        store.StartRun("run-a", [Team("t1")], At);
        store.StartRun("run-b", [Team("t2")], At.AddHours(1));
        var id = store.Create("version-multi", "alpha", "Which?", [], new(),
            new("first", At, StudioDecisionStatuses.Open, "a", null,
                [new StudioDecisionDecider("team-member", "a", "a", At).WithRun("run-a")]))!;
        Assert.True(store.Append(id, "second", new("second", At.AddHours(2), StudioDecisionStatuses.Decided, "b", null,
            [new StudioDecisionDecider("team-member", "b", "b", At).WithRun("run-b")])));

        var teams = store.Read(id)!.Versions.Where(entry => entry.Kind == StudioVersionKinds.Team).ToArray();
        Assert.Equal([Team("t1"), Team("t2")], teams);
    }

    [Fact]
    public void An_owner_decision_takes_the_platform_at_the_owner_action()
    {
        var store = Store(out var capture);
        var id = store.Create("version-owner", null, "Which?", [], new(),
            StudioDecisionWriter.Step("owner-choice", At, "yes", "Because.", "human:owner", "owner"))!;

        var platform = Assert.Single(store.Read(id)!.Versions);
        Assert.Equal(capture.Platform(), platform);
        Assert.Equal(new string('c', 40), platform.Version);
    }

    [Fact]
    public void Database_settings_get_a_new_revision_only_when_they_change_and_keep_the_old_ones()
    {
        var store = Store(out _);
        Assert.Equal(1, store.Revision(StudioVersionKinds.TeamMember, "pi_1", "sha256:a", At, "{\"model\":\"a\"}"));
        Assert.Equal(1, store.Revision(StudioVersionKinds.TeamMember, "pi_1", "sha256:a", At.AddMinutes(1), "{\"model\":\"a\"}"));
        Assert.Equal(2, store.Revision(StudioVersionKinds.TeamMember, "pi_1", "sha256:b", At.AddMinutes(2), "{\"model\":\"b\"}"));

        Assert.Equal("{\"model\":\"a\"}", store.KeptVersion(StudioVersionKinds.TeamMember, "pi_1", "1")!.Content);
        Assert.Equal([1, 2], store.KeptVersions(StudioVersionKinds.TeamMember, "pi_1").Select(row => row.Number));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
