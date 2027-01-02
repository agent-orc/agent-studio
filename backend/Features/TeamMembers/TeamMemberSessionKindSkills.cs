using System.Security.Cryptography;
using System.Text;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5768: the role skills a team member session receives by the session kind of its wake
/// reason, independent of mode or repository path. A declared skill matches by its package's
/// <c>triggers.sessions</c> alone. See docs/system/contracts/role-skills.md, Team member sessions.
/// </summary>
internal static class TeamMemberSessionKindSkills
{
    internal const string Heading = "Role skills";
    internal const string ReceiptSuffix = ".session-skill-selection.json";

    internal const string Report = "report";
    internal const string Investigation = "investigation";
    internal const string Alarm = "alarm";
    internal const string Trigger = "trigger";
    internal const string Manual = "manual";

    /// <summary>
    /// Null when the role declares no skills, so such a session keeps its prompt, receipt and
    /// version set exactly as before this card.
    /// </summary>
    internal static RunSkillSelection? Select(TeamMemberActivationV1 activation, string sessionKind, string runId,
        IReadOnlyList<InstalledSkillPackage>? catalogue = null)
    {
        var declarations = activation.Descriptor.Skills;
        if (declarations is not { Count: > 0 }) return null;
        var roleId = activation.RoleId ?? activation.Descriptor.Id;
        var installed = (catalogue ?? RunSkillSelector.InstalledPackages())
            .Where(package => package.Sidecar is not null && !SkillCatalogue.IsRejected(package)).ToArray();
        var entries = installed.Select(package =>
        {
            var sidecar = package.Sidecar!;
            var text = package.Bundle;
            return new TeamMemberSkillEntry(sidecar.Id, sidecar.Roles, sidecar.Triggers.Sessions ?? [],
                sidecar.Version, text is null ? null : Digest(text),
                text is null ? null : IntakeRunner.EstimateTokens(text.Length));
        }).ToArray();
        var mapped = declarations.Select(declaration => new TeamMemberSkillDeclaration(declaration.Id, declaration.Required)).ToArray();
        var candidates = MonolithTransitionAdapter.SessionKindSkills(mapped, roleId, entries, sessionKind);

        var packages = candidates.Select(candidate => new RunSkillPackage(candidate.SkillId,
            installed.FirstOrDefault(package => package.Sidecar!.Id == candidate.SkillId)?.Bundle, [], [])).ToArray();
        var receipt = new RunSkillReceipt(Guid.NewGuid().ToString("N"), runId, runId, sessionKind, roleId,
            activation.DescriptorRevision, null, null, null, 1, candidates);
        return new RunSkillSelection(receipt, packages);
    }

    internal static string Preface(RunSkillSelection? selection) =>
        RunSkillSelection.Preface(null, selection?.PromptText, Heading);

    internal static void WriteReceipt(string groundsFolder, string token, RunSkillSelection selection) =>
        RunSkillSelection.WriteAtomic(Path.Combine(groundsFolder, token + ReceiptSuffix),
            selection with { Receipt = selection.Receipt with { RecordedAt = DateTimeOffset.UtcNow } });

    /// <summary>
    /// AGT-5768: a floor item draft for each required candidate this session could not deliver
    /// (<c>source-missing</c> or <c>omitted-budget</c>). The session runs without the skill; this
    /// only reports the gap. Floor 80 keeps it visible without blocking the session.
    /// </summary>
    internal const int RequiredMissingFloor = 80;
    internal const string RequiredMissingCode = "skill.required-missing";

    internal static IReadOnlyList<TeamMemberItemDraftV1> RequiredMissingDrafts(RunSkillSelection? selection) =>
        (selection?.Receipt.Candidates ?? [])
            .Where(candidate => candidate.Required
                && candidate.Reason is RunSkillSelection.SourceMissing or RunSkillSelection.OmittedBudget)
            .Select(candidate => new TeamMemberItemDraftV1(TeamMemberItemKinds.Finding,
                Truncate("Required skill missing: " + candidate.SkillId, 120),
                Truncate("The required skill " + candidate.SkillId + " could not be delivered to this session (" +
                    candidate.Reason + ") and the session ran without it.", 1_200),
                null, [], 3, 3, 1, RequiredMissingCode + ":" + candidate.SkillId))
            .ToArray();

    private static string Truncate(string value, int max) => value[..Math.Min(value.Length, max)];

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
