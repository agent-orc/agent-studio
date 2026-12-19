using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.StudioData;

/// <summary>A project's own rule file for agents in the data repository, with its file version.</summary>
public sealed record ProjectRuleView(string Id, string Path, string Version, string Markdown);

/// <summary>
/// The rule files a project holds in the data repository. Before migration the legacy
/// files in the project repository still apply; <c>migrated</c> says which source is read.
/// </summary>
public sealed record ProjectRuleList(string Project, string Folder, bool Migrated, IReadOnlyList<ProjectRuleView> Items);

/// <summary>An owner edit of one rule file: the full Markdown and the version the owner read, or null for a new file.</summary>
public sealed record SetProjectRuleRequest(string? Markdown, string? ExpectedVersion);

public sealed partial class StudioProjectData
{
    /// <summary>The project's rule files from the published snapshot; a read request starts no Git.</summary>
    internal ProjectRuleList ListRules(ProjectRecord project)
    {
        var view = View(Published(), project.WorkspaceId, project.Id);
        return new(project.DisplayName, StudioProjectDataPaths.RuleFolder(project.WorkspaceId, project.Id), view.Migrated,
            view.Rules.Values.OrderBy(rule => rule.Name, StringComparer.Ordinal)
                .Select(rule => new ProjectRuleView(rule.Name, rule.Path, rule.Version, rule.Content)).ToArray());
    }

    /// <summary>
    /// An owner edit of a project rule: migrates the project first, then commits the file to
    /// the data repository under the owner's name (E51) and keeps both versions for the change record.
    /// </summary>
    internal ProjectRuleView WriteRule(ProjectRecord project, string id, SetProjectRuleRequest body, StudioUser owner,
        DateTime at, StudioDecisionStore? versions, string? reason = null)
    {
        if (body.Markdown is not { Length: > 0 } markdown)
            throw new SecurityOperationException(400, "invalid-project-rule", "The rule Markdown is required.");
        if (PromptRuleCatalogue.Default.ProjectFileError(id, markdown) is { } error)
            throw new SecurityOperationException(400, "invalid-project-rule", error);
        lock (data.Gate)
        {
            var scope = ScopeOf(project);
            Migrate(scope);
            var snapshot = data.Observe();
            var before = View(snapshot, project.WorkspaceId, project.Id).Rules.GetValueOrDefault(id);
            if (before?.Version != body.ExpectedVersion)
                throw new SecurityOperationException(409, "project-rule-changed", "The rule changed. Reload it and try again.");
            var path = scope.RulePath(id);
            if (before?.Content == markdown) return new(id, path, before.Version, markdown);
            data.Write(snapshot.CommitSha, new Dictionary<string, string?> { [path] = markdown }, StudioDataAuthor.For(owner),
                $"Edit rule {id} for {project.Id}");
            var version = data.Published?.Versions.GetValueOrDefault(path)
                ?? throw new IOException("The rule version could not be read after the write.");
            try
            {
                if (before is not null && versions?.KeptVersion(StudioVersionKinds.Rule, path, before.Version) is null)
                    versions?.KeepVersion(StudioVersionKinds.Rule, path, before.Version, at, before.Content);
                versions?.KeepVersion(StudioVersionKinds.Rule, path, version, at, markdown,
                    actor: new(StudioChangeActorKinds.Owner, "human:" + owner.Id, reason ?? "Edited a rule for agents."));
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
            {
                logger.LogWarning(ex, "The rule edit committed; its change record could not be queued.");
            }
            return new(id, path, version, markdown);
        }
    }
}
