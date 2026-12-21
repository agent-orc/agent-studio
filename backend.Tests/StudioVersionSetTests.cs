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
    public void Delivered_skills_and_rule_enter_the_run_and_its_review_decision()
    {
        var store = Store(out var capture);
        var selection = AgentStudio.Runner.RunSkillSelector.Select("T-1", "coding", null,
            ["frontend/src/app/x.component.scss", "backend/Features/Tasks/Y.cs"]);
        capture.StartCodingRun("alpha", "T-1", "attempt", null, "codex", "gpt-6-sol", "high", selection, At,
            "brief-hash", "coding", new string('a', 40), "platform rules");
        var entries = store.RunVersions("coding:alpha:T-1:attempt");
        var skills = entries.Where(entry => entry.Kind == StudioVersionKinds.Skill).ToArray();
        var input = Assert.IsType<StudioCodingInput>(store.CodingInput("coding:alpha:T-1:attempt"));
        Assert.Equal(new string('a', 40), input.BaseCommit);
        Assert.Equal("brief-hash", input.BriefVersion);
        Assert.Equal("prompt.md", input.BriefPath);
        Assert.Equal(selection.Receipt.SelectionId, input.SkillSelectionId);
        Assert.Equal(skills, input.SkillDigests);
        Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(input).Length < 16 * 1024);
        Assert.Equal(3, skills.Length);
        Assert.All(skills, entry =>
        {
            Assert.StartsWith("sha256:", entry.Version);
            Assert.Equal("1.0.0", entry.Number);
            Assert.Equal(selection.Packages.Single(package => package.SkillId == entry.Id).Text,
                store.KeptVersion(entry.Kind, entry.Id, entry.Version)!.Content);
        });
        Assert.Equal(selection.Receipt.RoleRevision, Assert.Single(entries, entry => entry.Kind == StudioVersionKinds.AgentRole).Version);
        Assert.Equal(AgentStudio.TaskServer.Contracts.DesignReviewReferences.RulesPath,
            Assert.Single(entries, entry => entry.Kind == StudioVersionKinds.Rule).Id);
        var id = store.Create("skill-review", "alpha", "Review?", [], new(),
            new("review", At, StudioDecisionStatuses.Decided, "accept", null,
                [new StudioDecisionDecider("engine", "review", "accept", At).WithRun("coding:alpha:T-1:attempt")]))!;
        Assert.Equal(entries, store.Read(id)!.Versions);
    }

    [Fact]
    public void Coding_capture_rolls_back_the_bundle_when_a_skill_write_fails_and_can_retry()
    {
        var store = Store(out var capture);
        var selection = AgentStudio.Runner.RunSkillSelector.Select("T-1", "coding", null,
            ["frontend/src/app/x.component.scss", "backend/Features/Tasks/Y.cs"]);
        store.StartRun("initialize", [], At);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_root, ".metadata", "decision-versions.sqlite")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_skill BEFORE INSERT ON object_versions
            WHEN NEW.kind = 'skill' AND NEW.id = 'studio/dotnet'
            BEGIN SELECT RAISE(ABORT, 'test write failure'); END
            """;
        command.ExecuteNonQuery();

        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            capture.StartCodingRun("alpha", "T-1", "attempt", null, null, null, null, selection, At, "brief"));
        Assert.Empty(store.RunVersions("coding:alpha:T-1:attempt"));
        Assert.Null(store.CodingInput("coding:alpha:T-1:attempt"));
        Assert.Empty(store.KeptVersions(StudioVersionKinds.Skill, "studio/angular"));
        Assert.Empty(store.KeptVersions(StudioVersionKinds.AgentRole, "developer"));

        command.CommandText = "DROP TRIGGER reject_skill";
        command.ExecuteNonQuery();
        capture.StartCodingRun("alpha", "T-1", "attempt", null, null, null, null, selection, At.AddMinutes(1), "brief");
        var entries = store.RunVersions("coding:alpha:T-1:attempt");
        Assert.Equal(3, entries.Count(entry => entry.Kind == StudioVersionKinds.Skill));
        Assert.All(entries.Where(entry => entry.Kind == StudioVersionKinds.Skill), entry =>
            Assert.NotNull(store.KeptVersion(entry.Kind, entry.Id, entry.Version)?.Content));

        var different = AgentStudio.Runner.RunSkillSelector.Select("T-1", "coding", null, ["backend/X.cs"]);
        capture.StartCodingRun("alpha", "T-1", "attempt", null, null, null, null, different, At.AddMinutes(2), "different");
        Assert.Equal(entries, store.RunVersions("coding:alpha:T-1:attempt"));
        Assert.Equal("brief", store.CodingInput("coding:alpha:T-1:attempt")!.BriefVersion);
        Assert.Null(store.CodingInput("coding:alpha:T-1:attempt")!.BaseCommit);
        store.SetCodingBase("coding:alpha:T-1:attempt", new string('a', 40));
        store.SetCodingBase("coding:alpha:T-1:attempt", new string('b', 40));
        Assert.Equal(new string('a', 40), store.CodingInput("coding:alpha:T-1:attempt")!.BaseCommit);
    }

    [Fact]
    public void Changed_delivered_digest_is_recorded_once()
    {
        var store = Store(out var capture);
        var selection = AgentStudio.Runner.RunSkillSelector.Select("T-1", "coding", null, ["backend/X.cs"]);
        capture.DeliveredSkills(selection, At);
        var changed = selection with
        {
            Packages = selection.Packages.Select(package => package.SkillId == "studio/dotnet"
                ? package with { Text = package.Text + "\nNew guidance." } : package).ToArray(),
        };
        capture.DeliveredSkills(changed, At.AddMinutes(1));
        capture.DeliveredSkills(changed, At.AddMinutes(2));
        Assert.Equal(2, store.KeptVersions(StudioVersionKinds.Skill, "studio/dotnet").Count);
        Assert.Single(store.ChangeHistory(StudioVersionKinds.Skill, "studio/dotnet"));
    }

    [Fact]
    public void A_reverted_skill_reports_the_watched_digest_and_missing_content_can_be_filled()
    {
        var store = Store(out _);
        const string id = "studio/design";
        store.KeepVersion(StudioVersionKinds.Skill, id, "sha256:a", At, null);
        store.KeepVersion(StudioVersionKinds.Skill, id, "sha256:a", At.AddMinutes(1), "first");
        store.KeepVersion(StudioVersionKinds.Skill, id, "sha256:b", At.AddMinutes(2), "second");
        store.KeepVersion(StudioVersionKinds.Skill, id, "sha256:a", At.AddMinutes(3), "first", current: true);
        using var services = new ServiceCollection().BuildServiceProvider();
        var reader = new StudioVersionReader(services, store);
        Assert.Equal("sha256:a", reader.VersionHistory(StudioVersionKinds.Skill, id)!.Current);
        Assert.Equal("first", reader.Content(StudioVersionKinds.Skill, id, "sha256:a")!.Content);
        Assert.Equal(2, store.ChangeHistory(StudioVersionKinds.Skill, id).Count);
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
