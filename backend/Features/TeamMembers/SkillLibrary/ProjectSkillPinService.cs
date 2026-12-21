using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5258: sets and reads project skill pins. A pin is accepted only for text the version
/// store keeps under its digest and for a version inside the Developer role's declared range.
/// Run selection reads the pinned texts through <see cref="Texts"/>.
/// </summary>
public sealed class ProjectSkillPinService(ProjectSkillPinStore store, StudioDecisionStore versions,
    ProjectRegistry projects, TimeProvider time)
{
    internal ProjectSkillPin? Find(string projectId, string skillId) => store.Find(projectId, skillId);

    internal SkillPinChange Set(string projectId, string skillId, SetSkillPinRequest request, string actor)
    {
        var digest = ProjectSkillPinPolicy.NormalizeDigest(request.Digest);
        var range = AgentRoleDescriptorJson.ReadBuiltIn<DeveloperRoleDescriptorV1>("developer").Skills?
            .SingleOrDefault(skill => skill.Id == skillId)?.Version;
        if (ProjectSkillPinPolicy.Refusal(request.Version, request.Digest, range,
                digest is not null && KeptText(skillId, digest) is not null) is { } refusal)
            return new(null, refusal.Error, refusal.Message);
        var pin = new ProjectSkillPin(projectId, skillId, request.Version!, digest!, actor, time.GetUtcNow().UtcDateTime);
        store.Set(pin);
        return new(pin, null, null);
    }

    internal bool Remove(string projectId, string skillId) => store.Remove(projectId, skillId);

    /// <summary>
    /// The pinned texts of a card's project by skill id. A pin whose text the version store no
    /// longer keeps has a null text, so selection records <c>source-missing</c> instead of the
    /// package text.
    /// </summary>
    internal IReadOnlyDictionary<string, PinnedSkillText> Texts(string? projectName)
    {
        if (projects.FindByIdOrDisplayName(projectName) is not { } project) return new Dictionary<string, PinnedSkillText>();
        return store.ForProject(project.Id).ToDictionary(pin => pin.SkillId,
            pin => new PinnedSkillText(pin.Version, pin.Digest, KeptText(pin.SkillId, pin.Digest)), StringComparer.Ordinal);
    }

    /// <summary>The pins of a skill in the given projects, ordered by project name.</summary>
    internal IReadOnlyList<SkillLibraryPin> ForSkill(string skillId, IReadOnlyList<ProjectRecord> visible) =>
        store.ForSkill(skillId)
            .Select(pin => (Pin: pin, Project: visible.FirstOrDefault(project => project.Id == pin.ProjectId)))
            .Where(pair => pair.Project is not null)
            .Select(pair => new SkillLibraryPin(pair.Pin.ProjectId, pair.Project!.DisplayName, pair.Pin.Version,
                pair.Pin.Digest, pair.Pin.SetBy, pair.Pin.SetAtUtc))
            .OrderBy(pin => pin.ProjectName, StringComparer.OrdinalIgnoreCase).ToArray();

    private string? KeptText(string skillId, string digest) => ProjectSkillPinPolicy.Verified(
        versions.KeptVersion(StudioVersionKinds.Skill, skillId, ProjectSkillPinPolicy.VersionKey(digest))?.Content, digest);
}

/// <summary>The stored pin, or the refusal code and message.</summary>
internal sealed record SkillPinChange(ProjectSkillPin? Pin, string? Error, string? Message);
