using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Improvements;

/// <summary>One confirmed fault of the full check that the tests of its card did not find.</summary>
public sealed record ImprovementMissedFault(string Test, string? CardKey, string? ReviewId, string RunId,
    DateTimeOffset RedAtUtc, double? HoursToRed);

/// <summary>One of the four reasons with its faults, newest first.</summary>
public sealed record ImprovementMissedFaultReason(string Reason, int Count, IReadOnlyList<ImprovementMissedFault> Faults);

/// <summary>The reasons of the last <see cref="Days"/> days. All four are always present, in a fixed order.</summary>
public sealed record ImprovementMissedFaultList(int Days, int Total, IReadOnlyList<ImprovementMissedFaultReason> Reasons);

/// <summary>AGT-5584: counts the reasons stored with the post-merge incidents. It reads only the stored state.</summary>
public sealed class ImprovementMissedFaultService(PostMergeRunStore runs, TimeProvider clock)
{
    public const int Days = 30;

    public ImprovementMissedFaultList Read(string projectId)
    {
        var state = runs.Read(projectId);
        var now = clock.GetUtcNow();
        var faults = (state.Incidents ?? []).Where(incident => incident.MissedFault is not null
                && incident.FirstRedAtUtc >= now.AddDays(-Days) && incident.FirstRedAtUtc <= now
                // An owner can lift the stop as an environment fault after the reason was stored.
                && !PostMergeIncidentService.IsEnvironmentFault(state, incident))
            .OrderByDescending(incident => incident.FirstRedAtUtc)
            .ToLookup(incident => incident.MissedFault!.Reason, incident => new ImprovementMissedFault(
                incident.MissedFault!.Test, incident.MissedFault.CardKey, incident.MissedFault.ReviewId,
                incident.MissedFault.RunId, incident.FirstRedAtUtc, incident.MissedFault.HoursToRed));
        var reasons = PostMergeMissedFaultReasons.All.Select(reason => new ImprovementMissedFaultReason(reason,
            faults[reason].Count(), faults[reason].ToArray())).ToArray();
        return new(Days, reasons.Sum(reason => reason.Count), reasons);
    }

    /// <summary>The four numbers in one sentence, for the figures the improvement scout reads.</summary>
    public static string Summary(ImprovementMissedFaultList list)
        => $"Faults that the tests of the causing card did not find, last {list.Days} days: "
            + string.Join(", ", list.Reasons.Select(reason => $"{reason.Reason} {reason.Count}")) + ".";
}
