using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Instructions;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Runtime;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// Captures the versions a run knows when it starts (AGT-4975, Do steps 1 and 2). Every
/// identity comes from <see cref="StudioVersionIdentity"/>. A source that cannot be read
/// leaves its entry out; capture never stops a run.
/// </summary>
public sealed class StudioVersionCapture(IServiceProvider services)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string TeamMemberPrompt = "team-member-occurrence";

    private StudioDecisionStore? Store => services.GetService<StudioDecisionStore>();

    /// <summary>
    /// The team version current at the owner's action, and the platform. Owner decisions are
    /// also written from read requests and request filters, so this path never starts Git: it
    /// matches the published snapshot held in memory against kept team versions, which run
    /// captures and the fact producer record.
    /// </summary>
    internal IReadOnlyList<StudioDecisionVersion> Owner(string? project)
    {
        var teams = new List<StudioDecisionVersion>();
        if (ScopeOf(project) is { } scope && Store is { } store
            && services.GetService<StudioDataRepository>()?.Published is { CommitSha: not null } snapshot)
            foreach (var team in scope.ProjectId is null ? [scope] : new[] { scope.Workspace, scope })
                if (snapshot.Files.TryGetValue(team.Path, out var content)
                    && store.KeptVersions(StudioVersionKinds.Team, StudioVersionIdentity.TeamId(team))
                        .LastOrDefault(row => row.Content == content) is { } kept)
                    teams.Add(new(StudioVersionKinds.Team, kept.Id, kept.Version));
        return StudioVersionIdentity.Union(teams, Platform() is { } platform ? [platform] : []);
    }

    /// <summary>The run set of an engine, review or coding run: team, prompt, model and platform.</summary>
    internal IReadOnlyList<StudioDecisionVersion> Run(string? project, string? promptTemplate, string? provider,
        string? model, string? thinking, DateTime at) => StudioVersionIdentity.Union(
            Teams(project),
            promptTemplate is null ? null : Prompt(promptTemplate, at) is { } prompt ? [prompt] : null,
            model is { Length: > 0 } ? [StudioVersionIdentity.Model(provider, model, thinking)] : null,
            Platform() is { } platform ? [platform] : null);

    internal void StartCodingRun(string project, string job, string attempt, string? template, string? cli,
        string? model, string? thinking, RunSkillSelection? selection, DateTime at)
    {
        if (Store is not { } store) return;
        var run = StudioRunIds.Coding(project, job, attempt);
        if (store.RunVersions(run).Count > 0) return;
        var entries = new List<StudioDecisionVersion>();
        if (selection is not null)
        {
            var receipt = selection.Receipt;
            if (selection.RoleDescriptor is { } descriptor)
                store.KeepVersion(StudioVersionKinds.AgentRole, receipt.RoleId, receipt.RoleRevision, at, descriptor);
            entries.Add(StudioVersionIdentity.AgentRole(receipt.RoleId, receipt.RoleRevision));
            entries.AddRange(DeliveredSkills(store, selection, receipt.Candidates
                .Where(candidate => candidate.Reason == RunSkillSelection.Included), at));
        }
        store.StartRun(run, StudioVersionIdentity.Union(Run(project, template, cli, model, thinking, at), entries), at);
    }

    internal void ExtendCodingRun(string project, string job, RunSkillSelection selection,
        IEnumerable<RunSkillCandidate> added)
    {
        if (Store is not { } store) return;
        var at = DateTime.UtcNow;
        store.AddRunVersions(StudioRunIds.Coding(project, job, selection.Receipt.AttemptId),
            DeliveredSkills(store, selection, added.Where(candidate => candidate.Reason == RunSkillSelection.Extension), at));
    }

    private static IReadOnlyList<StudioDecisionVersion> DeliveredSkills(StudioDecisionStore store,
        RunSkillSelection selection, IEnumerable<RunSkillCandidate> delivered, DateTime at)
    {
        var entries = new List<StudioDecisionVersion>();
        foreach (var candidate in delivered)
        {
            var package = selection.Packages.Single(item => item.SkillId == candidate.SkillId);
            if (package.Text is not { } text) continue;
            var digest = RunSkillSelector.ContentVersion(text);
            store.KeepVersion(StudioVersionKinds.Skill, package.SkillId, digest, at, text);
            entries.Add(new(StudioVersionKinds.Skill, package.SkillId, digest) { Number = candidate.Version });
            if (package.RuleSource is { } source)
                entries.Add(KeepDesignRule(store, source, at));
        }
        return entries;
    }

    private static StudioDecisionVersion KeepDesignRule(StudioDecisionStore store, RunSkillRuleSource source, DateTime at)
    {
        store.KeepVersion(StudioVersionKinds.Rule, source.Path, source.Commit, at, source.Text);
        return new(StudioVersionKinds.Rule, source.Path, source.Commit);
    }

    internal RunSkillRuleSource? DesignRuleSource(string? repository, string? revision = null)
    {
        if (repository is null || services.GetService<AgentStudio.Git.GitService>() is not { } git
            || (revision ?? git.ReadHeadShaAt(repository)) is not { } sha) return null;
        var path = DesignReviewReferences.RulesPath;
        if (git.ReadFilesAtRevision(repository, sha, [path]).Files.GetValueOrDefault(path) is not { } text)
            return null;
        var commit = git.GetFileHistory(repository, path, limit: 1, atRef: sha).FirstOrDefault()?.Sha;
        if (commit is not null && commit != sha
            && git.ReadFilesAtRevision(repository, commit, [path]).Files.GetValueOrDefault(path) != text)
            commit = sha; // A merge can introduce file content outside the non-merge history.
        return new(path, commit ?? sha, text);
    }

    internal void StartVisualReview(string project, string job, string attempt, string? template, string? cli,
        string? model, string? thinking, RunSkillRuleSource source, DateTime at)
    {
        if (Store is not { } store) return;
        var run = StudioRunIds.VisualReview(project, job, attempt);
        if (store.RunVersions(run).Count > 0) return;
        var rule = KeepDesignRule(store, source, at);
        store.StartRun(run, StudioVersionIdentity.Union(Run(project, template, cli, model, thinking, at), [rule]), at);
    }

    internal StudioDecisionVersion? Platform()
    {
        try
        {
            return services.GetService<BuildIdentity>() is { Commit.Length: > 0 } build
                ? StudioVersionIdentity.Platform(build.Commit) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            SilentCatch.Warn(ex, "Version capture could not read the build identity.");
            return null;
        }
    }

    /// <summary>The workspace team and, for a project, the project team, at their file commits.</summary>
    internal IReadOnlyList<StudioDecisionVersion> Teams(string? project) =>
        ScopeOf(project) is { } scope ? Teams(scope) : [];

    private TeamScope? ScopeOf(string? project)
    {
        var record = project is null ? null : services.GetService<ProjectRegistry>()?.FindByIdOrDisplayName(project);
        var workspace = record?.WorkspaceId ?? (project is null
            ? services.GetService<WorkspaceRegistry>()?.List() is { Count: 1 } scopes ? scopes[0].Id : null : null);
        return workspace is null ? null : new TeamScope(workspace, record?.Id);
    }

    internal IReadOnlyList<StudioDecisionVersion> Teams(TeamScope scope) =>
        DataFiles((scope.ProjectId is null ? [scope] : new[] { scope.Workspace, scope })
            .Select(team => (StudioVersionKinds.Team, StudioVersionIdentity.TeamId(team), team.Path)).ToArray());

    internal StudioDecisionVersion? OwnerPreference(string workspace, string instance, StudioChangeActor? actor = null) =>
        DataFiles([(StudioVersionKinds.OwnerPreference, workspace + ":" + instance,
            TeamMemberNotesData.WorkspacePreferences(workspace, instance))], actor).FirstOrDefault();

    /// <summary>
    /// Data repository files at the commit of the file. The content, sequential number and
    /// date of each captured version are kept, so the version API reads stored facts and
    /// never starts Git on a read request. Inside a read request only kept versions match.
    /// </summary>
    private IReadOnlyList<StudioDecisionVersion> DataFiles(IReadOnlyList<(string Kind, string Id, string Path)> files,
        StudioChangeActor? actor = null)
    {
        if (services.GetService<StudioDataRepository>() is not { Exists: true } data) return [];
        try
        {
            var reading = AgentStudio.Git.GitReadRequestGuard.Current is not null;
            var snapshot = reading ? data.Published : data.ReadSnapshot(false);
            if (snapshot?.CommitSha is not { } sha) return [];
            var entries = new List<StudioDecisionVersion>();
            foreach (var (kind, id, path) in files)
            {
                if (!snapshot.Files.TryGetValue(path, out var content)) continue;
                if (reading)
                {
                    if (Store?.KeptVersions(kind, id).LastOrDefault(row => row.Content == content) is { } kept)
                        entries.Add(new(kind, id, kept.Version));
                    continue;
                }
                var version = data.FileVersion(path, sha);
                KeepDataFile(data, kind, id, path, version, content, actor);
                entries.Add(new(kind, id, version));
            }
            return entries;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or SqliteException)
        {
            SilentCatch.Warn(ex, "Version capture could not read the Studio data repository.");
            return [];
        }
    }

    private void KeepDataFile(StudioDataRepository data, string kind, string id, string path, string version, string content,
        StudioChangeActor? actor)
    {
        if (Store is not { } store || store.KeptVersion(kind, id, version) is not null) return;
        // The number counts the file's commits up to this version on the published branch.
        var history = StudioDataGit.Run(data.Root, ["--literal-pathspecs", "log", "--format=%cI%x1f%aN", version, "--", path])
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var newest = history.Length > 0 ? history[0].Split('\u001f') : [];
        var at = newest.Length > 0
            ? DateTimeOffset.Parse(newest[0], System.Globalization.CultureInfo.InvariantCulture).UtcDateTime : DateTime.UtcNow;
        // A hand edit or another tool's commit names its author (AGT-4976).
        store.KeepVersion(kind, id, version, at, content, history.Length,
            actor ?? StudioChangeActor.Outside(newest.Length > 1 ? newest[1] : null));
    }

    /// <summary>
    /// The fact producer: records the current version of every team, owner preference, goal and
    /// rule file of a published data snapshot, so "today" on the decision page reads stored facts.
    /// </summary>
    internal void KeepDataSnapshot()
    {
        if (services.GetService<StudioDataRepository>() is not { Exists: true } data) return;
        var files = data.ReadSnapshot(false).Files.Keys.Select(path => path.Split('/') switch
        {
            ["workspaces", var workspace, "members", var instance, "owner-preferences.md"] =>
                (StudioVersionKinds.OwnerPreference, workspace + ":" + instance, path),
            // AGT-4983: goals and rules for agents are data repository files; a rule's id is its path.
            ["workspaces", _, "projects", var project, "goals", _] when StudioProjectDataPaths.GoalKey(path) is { } key =>
                (StudioVersionKinds.Goal, project + ":" + key, path),
            ["workspaces", _, "projects", _, "rules", _] when StudioProjectDataPaths.RuleId(path) is not null =>
                (StudioVersionKinds.Rule, path, path),
            _ when TeamScope.FromPath(path) is { } scope && path.EndsWith("/team.json", StringComparison.Ordinal) =>
                (StudioVersionKinds.Team, StudioVersionIdentity.TeamId(scope), path),
            _ => default,
        }).Where(file => file.Item1 is not null).ToArray();
        DataFiles(files);
    }

    /// <summary>
    /// AGT-4976 detection: keeps the current version of every agent role descriptor, runtime
    /// prompt and skill, so a commit or deploy that ships a new one is recorded when the fact
    /// producer first reads it, even before a run uses it.
    /// </summary>
    internal void KeepWatched()
    {
        var at = DateTime.UtcNow;
        var history = services.GetService<InstructionHistoryService>()?.Current;
        if (services.GetService<TeamMemberCatalogue>() is { } catalogue)
            foreach (var entry in catalogue.Entries)
            {
                var role = entry.Descriptor.Id;
                if (Store?.IsCurrentVersion(StudioVersionKinds.AgentRole, role, entry.Descriptor.Revision) is true) continue;
                Keep(StudioVersionKinds.AgentRole, role, entry.Descriptor.Revision, at,
                    JsonSerializer.Serialize(entry.Descriptor, Json),
                    StudioChangeActor.Outside(history?.For(CharterPath(role)).FirstOrDefault()?.Author), current: true);
            }
        if (services.GetService<RuntimePromptService>() is { } prompts)
            foreach (var name in prompts.EnumerateTemplateNames())
                Prompt(name, at);
        if (Store is { } store)
            foreach (var (package, _) in RunSkillSelector.ReadPackages())
            {
                if (package.Text is not { } text) continue;
                var digest = RunSkillSelector.ContentVersion(text);
                if (!store.IsCurrentVersion(StudioVersionKinds.Skill, package.SkillId, digest))
                    store.KeepVersion(StudioVersionKinds.Skill, package.SkillId, digest, at, text, current: true);
            }
        foreach (var path in history?.Paths.Keys ?? [])
            if (path.StartsWith(".agents/skills/", StringComparison.Ordinal) && path.EndsWith("/SKILL.md", StringComparison.Ordinal)
                && !RunSkillSelector.IsPackagedSkillPath(path)
                || path.StartsWith("docs/system/cli/skills/", StringComparison.Ordinal))
                Instruction(StudioVersionKinds.Skill, InstructionIds.File(InstructionTypes.Skill, path), path);
    }

    /// <summary>The effective prompt version, as runs store it; its content stays readable.</summary>
    internal StudioDecisionVersion? Prompt(string template, DateTime at, StudioChangeActor? actor = null)
    {
        if (services.GetService<RuntimePromptService>() is not { } prompts
            || prompts.TryGetEffective(template) is not { } prompt) return null;
        var version = StudioVersionIdentity.Prompt(template, prompt.Version);
        if (actor is null && Store is { } store)
        {
            // The current version needs no second write unless a Studio save names its actor; a
            // kept older version that is effective again (a revert) is a change.
            if (store.IsCurrentVersion(StudioVersionKinds.Prompt, template, prompt.Version)) return version;
            // A version first read outside a Studio save came by commit, hand edit or deploy (AGT-4976).
            // Only a newer version of a kept prompt asks Git for the author.
            if (store.KeptVersions(StudioVersionKinds.Prompt, template).Count > 0 && AgentStudio.Git.GitReadRequestGuard.Current is null)
                actor = StudioChangeActor.Outside(CommitAuthor(prompts.TryGetEffectivePath(template)));
        }
        Keep(StudioVersionKinds.Prompt, template, prompt.Version, at, prompt.Content, actor, current: true);
        return version;
    }

    /// <summary>The author of the newest commit of a file, when the file is in a Git checkout.</summary>
    internal static string? CommitAuthor(string? path)
    {
        if (path is null || Path.GetDirectoryName(path) is not { } directory || !Directory.Exists(directory)) return null;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var argument in new[] { "log", "-1", "--format=%aN", "--", Path.GetFileName(path) })
                start.ArgumentList.Add(argument);
            var result = AgentStudio.Git.GitProcessBoundary.Run(start, timeout: TimeSpan.FromSeconds(5));
            return result.Success && result.StandardOutput.Trim() is { Length: > 0 } author ? author : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            SilentCatch.Warn(ex, "Version capture could not read the commit author of a file.");
            return null;
        }
    }

    /// <summary>A prompt assembled in code: its version is the digest of the instructions given.</summary>
    internal StudioDecisionVersion AssembledPrompt(string name, string instructions, DateTime at)
    {
        var version = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(instructions)));
        Keep(StudioVersionKinds.Prompt, name, version, at, instructions);
        return StudioVersionIdentity.Prompt(name, version);
    }

    /// <summary>
    /// The commit of an instruction file as the instructions catalog resolves it. Its content
    /// at that commit is kept once, outside read requests.
    /// </summary>
    internal StudioDecisionVersion? Instruction(string kind, string catalogId, string path)
    {
        var commits = services.GetService<InstructionHistoryService>()?.Read().Snapshot?.For(path) ?? [];
        if (commits.FirstOrDefault() is not { } commit) return null;
        if (Store is { } store && AgentStudio.Git.GitReadRequestGuard.Current is null
            && store.KeptVersion(kind, catalogId, commit.Sha) is null)
            try
            {
                var root = InstructionRepository.Root(services.GetRequiredService<IConfiguration>());
                var files = AgentStudio.Git.GitService.ReadTextFilesAtRevision(root, commit.Sha, [path]);
                if (files.Failure is null && files.Files.GetValueOrDefault(path) is { } content)
                    store.KeepVersion(kind, catalogId, commit.Sha, commit.CommittedAt.UtcDateTime, content, commits.Count,
                        StudioChangeActor.Outside(commit.Author));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or SqliteException)
            {
                SilentCatch.Warn(ex, "Version capture could not keep an instruction file.");
            }
        return StudioVersionIdentity.Instruction(kind, catalogId, commit.Sha);
    }

    internal static string CharterPath(string roleId) =>
        $"backend/Policies/team-members/{roleId}{TeamMemberCatalogue.ResourceSuffix}";

    /// <summary>
    /// What a team member run knows when it starts: its team, its own settings revision,
    /// agent role, charter, owner preferences, goals, prompt and the templates rendered into it,
    /// model and platform.
    /// </summary>
    internal IReadOnlyList<StudioDecisionVersion> TeamMemberRun(string workspace, TeamMemberActivationV1 activation,
        string? provider, string model, string? thinking, string instructions,
        IReadOnlyList<TeamMemberGoalGround>? goals, IEnumerable<StudioDecisionSource> reads, DateTime at,
        IReadOnlyList<string>? templates = null)
    {
        var instance = activation.InstanceId ?? activation.TeamMemberId;
        var role = activation.RoleId ?? activation.Descriptor.Id;
        var scope = new TeamScope(workspace, activation.Place is { Kind: TeamMemberPlaces.Project } place ? place.Id : null);
        var entries = new List<StudioDecisionVersion>(Teams(scope));
        if (TeamMemberRevision(activation, at) is > 0 and var revision)
            entries.Add(StudioVersionIdentity.TeamMember(instance, revision));
        entries.Add(StudioVersionIdentity.AgentRole(role, activation.DescriptorRevision));
        Keep(StudioVersionKinds.AgentRole, role, activation.DescriptorRevision, at,
            JsonSerializer.Serialize(activation.Descriptor, Json));
        if (Instruction(StudioVersionKinds.Charter, InstructionIds.Charter(role), CharterPath(role)) is { } charter)
            entries.Add(charter);
        if (OwnerPreference(workspace, instance) is { } preference) entries.Add(preference);
        foreach (var goal in goals ?? [])
            if (goal.Revision is { Length: > 0 } goalRevision)
            {
                entries.Add(StudioVersionIdentity.Goal(goal.ProjectId, goal.Key, goalRevision));
                Keep(StudioVersionKinds.Goal, goal.ProjectId + ":" + goal.Key, goalRevision, at, goal.Content);
            }
        entries.Add(AssembledPrompt(TeamMemberPrompt + ":" + instance, instructions, at));
        // Runtime prompt templates rendered into the instructions, so a change of one finds this run (AGT-4979).
        foreach (var template in templates ?? [])
            if (Prompt(template, at) is { } prompt) entries.Add(prompt);
        entries.Add(StudioVersionIdentity.Model(provider, model, thinking));
        if (Platform() is { } platform) entries.Add(platform);
        entries.AddRange(reads.Select(StudioVersionIdentity.FromSource).OfType<StudioDecisionVersion>());
        return StudioVersionIdentity.Union(entries);
    }

    /// <summary>The revision of a team member's settings that live only in the Studio database.</summary>
    internal int TeamMemberRevision(TeamMemberActivationV1 activation, DateTime at)
    {
        if (Store is not { } store) return 0;
        var (digest, content) = TeamMemberSettings(activation);
        try { return store.Revision(StudioVersionKinds.TeamMember, activation.InstanceId ?? activation.TeamMemberId, digest, at, content); }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            SilentCatch.Warn(ex, "Version capture could not record the team member settings revision.");
            return 0;
        }
    }

    /// <summary>The settings a team member runs with: model, thinking level, budget, attributes and scope.</summary>
    internal static (string Digest, string Content) TeamMemberSettings(TeamMemberActivationV1 activation)
    {
        var content = JsonSerializer.Serialize(new
        {
            RoleId = activation.RoleId ?? activation.Descriptor.Id,
            activation.DescriptorRevision,
            activation.Descriptor.Model,
            activation.Settings,
            activation.Attributes,
            activation.Allowance,
            activation.Scope,
            activation.Place,
            activation.Operations,
        }, Json);
        return ("sha256:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))), content);
    }

    private void Keep(string kind, string id, string version, DateTime at, string? content, StudioChangeActor? actor = null,
        bool current = false)
    {
        try { Store?.KeepVersion(kind, id, version, at, content, actor: actor, current: current); }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            SilentCatch.Warn(ex, "Version capture could not keep a version's content.");
        }
    }
}

/// <summary>
/// AGT-4975 fact producer: when the published Studio data snapshot changes, it keeps the
/// current version of every team and owner preference file, so the decision page compares
/// "version then" with "today" from stored facts.
/// </summary>
internal sealed class StudioVersionFacts(StudioVersionCapture capture, IServiceProvider services,
    ILogger<StudioVersionFacts> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private string? _observed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (services.GetService<StudioDataRepository>() is { Exists: true, Published.CommitSha: { } sha }
                    && sha != _observed)
                {
                    capture.KeepDataSnapshot();
                    _observed = sha;
                }
                // AGT-4976: new versions shipped by commit or deploy, then queued change records.
                capture.KeepWatched();
                services.GetService<StudioDecisionStore>()?.DrainChanges();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or SqliteException
                or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Studio data versions could not be recorded; the next tick retries.");
            }
        }
    }
}
