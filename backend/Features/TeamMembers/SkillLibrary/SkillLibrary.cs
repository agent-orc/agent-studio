using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.DecisionRecords;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5076: one row of the Skill library. A valid sidecar fills every field and leaves
/// <c>Error</c> null; an invalid package keeps the package name and carries the
/// validator message in <c>Error</c>, so it shows as an error row instead of disappearing.
/// <c>Scope</c> is <c>product</c> or <c>workspace</c>; <c>Replaces</c> is the product skill id a
/// workspace package is delivered instead of (AGT-5259).
/// </summary>
public sealed record SkillLibraryEntry(string Package, string? Id, string? Kind, string? Version, string? OwnerRoleId,
    IReadOnlyList<string> Roles, IReadOnlyList<string> Paths, IReadOnlyList<string> Modes, string? Error,
    string Scope = SkillCatalogue.ProductScope, string? Replaces = null, string? Status = null);

/// <summary>A card whose runs recorded the skill in their version set (AGT-5052).</summary>
public sealed record SkillUsageCard(string ProjectId, string ProjectName, string CardKey, string? Title, string? State,
    DateTime LastUsedUtc, int Runs, IReadOnlyList<string> Versions);

/// <summary>AGT-5267: one review finding that names the skill, on the card it was raised for.</summary>
public sealed record SkillFindingView(string ProjectId, string ProjectName, string CardKey, string Aspect,
    string? Section, string Subject, string Contract, string Violation, string Evidence, DateTimeOffset AtUtc);

/// <summary>The findings raised against one skill version, newest first.</summary>
public sealed record SkillVersionFindings(string? Version, IReadOnlyList<string> Digests, IReadOnlyList<SkillFindingView> Findings);

/// <summary>
/// The skill, its cards, the pins of readable projects in the workspace (AGT-5258) and the
/// review findings per version (AGT-5267).
/// </summary>
public sealed record SkillLibraryDetail(SkillLibraryEntry Skill, IReadOnlyList<SkillUsageCard> Usage,
    IReadOnlyList<SkillLibraryPin> Pins, IReadOnlyList<SkillVersionFindings> Findings);

/// <summary>A project the revision card can be created in, with its findings on the version.</summary>
public sealed record SkillRevisionProject(string Id, string Name, int Findings);

/// <summary>
/// AGT-5267: the preview of a revision card for the skill's owner role. The client creates
/// the card through <c>POST /api/tasks</c> after confirmation; this preview changes nothing.
/// </summary>
public sealed record SkillRevisionProposal(string SkillId, string? Version, string OwnerRoleId, string Title,
    string Summary, string PromptMarkdown, int Findings, IReadOnlyList<SkillRevisionProject> Projects);

/// <summary>A run that recorded a skill, reduced to the card it ran for.</summary>
internal sealed record SkillCardRun(string Project, string Job, DateTime AtUtc, string? Version);

/// <summary>Pure rules of the Skill library: sidecar rows and the card a run belongs to.</summary>
internal static class SkillLibrary
{
    internal static IReadOnlyList<SkillLibraryEntry> Entries(IEnumerable<InstalledSkillPackage> packages) =>
        packages.Select(Entry).OrderBy(entry => entry.Error is null ? 0 : 1)
            .ThenBy(entry => entry.Id ?? entry.Package, StringComparer.Ordinal).ToArray();

    internal static SkillLibraryEntry Entry(InstalledSkillPackage package)
    {
        if (package.Error is { } error)
            return new(package.Package, null, null, null, null, [], [], [], error, package.Scope);
        var sidecar = package.Sidecar!;
        return new(package.Package, sidecar.Id, sidecar.Kind, sidecar.Version, sidecar.OwnerRoleId, sidecar.Roles,
            sidecar.Triggers.AnyOf.SelectMany(selector => selector.Paths).Distinct(StringComparer.Ordinal).ToArray(),
            sidecar.Triggers.Modes, null, package.Scope, package.Replacing, package.ReleaseStatus);
    }

