using System.Diagnostics;
using AgentStudio.DecisionRecords;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed timestamps only order the stored versions and records.

/// <summary>
/// AGT-4976: every deliberate new version of a watched object writes exactly one decision
/// record of kind change, with before and after version, actor, reason and a short diff.
/// </summary>
public sealed class StudioChangeRecordTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("studio-changes-").FullName;
    private static readonly StudioChangeActor Owner = new(StudioChangeActorKinds.Owner, "human:owner-1", "Raised the model.");

    private StudioDecisionStore Store(out IServiceProvider provider, IDictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?> { ["TaskRepository"] = Path.Combine(_root, "studio") };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) values[key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        services.AddSingleton(new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance));
        services.AddSingleton<StudioVersionCapture>();
        services.AddSingleton(sp => new StudioDecisionStore(config, sp.GetRequiredService<ProjectRegistry>(),
            sp.GetRequiredService<StudioVersionCapture>()));
        provider = services.BuildServiceProvider();
        return provider.GetRequiredService<StudioDecisionStore>();
    }

    private static StudioChangeEntry Single(StudioDecisionStore store, string kind, string id) =>
        Assert.Single(store.ChangeHistory(kind, id));

    [Fact]
    public void A_team_member_model_change_writes_one_change_record_with_both_revisions_actor_reason_and_changed_fields()
    {
        var store = Store(out _);
        const string before = "{\"roleId\":\"quality-lead\",\"attributes\":{\"modelCategory\":\"standard\",\"autonomy\":\"ask\"}}";
        const string after = "{\"roleId\":\"quality-lead\",\"attributes\":{\"modelCategory\":\"frontier\",\"autonomy\":\"ask\"}}";
        store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:a", At, before);
        Assert.Empty(store.ChangeHistory(StudioVersionKinds.TeamMember, "prs_1"));

        store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:b", At.AddMinutes(1), after, Owner);
        // The same settings again are no new version and write nothing.
        store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:b", At.AddMinutes(2), after, Owner);

        var entry = Single(store, StudioVersionKinds.TeamMember, "prs_1");
        Assert.Equal(StudioChanges.Kind, entry.Kind);
        Assert.Equal(("1", "2"), (entry.Change!.BeforeVersion, entry.Change.AfterVersion));
        Assert.Equal((StudioChangeActorKinds.Owner, "human:owner-1"), (entry.ActorKind, entry.Actor));
        Assert.Equal("Raised the model.", entry.Reason);
        Assert.Equal(["attributes.modelCategory"], entry.Change.Diff.Fields);
        var record = store.Read(entry.DecisionId)!;
        Assert.Equal(["prs_1"], record.Places.TeamMemberIds);
        Assert.Equal("owner", Assert.Single(record.Timeline).Deciders.Single().Kind);
    }

    [Theory]
    [InlineData(StudioVersionKinds.Goal, "alpha:AGT-O1")]
    [InlineData(StudioVersionKinds.Prompt, "runner-fresh-start.md")]
    [InlineData(StudioVersionKinds.Skill, "skill:.agents/skills/operator/SKILL.md")]
    [InlineData(StudioVersionKinds.Rule, "agent-rules/no-em-dash.md")]
    [InlineData(StudioVersionKinds.OwnerPreference, "ws:prs_1")]
    [InlineData(StudioVersionKinds.Team, "ws")]
    [InlineData(StudioVersionKinds.AgentRole, "quality-lead")]
    public void Each_watched_kind_writes_one_change_record_per_new_version(string kind, string id)
    {
        var store = Store(out _);
        store.KeepVersion(kind, id, "v1", At, "first line\nsecond line\n");
        store.KeepVersion(kind, id, "v2", At.AddMinutes(1), "first line\nchanged line\n", actor: Owner);
        // A second read of the same version is no change.
        store.KeepVersion(kind, id, "v2", At.AddMinutes(2), "first line\nchanged line\n");

        var entry = Single(store, kind, id);
        Assert.Equal((kind, id, "v1", "v2"),
            (entry.Change!.ObjectKind, entry.Change.ObjectId, entry.Change.BeforeVersion, entry.Change.AfterVersion));
        Assert.Equal((1, 1), (entry.Change.Diff.LinesAdded, entry.Change.Diff.LinesRemoved));
        Assert.Equal(StudioChangeActorKinds.Owner, entry.ActorKind);
    }

    [Fact]
    public void A_new_rule_revision_first_read_by_a_run_writes_one_outside_studio_change_record()
    {
        var store = Store(out _);
        var rule = new StudioDecisionVersion(StudioVersionKinds.Rule, "agent-rules/no-em-dash.md", "sha256:r1");
        store.StartRun("run-a", [rule], At);
        store.AddRunVersions("run-b", [rule]);
        store.StartRun("run-c", [rule with { Version = "sha256:r2" }], At.AddHours(1));
        store.AddRunVersions("run-d", [rule with { Version = "sha256:r2" }]);

        var entry = Single(store, StudioVersionKinds.Rule, rule.Id);
        Assert.Equal(("sha256:r1", "sha256:r2"), (entry.Change!.BeforeVersion, entry.Change.AfterVersion));
        Assert.Equal(StudioChangeActorKinds.OutsideStudio, entry.ActorKind);
    }

    [Fact]
    public void One_agent_role_revision_used_by_two_team_members_is_one_change()
    {
        var store = Store(out _);
        store.KeepVersion(StudioVersionKinds.AgentRole, "quality-lead", "r1", At, "{\"charter\":\"a\"}");
        foreach (var _ in new[] { "prs_1", "prs_2" })
            store.KeepVersion(StudioVersionKinds.AgentRole, "quality-lead", "r2", At.AddMinutes(1), "{\"charter\":\"b\"}");

        var entry = Single(store, StudioVersionKinds.AgentRole, "quality-lead");
        Assert.Equal(StudioChangeActorKinds.OutsideStudio, entry.ActorKind);
        Assert.Equal(["charter"], entry.Change!.Diff.Fields);
    }

    [Fact]
    public void Unwatched_kinds_such_as_documents_and_assembled_instructions_write_no_change_record()
    {
        var store = Store(out _);
        foreach (var (kind, id) in new[]
        {
            (StudioVersionKinds.Document, "alpha:docs/plan.md"),
            (StudioVersionKinds.Prompt, StudioVersionCapture.TeamMemberPrompt + ":prs_1"),
            (StudioVersionKinds.Charter, "charter:quality-lead"),
        })
        {
            store.KeepVersion(kind, id, "v1", At, "a");
            store.KeepVersion(kind, id, "v2", At.AddMinutes(1), "b", actor: Owner);
            Assert.Empty(store.ChangeHistory(kind, id));
        }
        Assert.Empty(store.Changes(At.AddDays(-1), At.AddDays(1)));
    }

    [Fact]
    public void A_team_version_claimed_by_its_team_change_record_writes_no_second_record_when_read_later()
    {
        var store = Store(out _);
        store.KeepVersion(StudioVersionKinds.Team, "ws", "t1", At, "{\"members\":[]}");
        var change = new StudioTeamChange("ws", null, "edit", null, null, 0, BeforeVersion: "t1", AfterVersion: "t2");
        var step = StudioDecisionWriter.Step(StudioChanges.TeamChangeKind, At.AddMinutes(1), "apply", "Published.",
            "human:owner-1", "owner") with
        {
            TeamChange = change,
            Change = new(StudioVersionKinds.Team, "ws", "t1", "t2", "owner", "human:owner-1", StudioChangeDiff.Empty),
        };
        var id = store.Create(StudioDecisionWriter.Source("team-change", "ws", "edit"), null, "Publish team for ws",
            [], new(), step)!;

        // The fact producer reads the published team version afterwards.
        store.KeepVersion(StudioVersionKinds.Team, "ws", "t2", At.AddMinutes(2), "{\"members\":[\"prs_1\"]}");

        var entry = Single(store, StudioVersionKinds.Team, "ws");
        Assert.Equal((id, StudioChanges.TeamChangeKind), (entry.DecisionId, entry.Kind));
        Assert.Equal(id, store.ClaimedBy(StudioVersionKinds.Team, "ws", "t2"));
        Assert.Single(store.Changes(At.AddDays(-1), At.AddDays(1)));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_prompt_file_changed_by_a_commit_gets_an_outside_studio_record_with_the_commit_author_when_first_read()
    {
        var repository = Path.Combine(_root, "repo");
        var prompts = Path.Combine(repository, "prompts");
        Directory.CreateDirectory(prompts);
        Git(repository, "init", "-q");
        var file = Path.Combine(prompts, "watched.md");
        File.WriteAllText(file, "Do the work.\nReport back.\n");
        Commit(repository, "Ada Lovelace", "First prompt");
        var store = Store(out var provider, new Dictionary<string, string?>
        {
            ["PromptTemplates:RuntimePath"] = prompts,
            ["PromptTemplates:OverridePath"] = Path.Combine(_root, "overrides"),
        });
        var capture = provider.GetRequiredService<StudioVersionCapture>();
        var first = capture.Prompt("watched.md", At)!;

        File.WriteAllText(file, "Do the work carefully.\nReport back.\n");
        Commit(repository, "Grace Hopper", "Sharpen the prompt");
        // A restart or deploy reads the file again.
        provider.GetRequiredService<RuntimePromptService>().InvalidateCache("watched.md");
        var second = capture.Prompt("watched.md", At.AddHours(1))!;

        var entry = Single(store, StudioVersionKinds.Prompt, "watched.md");
        Assert.Equal((first.Version, second.Version), (entry.Change!.BeforeVersion, entry.Change.AfterVersion));
        Assert.Equal(StudioChangeActorKinds.OutsideStudio, entry.ActorKind);
        Assert.Equal("Grace Hopper", entry.Change.CommitAuthor);
        Assert.Equal((1, 1), (entry.Change.Diff.LinesAdded, entry.Change.Diff.LinesRemoved));
        Assert.Contains("Grace Hopper", entry.Reason);
    }

    [Fact]
    public void The_version_history_lists_versions_newest_first_with_their_change_records()
    {
        var store = Store(out var provider);
        store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:a", At, "{\"model\":\"a\"}");
        store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:b", At.AddHours(1), "{\"model\":\"b\"}", Owner);

        var history = new StudioVersionReader(provider, store).VersionHistory(StudioVersionKinds.TeamMember, "prs_1")!;

        Assert.Equal("2", history.Current);
        Assert.Equal(["2", "1"], history.Entries.Select(entry => entry.Version));
        Assert.Equal(["model"], history.Entries[0].Change!.Change!.Diff.Fields);
        Assert.Null(history.Entries[1].Change);
    }

    [Fact]
    public void A_prompt_reset_to_its_default_writes_a_second_record_and_the_history_marks_the_newest_row_current()
    {
        var defaults = Path.Combine(_root, "defaults");
        Directory.CreateDirectory(defaults);
        File.WriteAllText(Path.Combine(defaults, "reset.md"), "Do the work.\n");
        var store = Store(out var provider, new Dictionary<string, string?>
        {
            ["PromptTemplates:RuntimePath"] = defaults,
            ["PromptTemplates:OverridePath"] = Path.Combine(_root, "overrides"),
        });
        var capture = provider.GetRequiredService<StudioVersionCapture>();
        var prompts = provider.GetRequiredService<RuntimePromptService>();
        var shipped = capture.Prompt("reset.md", At)!.Version;

        // The same steps as the prompt override save and reset endpoints.
        capture.Prompt("reset.md", At.AddMinutes(1));
        prompts.WriteOverride("reset.md", "Do the work carefully.\n");
        var overridden = capture.Prompt("reset.md", At.AddMinutes(1), Owner)!.Version;
        capture.Prompt("reset.md", At.AddMinutes(2));
        prompts.DeleteOverride("reset.md");
        var reset = new StudioChangeActor(StudioChangeActorKinds.Owner, "human:owner-1", "Reset the prompt to its shipped default.");
        Assert.Equal(shipped, capture.Prompt("reset.md", At.AddMinutes(2), reset)!.Version);
        // A later read of the reset version is no further change.
        capture.Prompt("reset.md", At.AddMinutes(3));

        var entries = store.ChangeHistory(StudioVersionKinds.Prompt, "reset.md");
        Assert.Equal([(overridden, shipped), (shipped, overridden)],
            entries.Select(entry => (entry.Change!.BeforeVersion, entry.Change.AfterVersion)));
        Assert.Equal("Reset the prompt to its shipped default.", entries[0].Reason);
        Assert.NotEqual(entries[0].DecisionId, entries[1].DecisionId);

        var history = new StudioVersionReader(provider, store).VersionHistory(StudioVersionKinds.Prompt, "reset.md")!;
        Assert.Equal(shipped, history.Current);
        Assert.Equal(entries[0].DecisionId, history.Entries[0].Change!.DecisionId);
        Assert.Equal(shipped, history.Entries[0].Version);
        Assert.Equal([shipped, overridden, shipped], history.Entries.Select(entry => entry.Version));
        Assert.Null(history.Entries[2].Change);
    }

    [Fact]
    public void A_revert_to_a_kept_version_writes_one_record_and_an_older_version_read_again_writes_none()
    {
        var store = Store(out _);
        store.KeepVersion(StudioVersionKinds.Goal, "alpha:AGT-O1", "v1", At, "a\n");
        store.KeepVersion(StudioVersionKinds.Goal, "alpha:AGT-O1", "v2", At.AddMinutes(1), "b\n", actor: Owner);
        // A run pinned to the older version reads it again: no change.
        store.KeepVersion(StudioVersionKinds.Goal, "alpha:AGT-O1", "v1", At.AddMinutes(2), "a\n");
        Assert.Single(store.ChangeHistory(StudioVersionKinds.Goal, "alpha:AGT-O1"));

        store.KeepVersion(StudioVersionKinds.Goal, "alpha:AGT-O1", "v1", At.AddMinutes(3), "a\n", actor: Owner);
        store.KeepVersion(StudioVersionKinds.Goal, "alpha:AGT-O1", "v1", At.AddMinutes(4), "a\n", actor: Owner);
        // The next new version starts from the reverted one.
        store.KeepVersion(StudioVersionKinds.Goal, "alpha:AGT-O1", "v3", At.AddMinutes(5), "c\n", actor: Owner);

        Assert.Equal([("v1", "v3"), ("v2", "v1"), ("v1", "v2")], store.ChangeHistory(StudioVersionKinds.Goal, "alpha:AGT-O1")
            .Select(entry => (entry.Change!.BeforeVersion!, entry.Change.AfterVersion!)));
    }

    [Fact]
    public void A_run_that_changes_more_than_one_queue_batch_records_every_change_once()
    {
        var store = Store(out _);
        var rules = Enumerable.Range(1, 201)
            .Select(index => new StudioDecisionVersion(StudioVersionKinds.Rule, $"rules/{index}.md", "r1")).ToArray();
        store.StartRun("first", rules, At);
        store.StartRun("second", rules.Select(rule => rule with { Version = "r2" }), At.AddMinutes(1));

        var changes = store.Changes(At, At.AddHours(1));
        Assert.Equal(rules.Length, changes.Count);
        var restarted = Store(out _);
        restarted.DrainChanges();
        Assert.Equal(changes.Select(entry => entry.DecisionId),
            restarted.Changes(At, At.AddHours(1)).Select(entry => entry.DecisionId));
    }

    [Fact]
    public void A_change_queued_inside_a_decision_transaction_is_written_after_it_commits()
    {
        var store = Store(out _);
        store.KeepVersion(StudioVersionKinds.Prompt, "p.md", "v1", At, "a");
        var id = store.Create("outer", null, "Outer decision", [], new(),
            StudioDecisionWriter.Step("owner-choice", At, "yes", null, "human:owner-1", "owner"), link: _ =>
            {
                store.KeepVersion(StudioVersionKinds.Prompt, "p.md", "v2", At.AddMinutes(1), "b", actor: Owner);
                return true;
            });

        Assert.NotNull(store.Read(id!));
        Assert.Equal("v2", Single(store, StudioVersionKinds.Prompt, "p.md").Change!.AfterVersion);
    }

    private static void Commit(string repository, string author, string message)
    {
        Git(repository, "add", "-A");
        Git(repository, "-c", $"user.name={author}", "-c", "user.email=author@example.invalid",
            "commit", "-q", "-m", message);
    }

    private static void Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
