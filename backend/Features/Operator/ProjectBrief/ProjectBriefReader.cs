using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>
/// Answers the brief from the stored measurements and the project settings. It reads no card and starts
/// no Git process; <see cref="ProjectBriefCollector"/> does the measuring outside a request.
/// </summary>
internal sealed class ProjectBriefReader(ProjectBriefStore store, ProjectRegistry projects, WorkspaceRegistry workspaces,
    ProjectSettingsService settings, ILogger<ProjectBriefReader> logger)
{
    internal byte[] Read(AccessViewer viewer)
    {
        var documents = new List<ProjectBriefDocument>();
        var visible = projects.List().Where(project => !project.Archived
            && ProjectAccessAuthorization.AllowsTasks(viewer, [project.Id], IamPermissions.ProjectRead, projects))
            .Select(project =>
            {
                ProjectBriefDocument? document = null;
                try
                {
                    document = store.Load(project.Id);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "project-brief read failed project={Project}", project.Id);
                }
                if (document is not null) documents.Add(document);
                return ProjectBriefRules.Project(project, document, settings.Get(project.DisplayName).SuccessMeasure) with
                {
                    CanSetMeasure = ProjectAccessAuthorization.AllowsTasks(viewer, [project.Id],
                        IamPermissions.ProjectSettingsWrite, projects) ? true : null,
                };
            }).ToArray();
        var used = visible.Select(project => project.Workspace).ToHashSet(StringComparer.Ordinal);
        return ProjectBriefRules.Write(new(documents.Count == 0 ? null : documents.Min(document => document.MeasuredAtUtc),
            workspaces.List().Where(workspace => used.Contains(workspace.Id))
                .Select(workspace => new BriefWorkspace(workspace.Id, workspace.DisplayName)).ToArray(),
            ProjectBriefRules.Totals(visible), visible));
    }
}