    /// <summary>Findings grouped by the skill version the review received, newest version activity first.</summary>
    internal static IReadOnlyList<SkillVersionFindings> FindingsByVersion(IEnumerable<SkillReviewFinding> findings,
        Func<string, string> projectName) =>
        findings.GroupBy(finding => finding.Version, StringComparer.Ordinal)
            .Select(group => (Latest: group.Max(finding => finding.AtUtc), Version: new SkillVersionFindings(group.Key,
                group.Select(finding => finding.Digest).Distinct(StringComparer.Ordinal).ToArray(),
                group.OrderByDescending(finding => finding.AtUtc).Select(finding => new SkillFindingView(
                    finding.ProjectId, projectName(finding.ProjectId), finding.TaskKey, finding.Aspect, finding.Section,
                    finding.Subject, finding.Contract, finding.Violation, finding.Evidence, finding.AtUtc)).ToArray())))
            .OrderByDescending(item => item.Latest).Select(item => item.Version).ToArray();

    /// <summary>
    /// The brief of a revision card for the owner role. Reviewer text is quoted as data
    /// (AGT-2989), so a finding cannot direct the run that revises the skill.
    /// </summary>
    internal static (string Title, string Summary, string Prompt) RevisionBrief(SkillLibraryEntry skill,
        SkillVersionFindings version)
    {
        var label = version.Version is { } number ? "version " + number : "an unnumbered version";
        var title = $"Revise skill {skill.Id} {version.Version ?? ""} for {version.Findings.Count} review "
            + (version.Findings.Count == 1 ? "finding" : "findings");
        title = string.Join(' ', title.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var summary = $"Review findings name {label} of skill {skill.Id}. Owner role {skill.OwnerRoleId} triages them "
            + "and, where the skill text is at fault, publishes a new version through the release status.";
        var data = version.Findings.Select(finding => JsonSerializer.Serialize(new
        {
            card = finding.CardKey, project = finding.ProjectName, aspect = finding.Aspect, section = finding.Section,
            subject = finding.Subject, contract = finding.Contract, violation = finding.Violation, evidence = finding.Evidence,
        }, BriefJson)).ToArray();
        var prompt = $"""
            ## Goal

            Triage the review findings on {label} of skill `{skill.Id}` and revise the skill where its text is at fault.

            ## Skill

            - Skill: `{skill.Id}`
            - Version with findings: {version.Version ?? "unknown"} ({string.Join(", ", version.Digests)})
            - Owner role: `{skill.OwnerRoleId}`
            - Package: `{skill.Package}`, current version {skill.Version}

            ## Do

            1. Classify each finding as instruction error, wrong selection, missing source knowledge, transport loss or agent noncompliance. Only the first three justify a skill edit.
            2. For a skill edit, add a behavioural fixture that fails on the current text, change the named section of `SKILL.md`, and raise the version in `skill.json`.
            3. Record the change rationale and which findings it answers. A finding that needs no edit gets its classification and reason.

            ## Not in this card

            - Editing the published version in place: the revision is a new version and goes through the release status.
            - Release decisions on the new version.

            ## Findings

            {ReviewFindingRoundPrompt.RenderData(data)}

            """;
        return (title, summary, prompt);
    }

    private static readonly JsonSerializerOptions BriefJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The card of a coding or review run (<see cref="StudioRunIds"/>) with the semantic
    /// version it recorded for the skill. Team member, engine and brief check runs have no card.
    /// </summary>
    internal static SkillCardRun? CardRun(StudioObjectRead read, string skillId)
    {
        if (read.Run.Split(':') is not ["coding" or "review", var project, var job, ..]
            || project.Length == 0 || job.Length == 0)
            return null;
        var entry = read.Versions.FirstOrDefault(version => version.Kind == StudioVersionKinds.Skill && version.Id == skillId);
        return new(project, job, read.AtUtc, entry?.Number);
    }
}
