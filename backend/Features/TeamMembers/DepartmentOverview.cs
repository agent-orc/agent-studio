using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

internal sealed record DepartmentOverviewRow(string ProjectId, string InstanceId, string Name,
    TeamMemberReportRecordV1? Report, string? StubReason, DateTime? LastRunAtUtc, TeamMemberWake? NextWake);

internal static class DepartmentOverview
{
    internal static IReadOnlyList<DepartmentOverviewRow> Read(string workspaceId, TeamMemberActivationStore activations,
        TeamMemberReportStore reports, TeamMemberSchedulingService scheduling, WorkspaceSettingsService settings, DateTime now)
    {
        var departments = activations.Instances(workspaceId)
            .Where(activation => activation.Place?.Kind == TeamMemberPlaces.Project && DepartmentReport.AppliesTo(activation))
            .ToArray();
        if (departments.Length == 0) return [];

        var receipts = scheduling.Receipts(workspaceId);
        var runs = receipts.ToLookup(receipt => receipt.InstanceId);
        var history = reports.List(workspaceId).OrderByDescending(report => report.PublishedAtUtc)
            .ToLookup(report => report.InstanceId ?? TeamMemberActivationStore.InstanceKey(workspaceId, report.TeamMemberId));
        var zone = TeamMemberSchedulingService.WorkspaceZone(settings, workspaceId);

        return departments.Select(activation =>
        {
            var id = activation.InstanceId ?? TeamMemberActivationStore.InstanceKey(workspaceId, activation.TeamMemberId);
            var report = history[id].FirstOrDefault(row => row.IsCompleted && row.Template == DepartmentReport.Template
                && row.Status is "good" or "watch" or "bad" && row.Figures is { Count: >= 3 and <= 5 });
            var receiptsForInstance = runs[id].ToArray();
            return new DepartmentOverviewRow(activation.Place!.Id, id,
                activation.DisplayName ?? activation.Descriptor.Title, report,
                report is null ? history[id].FirstOrDefault(row => row.State == "stub")?.Reason : null,
                receiptsForInstance.Max(row => row.ClaimedAtUtc),
                TeamMemberSchedulingService.NextWake(workspaceId, activation, receiptsForInstance, now, zone));
        }).ToArray();
    }
}
