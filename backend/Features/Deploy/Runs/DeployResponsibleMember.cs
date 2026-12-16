namespace AgentStudio.Deploy;

/// <summary>The team member a deploy run names as responsible (AGT-5140): its instance id and display name.</summary>
public sealed record DeployResponsibleMember(string Id, string Name);

/// <summary>
/// Names the team member responsible for a new deploy run of a project: the
/// Release manager that started it, else the project's placed Release
/// manager. The team member feature implements it; the Deploy feature only
/// stores what it returns.
/// </summary>
public interface IDeployResponsibleMembers
{
    DeployResponsibleMember? Resolve(string project, DeployActor actor);
}
