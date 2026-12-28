using AgentStudio.DecisionRecords;
using AgentStudio.Deploy;
using AgentStudio.Goals;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>Reads the questions, the goals and the staffed roles. The answers do not change what they read.</summary>
internal sealed class RoundTeamSource(DecisionBriefList decisions, TaskScannerService scanner, GoalService goals,
    GoalStateService goalStates, TeamMemberActivationStore activations, TeamMemberItemStore memberItems)
{
    /// <summary>The questions of the round page.</summary>
    internal async Task<QuestionFacts> Questions(ProjectRecord project, AccessViewer viewer)
    {
        var waiting = await decisions.ReadFor(viewer, CancellationToken.None)
            ?? throw new RoundNotMeasuredException("The board is still being loaded after a start.");
        return new([.. waiting.Items.Where(item => IsRoundQuestion(item, project.Id, project.WorkspaceId))
            .Select(item => new WaitingQuestion(Label(item), item.Title, Utc(item.WaitingSince), Due(item, project)))], waiting.Unread);
    }

    /// <summary>
    /// The rule of <c>isRoundQuestion</c> on the page: the questions of the project and those of the whole
    /// workspace. A team member asks for its own workspace only.
    /// </summary>
    internal static bool IsRoundQuestion(DecisionBriefItem item, string projectId, string workspaceId)
        => item.Group == DecisionBriefGroups.Questions && (string.IsNullOrEmpty(item.Project)
            ? item.Member is null || item.Member.WorkspaceId == workspaceId : item.Project == projectId);

    internal static string Label(DecisionBriefItem item)
        => item.CardKey ?? (item.SubjectKind == "record" ? item.SubjectKey : item.Member?.Name ?? "Question");

    /// <summary>The decision of a card and the request of a team member have a due time.</summary>
    private DateTime? Due(DecisionBriefItem item, ProjectRecord project)
        => item.Member is { } member
            ? memberItems.Find(member.WorkspaceId, item.SubjectKey)?.DeadlineUtc is { } deadline ? Utc(deadline) : null
            : item.SubjectKind == "card" && item.CardKey is { } key
            && scanner.FindJob(key, project.StorageLocation)?.Decision?.DueDate is { } due ? Utc(due) : null;

    internal GoalFacts Goals(string projectName)
    {
        var list = goals.ListPublished(projectName) ?? throw new RoundNotMeasuredException("The project keeps no goals.");
        // An unreadable folder comes back as an empty list, which would say that the project has no goal.
        if (list.Items.Count == 0 && list.Invalid.Count > 0) throw new RoundNotMeasuredException("The goals could not be read.");
        return new([.. goalStates.WithStates(projectName, list).Items.Select(goal => goal.ComputedState ?? goal.State)]);
    }

    internal StaffFacts Staff(ProjectRecord project) => Staff(activations.Instances(project.WorkspaceId), project.Id);

    /// <summary>A role is filled by the working member of the project, else by one of the whole workspace.</summary>
    internal static StaffFacts Staff(IEnumerable<TeamMemberActivationV1> members, string projectId) => new(members
        .Where(member => member.State is TeamMemberStates.Active or TeamMemberStates.Shadow)
        .Where(member => member.Place is not { Kind: TeamMemberPlaces.Project } place || place.Id == projectId)
        .OrderByDescending(member => member.Place is { Kind: TeamMemberPlaces.Project })
        .GroupBy(member => member.RoleId ?? member.Descriptor.Id, StringComparer.Ordinal)
        .ToDictionary(role => role.Key, role => role.First().InstanceId ?? role.First().TeamMemberId, StringComparer.Ordinal));

    internal static DateTime Utc(DateTime at) => at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
}

