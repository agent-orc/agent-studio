using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5076: the Skill library. It lists the skill packages runs in one workspace can receive,
/// the product packages and the workspace's own (AGT-5259, <see cref="WorkspaceSkillStore.Catalogue(string)"/>),
/// through the sidecar validator, and per skill the cards of the workspace whose runs recorded it in their version set
/// and the project pins of that workspace (AGT-5258).
/// </summary>
internal sealed class SkillLibraryService(StudioDecisionStore decisions, ProjectRegistry projects, ITaskScanner scanner,
    AgentStudio.Runtime.BuildIdentity build, WorkspaceSkillStore workspaceSkills, ProjectSkillPinService pins)
{
    /// <summary>
    /// AGT-5268: the export archive of one installed skill version and the skills it requires,
    /// or null when the installation has no valid package of that id and version. Installed
    /// packages ship with the product, so their source is the build commit. Change record ids
    /// are the <c>skill</c> change records whose after version is the package's content digest.
    /// </summary>
    internal (byte[] Archive, SkillExportManifest Manifest)? Export(string skillId, string? version)
    {
        if (SkillExport.Closure(RunSkillSelector.InstalledPackages(), skillId, version) is not { } closure) return null;
        return SkillExport.Build(skillId, closure, SkillCatalogue.PackageFiles,
            new SkillExportSource(SkillExportSource.Product, build.Commit),
            (id, digest) => decisions.ChangeHistory(StudioVersionKinds.Skill, id)
                .Where(entry => entry.Change is { ObjectKind: StudioVersionKinds.Skill } change && change.AfterVersion == digest)
                .Select(entry => entry.DecisionId).Distinct(StringComparer.Ordinal).ToArray());
    }

    internal IReadOnlyList<SkillLibraryEntry> List(string workspaceId) =>
        SkillLibrary.Entries(workspaceSkills.Catalogue(workspaceId));

    /// <summary>
    /// The skill and its cards in the workspace, newest use first, or null for an id the
    /// installation does not deliver. <paramref name="shows"/> hides projects the caller may not read.
    /// </summary>
    internal SkillLibraryDetail? Detail(string workspaceId, string skillId, Func<string, bool> shows)
    {
        if (List(workspaceId).FirstOrDefault(entry => entry.Id == skillId) is not { } skill) return null;
        var inWorkspace = projects.List().Where(project => project.WorkspaceId == workspaceId && shows(project.Id)).ToArray();
        if (inWorkspace.Length == 0) return new(skill, [], [], []);

        var cards = inWorkspace.ToDictionary(project => project.Id, _ => new Dictionary<string, TaskInfo>(StringComparer.OrdinalIgnoreCase));
        foreach (var card in scanner.ScanAllJobs())
        {
            if (inWorkspace.FirstOrDefault(project => ProjectAccessAuthorization.Matches(project, card.ProjectName ?? "")) is not { } owner)
                continue;
            cards[owner.Id].TryAdd(card.Id, card);
            if (card.Key is { Length: > 0 } key) cards[owner.Id].TryAdd(key, card);
        }

        var usage = new List<SkillUsageCard>();
        foreach (var group in decisions.Reads(StudioVersionKinds.Skill, skillId, DateTime.MinValue)
            .Select(read => SkillLibrary.CardRun(read, skillId)).OfType<SkillCardRun>()
            .Select(run => (Run: run, Project: inWorkspace.FirstOrDefault(project => ProjectAccessAuthorization.Matches(project, run.Project))))
            .Where(pair => pair.Project is not null)
            .Select(pair => (pair.Run, pair.Project!, Card: cards[pair.Project!.Id].GetValueOrDefault(pair.Run.Job)))
            .GroupBy(pair => (pair.Item2.Id, Key: pair.Card is { } card ? CardKey(card) : pair.Run.Job)))
        {
            var runs = group.OrderByDescending(pair => pair.Run.AtUtc).ToArray();
            var (_, project, card) = runs[0];
            usage.Add(new(project.Id, project.DisplayName, group.Key.Key, card?.Title, card?.State, runs[0].Run.AtUtc, runs.Length,
                runs.Select(pair => pair.Run.Version).OfType<string>().Distinct(StringComparer.Ordinal).ToArray()));
        }
        return new(skill, usage.OrderByDescending(card => card.LastUsedUtc).ToArray(), pins.ForSkill(skillId, inWorkspace),
            Findings(skillId, inWorkspace));
    }

    /// <summary>
    /// AGT-5267: the revision card preview for one version's findings, or null for an unknown or
    /// invalid skill. A version without findings in the visible projects answers an empty preview.
    /// </summary>
    internal SkillRevisionProposal? Proposal(string workspaceId, string skillId, string? version, Func<string, bool> shows)
    {
        if (List(workspaceId).FirstOrDefault(entry => entry.Id == skillId) is not { OwnerRoleId: { } owner } skill) return null;
        var inWorkspace = projects.List().Where(project => project.WorkspaceId == workspaceId && shows(project.Id)).ToArray();
        var findings = Findings(skillId, inWorkspace)
            .FirstOrDefault(entry => string.Equals(entry.Version, version, StringComparison.Ordinal));
        if (findings is null)
            return new(skillId, version, owner, "", "", "", 0, []);
        var (title, summary, prompt) = SkillLibrary.RevisionBrief(skill, findings);
        var targets = inWorkspace
            .Select(project => new SkillRevisionProject(project.Id, project.DisplayName,
                findings.Findings.Count(finding => finding.ProjectId == project.Id)))
            .OrderByDescending(project => project.Findings).ThenBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(skillId, version, owner, title, summary, prompt, findings.Findings.Count, targets);
    }

    private IReadOnlyList<SkillVersionFindings> Findings(string skillId, IReadOnlyList<ProjectRecord> inWorkspace)
    {
        if (inWorkspace.Count == 0) return [];
        var visible = decisions.SkillReviewFindings(skillId)
            .Select(finding => (Finding: finding, Project: inWorkspace.FirstOrDefault(project =>
                ProjectAccessAuthorization.Matches(project, finding.ProjectId))))
            .Where(pair => pair.Project is not null)
            .Select(pair => pair.Finding with { ProjectId = pair.Project!.Id })
            .ToArray();
        var names = inWorkspace.ToDictionary(project => project.Id, project => project.DisplayName, StringComparer.Ordinal);
        return SkillLibrary.FindingsByVersion(visible, id => names.GetValueOrDefault(id, id));
    }

    /// <summary>The reference key the board shows (<c>AGT-130</c>), or the job id before the key migration.</summary>
    private static string CardKey(TaskInfo card) => card.Key is { Length: > 0 } key ? key : card.Id;
}
