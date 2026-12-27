using AgentStudio.Bus;
using AgentStudio.Goals;
using AgentStudio.Integration;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4983: goals and rules for agents move from the project repository into the
/// installation data repository, are read with their data-repository file version, and are
/// written there under the acting person's name.
/// </summary>
public sealed class StudioProjectDataTests : IDisposable
{
    private const string RuleId = "check-fixtures";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "project-data-" + Guid.NewGuid().ToString("N"));
    private readonly AgentMessageBusStore _feed = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
    private readonly IConfiguration _config;
    private readonly ProjectRegistry _registry;
    private readonly TaskScannerService _scanner;
    private readonly GitService _git;
    private readonly StudioDataRepository _data;
    private readonly StudioProjectData _projectData;
    private readonly ProjectRecord _project;

    public StudioProjectDataTests()
    {
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(Storage);
        Git(Repository, "init -q -b main");
        Git(Repository, "config user.name ProjectTest");
        Git(Repository, "config user.email project@example.test");
        Git(Repository, "commit --allow-empty -qm seed");
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:Path"] = Storage,
            ["WatchPaths:0:RepositoryPath"] = Repository,
            ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(_root, "outbox"),
        }).Build();
        _scanner = new TaskScannerService(_config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config));
        _registry = new ProjectRegistry(_config, NullLogger<ProjectRegistry>.Instance);
        var project = _registry.EnsureProjectForStorage(Storage, "Project", DefaultWorkspace.Id);
        _project = _registry.SetRepositoryPath(project.Id, Repository);
        _git = new GitService(NullLogger<GitService>.Instance, _scanner, _config);
        _data = new StudioDataRepository(_config,
            [new GoalDataValidator(), new RuleDataValidator(), new GoalsAndRulesMigrationValidator()],
            new WorkspaceArtifactPushQueue(_config),
            new AgentMessageBusBridge(_feed, _config, NullLogger<AgentMessageBusBridge>.Instance), _registry, _scanner,
            NullLogger<StudioDataRepository>.Instance);
        _projectData = new StudioProjectData(_data, _registry, _scanner, _git, new ManagedRepositoryMutationService(_git),
            NullLogger<StudioProjectData>.Instance);
    }

    private string Repository => Path.Combine(_root, "repository");
    private string Storage => Path.Combine(_root, "workspace", "projects", "project");
    private string GoalKey => _project.ShortCode + "-G1";
    private string GoalPath => StudioProjectDataPaths.Goal(_project.WorkspaceId, _project.Id, GoalKey);
    private string RulePath => StudioProjectDataPaths.Rule(_project.WorkspaceId, _project.Id, RuleId);

    [Fact]
    [Trait("Category", "MachineBound")]
    public void After_migration_a_goal_and_a_rule_are_read_from_the_data_repository_with_their_file_version()
    {
        CommitLegacyFiles();

        _projectData.Maintain([_project]);

        var migration = Git(_data.Root, "rev-parse HEAD");
        Assert.Equal(migration, _data.FileVersion(GoalPath, migration));
        var goal = Assert.Single(Goals().List("Project")!.Items);
        Assert.Equal((GoalKey, migration, GoalPath), (goal.Key, goal.Revision, goal.Path));

        var rules = _projectData.Rules(_project.Id, Repository);
        var file = Assert.Single(rules.Files);
        Assert.Equal((RulePath, migration), (file.SourcePath, file.FileVersion));
        var receipt = Assert.Single(PromptRuleCatalogue.Default.Select("codex", "coding", "", rules).Receipts,
            receipt => receipt.Id == RuleId);
        Assert.Equal(("included", migration), (receipt.Decision, receipt.FileVersion));

        // The copied files are removed from the project through the managed path-scoped commit.
        Assert.Equal("", Git(Repository, $"ls-files -- docs/goals .agent-studio/prompt-rules"));
        Assert.Equal("", Git(Repository, "status --porcelain"));
        Assert.Empty(Feed());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_goal_edit_commits_to_the_data_repository_under_the_owner_and_changes_no_project_file()
    {
        CommitLegacyFiles();
        _projectData.Maintain([_project]);
        var projectHead = Git(Repository, "rev-parse HEAD");
        var goals = Goals();
        var before = goals.Get("Project", GoalKey)!;
        var owner = new StudioUser
        {
            Id = "owner-1", Username = "owner", DisplayName = "Acting Owner", Role = StudioRoles.Owner, PasswordHash = "",
        };

        var edited = goals.Set("Project", GoalKey, new SetGoalFieldsRequest
            { Title = "Goals live in the data repository", ExpectedRevision = before.Revision }, owner);

        Assert.True(edited.Success, edited.Error);
        var commit = Git(_data.Root, "rev-parse HEAD");
        Assert.Equal(commit, edited.Goal!.Revision);
        Assert.Equal("Acting Owner|owner-1@users.agent-studio.invalid", Git(_data.Root, "log -1 --format=%an|%ae"));
        Assert.Contains("Goals live in the data repository", _data.Read(GoalPath).Content);
        Assert.Equal(projectHead, Git(Repository, "rev-parse HEAD"));
        Assert.Equal("", Git(Repository, "status --porcelain --untracked-files=all"));
        Assert.Equal("stale-revision", goals.Set("Project", GoalKey,
            new SetGoalFieldsRequest { Title = "Lost", ExpectedRevision = before.Revision }, owner).ErrorCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Each_milestone_write_is_one_data_commit_and_one_history_entry()
    {
        var goals = Goals();
        var created = goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Restore", Owner = "product-manager",
        });
        Assert.True(created.Success, created.Error);
        var goal = created.Goal!;
        var key = goal.Key;
        void Write(Func<string, GoalWriteResult> apply)
        {
            var before = Git(_data.Root, "rev-parse HEAD");
            var result = apply(goal.Revision);
            Assert.True(result.Success, result.Error);
            Assert.Equal(before, Git(_data.Root, "rev-parse HEAD^"));
            Assert.Equal(goal.History.Length + 1, result.Goal!.History.Length);
            Assert.Equal("milestone", result.Goal.History[^1].Field);
            goal = result.Goal;
        }
        Write(revision => goals.AddMilestone("Project", key, new("Review", "2027-01-01", ["Proof"], revision), null));
        Write(revision => goals.CheckMilestoneCriterion("Project", key, "M1", "C1", new(true, "review:1", revision), null));
        Write(revision => goals.MoveMilestone("Project", key, "M1", new("2027-01-02", "More time", revision), null));
        Write(revision => goals.ReachMilestone("Project", key, "M1", new(revision), null));
        Write(revision => goals.AddMilestone("Project", key, new("Another", "2027-01-03", [], revision), null));
        Write(revision => goals.MissMilestone("Project", key, "M2", new("Late", revision), null));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_goal_created_before_migration_copies_the_legacy_files_first_and_writes_only_the_data_repository()
    {
        CommitLegacyFiles();
        var projectHead = Git(Repository, "rev-parse HEAD");

        var created = Goals().Create("Project", new CreateGoalRequest
            { Type = "outcome", Title = "A second goal", Owner = "product-manager" });

        Assert.True(created.Success, created.Error);
        Assert.Equal(_project.ShortCode + "-G2", created.Goal!.Key);
        Assert.NotNull(_data.Read(GoalPath).Content);
        Assert.NotNull(_data.Read(StudioProjectDataPaths.Receipt(_project.WorkspaceId, _project.Id)).Content);
        Assert.Equal(projectHead, Git(Repository, "rev-parse HEAD"));
        Assert.Equal("", Git(Repository, "status --porcelain --untracked-files=all"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_project_without_its_own_rules_uses_the_shipped_defaults()
    {
        _projectData.Maintain([_project]);

        var rules = _projectData.Rules(_project.Id, Repository);
        var selection = PromptRuleCatalogue.Default.Select("codex", "coding", "", rules);

        Assert.True(_projectData.View(_project).Migrated);
        Assert.Empty(rules.Files);
        Assert.NotEmpty(selection.Constraints);
        Assert.All(selection.Receipts, receipt => Assert.Equal("platform-default", receipt.Source));
        Assert.Contains(selection.Receipts, receipt => receipt.Id == "self-check-before-delivery" && receipt.Decision == "included");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_legacy_file_changed_after_the_copy_is_kept_and_raises_one_owner_item()
    {
        CommitLegacyFiles();
        var scope = _projectData.ScopeOf(_project);
        lock (_data.Gate) Assert.NotNull(_projectData.Migrate(scope));
        WriteRule("Run the fixture checks twice.");
        Git(Repository, "commit -qam changed-rule");

        _projectData.Maintain([_project]);
        _projectData.Maintain([_project]);

        Assert.Equal(StudioProjectDataPaths.LegacyRule(RuleId), Git(Repository, "ls-files -- docs/goals .agent-studio/prompt-rules"));
        Assert.Contains("Run the fixture checks.", _data.Read(RulePath).Content);
        var item = Assert.Single(Feed());
        Assert.Contains(StudioProjectDataPaths.LegacyRule(RuleId), item.Body);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void An_owner_rule_edit_commits_under_the_owner_and_the_next_selection_reads_its_version()
    {
        var owner = new StudioUser
        {
            Id = "owner-2", Username = "owner", DisplayName = "Rule Owner", Role = StudioRoles.Owner, PasswordHash = "",
        };

        var written = _projectData.WriteRule(_project, RuleId, new SetProjectRuleRequest(RuleText("Check the fixtures."), null),
            owner, _clock.GetUtcNow().UtcDateTime, versions: null);

        Assert.Equal(Git(_data.Root, "rev-parse HEAD"), written.Version);
        Assert.Equal("Rule Owner", Git(_data.Root, "log -1 --format=%an"));
        var stale = Assert.Throws<SecurityOperationException>(() => _projectData.WriteRule(_project, RuleId,
            new SetProjectRuleRequest(RuleText("Changed."), null), owner, _clock.GetUtcNow().UtcDateTime, versions: null));
        Assert.Equal(409, stale.Status);
        var invalid = Assert.Throws<SecurityOperationException>(() => _projectData.WriteRule(_project, RuleId,
            new SetProjectRuleRequest("No metadata.", written.Version), owner, _clock.GetUtcNow().UtcDateTime, versions: null));
        Assert.Equal(400, invalid.Status);
        var receipt = Assert.Single(PromptRuleCatalogue.Default.Select("codex", "coding", "",
            _projectData.Rules(_project.Id, Repository)).Receipts, receipt => receipt.Id == RuleId);
        Assert.Equal(written.Version, receipt.FileVersion);
    }

    private GoalService Goals()
    {
        var catalogue = new AgentStudio.Docs.WorkbenchCatalogueService(_scanner, _registry, _git, configuration: _config);
        var docs = new AgentStudio.Docs.ProjectDocsService(_scanner, _registry, NullLogger<AgentStudio.Docs.ProjectDocsService>.Instance,
            _git, catalogue);
        return new GoalService(_scanner, _registry, docs, new TeamMemberCatalogue(), _projectData, _clock);
    }

    private void CommitLegacyFiles()
    {
        var goals = Directory.CreateDirectory(Path.Combine(Repository, "docs", "goals"));
        File.WriteAllText(Path.Combine(goals.FullName, GoalKey + ".json"),
            "{\"schemaVersion\":1,\"key\":\"" + GoalKey + "\",\"type\":\"outcome\",\"title\":\"Ship goals\",\"state\":\"proposed\"," +
            "\"owner\":\"product-manager\",\"contributors\":[],\"history\":[]}\n");
        WriteRule("Run the fixture checks.");
        Git(Repository, "add -- docs .agent-studio");
        Git(Repository, "commit -qm legacy-goals-and-rules");
    }

    private void WriteRule(string body)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Repository, ".agent-studio", "prompt-rules"));
        File.WriteAllText(Path.Combine(folder.FullName, RuleId + ".md"), RuleText(body));
    }

    private static string RuleText(string body) =>
        "---\n{\"schemaVersion\":1,\"id\":\"" + RuleId + "\",\"version\":\"1.0.0\",\"heading\":\"Project check for fixtures\"," +
        "\"appliesTo\":{\"cli\":[\"*\"],\"mode\":[\"*\"]}}\n---\n" + body + "\n";

    private IReadOnlyList<AgentMessage> Feed() =>
        _feed.Query(Path.Combine(_root, "workspace"), null, new())
            .Where(message => message.Topic == "studio_data_repository_legacy_changed").ToArray();

    private static string Git(string root, string arguments)
    {
        var (output, error, code) = WorktreeRepositorySeed.RunGit(root, arguments);
        Assert.True(code == 0, error);
        return output.Trim();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
