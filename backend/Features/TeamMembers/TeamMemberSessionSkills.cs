using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5256: the role skills of a model-backed team member session. Each session kind maps
/// to one run mode, and selection, budget and receipt follow the coding run
/// (<c>docs/system/contracts/role-skills.md</c>, Team member sessions).
/// </summary>
internal static class TeamMemberSessionSkills
{
    internal const string Heading = "Role skills";
    internal const string ReceiptSuffix = ".skill-selection.json";

    internal const string Report = "report";
    internal const string DesignWalk = "design-walk";
    internal const string Investigation = "investigation";
    internal const string CardPlanning = "card-planning";
    internal const string FleetDiagnosis = "fleet-diagnosis";

    internal static string Mode(string kind) => kind switch
    {
        Report or DesignWalk => TaskModes.Concept,
        CardPlanning => TaskModes.Planning,
        Investigation or FleetDiagnosis => TaskModes.Research,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown team member session kind."),
    };

    internal static string Kind(bool fleet, bool designWalk, bool cardPlanning, bool investigation) =>
        fleet ? FleetDiagnosis : designWalk ? DesignWalk : cardPlanning ? CardPlanning
            : investigation ? Investigation : Report;

    /// <summary>
    /// Null when the role declares no skills, so such a session keeps its prompt, receipt
    /// and version set. Sessions without repository paths match on role and mode.
    /// </summary>
    internal static RunSkillSelection? Select(TeamMemberActivationV1 activation, string kind, string runId,
        IEnumerable<string>? paths = null, IReadOnlyList<InstalledSkillPackage>? catalogue = null)
    {
        if (activation.Descriptor.Skills is not { Count: > 0 }) return null;
        var selection = RunSkillSelector.Select(RunSkillRole.TeamMember(activation), runId, Mode(kind), paths, catalogue);
        return selection with { Receipt = selection.Receipt with { AttemptId = runId } };
    }

    internal static bool Delivers(RunSkillSelection? selection, string skillId) =>
        selection?.Receipt.Candidates.Any(candidate => candidate.SkillId == skillId
            && RunSkillSelection.IsDelivered(candidate.Reason)) == true;

    internal static string Preface(RunSkillSelection? selection) =>
        RunSkillSelection.Preface(null, selection?.PromptText, Heading);

    internal static void WriteReceipt(string groundsFolder, string token, RunSkillSelection selection) =>
        RunSkillSelection.WriteAtomic(Path.Combine(groundsFolder, token + ReceiptSuffix),
            selection with { Receipt = selection.Receipt with { RecordedAt = DateTimeOffset.UtcNow } });
}