/// <summary>Reads the deploys, the release that waits and the observed systems of a project.</summary>
internal sealed class RoundDeploySource(DeployService deploy, StudioReleasesService studioReleases, ProdPromotionService promotions,
    StudioDecisionStore records, ProjectEnvironmentService environments, TaskScannerService scanner)
{
    private const string NoDeployArea = "The project declares no environment.";

    internal DeployFacts Deploys(string projectName)
    {
        var runs = deploy.Deployments(projectName, null) ?? throw new RoundNotMeasuredException(NoDeployArea);
        var releases = Releases(projectName);
        var production = (deploy.Environments(projectName) ?? []).Where(environment => environment.Kind == EnvironmentKinds.Production)
            .Select(environment => environment.Id).ToHashSet(StringComparer.Ordinal);
        return new([.. runs.Where(run => run.State is DeploymentStates.Succeeded or DeploymentStates.Failed).Select(run => new DeployRun(
            run.EnvironmentId, production.Contains(run.EnvironmentId), run.State == DeploymentStates.Succeeded, run.CreatedAtUtc,
            run.StartedAtUtc, run.FinishedAtUtc, releases.GetValueOrDefault(run.ReleaseId)?.CardKeys.Count))]);
    }

    private Dictionary<string, Release> Releases(string projectName) => (deploy.Releases(projectName) ?? [])
        .GroupBy(release => release.Id, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    /// <summary>
    /// The release that waits: one that waits for its approval, else a newer one than Production runs, else a
    /// promotion nobody has decided.
    /// </summary>
    internal ReleaseFacts Release(ProjectRecord project, string projectName)
    {
        var status = deploy.Status(projectName) ?? throw new RoundNotMeasuredException(NoDeployArea);
        var promotion = promotions.View(project.Id) is { DecisionId: { } id, Choice: null, Expired: false }
            ? records.Read(id)?.Timeline[0].ProdPromotion : null;
        var approval = deploy.Deployments(projectName, null)?.FirstOrDefault(run => run.State == DeploymentStates.AwaitingApproval);
        var environment = approval is not null ? status.FirstOrDefault(row => row.Environment.Id == approval.EnvironmentId)
            : status.FirstOrDefault(row => row.Environment.Kind == EnvironmentKinds.Production && row.NewerRelease is not null);
        var release = approval is not null ? Releases(projectName).GetValueOrDefault(approval.ReleaseId) : environment?.NewerRelease;
        if (release is null)
            return new(promotion is null ? null
                : new(promotion.ReleaseId, null, null, promotion.RollbackApproved, promotion.SchemaCompatible));
        var plan = promotion is not null && (promotion.ReleaseId == release.Id || promotion.ReleaseId == release.Version) ? promotion : null;
        bool? green = release.PreDeliveryVerdict?.Status switch
        {
            "green" => true,
            "red" => false,
            // An approval is only requested with a green check of this commit.
            _ => string.IsNullOrEmpty(approval?.ApprovalRequest?.Evidence.GreenCheck) ? null : true,
        };
        // Once the waiting release runs, the way back leads to the one that runs now.
        return new(new(release.Version, green, environment?.CurrentRelease is { } running ? $"Release {running.Version}" : null,
            plan?.RollbackApproved ?? (environment is null ? null : environment.CurrentRelease is not null), plan?.SchemaCompatible));
    }

    internal NextReleaseFacts NextRelease(ProjectRecord project, string projectName)
    {
        bool Quick(string key) => scanner.FindJob(key, project.StorageLocation)?.Quick is not null;
        if (studioReleases.IsSource(project.Id))
            return studioReleases.View is { Availability: StudioReleaseAvailability.Complete or StudioReleaseAvailability.Partial } view
                ? new([.. view.Waiting.Select(card => new UndeployedCard(Quick(card.Key), card.Flags))])
                : throw new RoundNotMeasuredException("The list of cards that wait for a deploy is not ready.");
        var production = deploy.Status(projectName)?.FirstOrDefault(row => row.Environment.Kind == EnvironmentKinds.Production)
            ?? throw new RoundNotMeasuredException("The project declares no production environment.");
        return new([.. production.CardsSinceLastDeploy.Select(key => new UndeployedCard(Quick(key), null))]);
    }

    /// <summary>The environments of the operations page with the state that page shows.</summary>
    internal SystemFacts Systems(string projectName)
    {
        var declared = deploy.Environments(projectName) ?? throw new RoundNotMeasuredException(NoDeployArea);
        var observed = environments.Read(projectName)?.Environments ?? [];
        return new([.. declared.Select(environment =>
        {
            var host = observed.FirstOrDefault(item => item.Declaration.Id == environment.Id);
            return new ObservedSystem(environment.Name,
                host?.RuntimeIncident is { EndedAt: null } incident ? incident.Kind : host?.Observed?.State ?? "unknown");
        })]);
    }
}
