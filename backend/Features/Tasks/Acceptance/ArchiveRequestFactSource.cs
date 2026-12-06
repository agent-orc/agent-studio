using AgentStudio.Operator;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-4743: an operator's open archive request waits for the Owner in the
/// attention view beside the other operator approvals. The row leads to the
/// card, where the Owner confirms it.
/// </summary>
public sealed class ArchiveRequestFactSource(TaskScannerService scanner) : IOperatorDecisionFactSource
{
    public const string KeyPrefix = OperatorDecisionTypes.OperatorApprovalPending + "|archive-request|";

    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.OperatorApprovalPending];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
        => scanner.ScanAllJobs().Select(card => (card, request: OperatorArchivePolicy.OpenRequest(card)))
            .Where(pair => pair.request is not null)
            .Select(pair =>
            {
                var key = pair.card.Key ?? pair.card.Id;
                return new OperatorDecisionFact(OperatorDecisionTypes.OperatorApprovalPending,
                    $"{KeyPrefix}{pair.card.TaskKey}|{pair.request!.RequestedAt:O}", pair.card.ProjectName, key,
                    $"{pair.request.RequestedBy} asks to archive {key}: {pair.request.Reason} "
                        + $"Its delivery is not integrated ({pair.request.IntegrationStatus ?? "unknown"}); archiving discards it.",
                    pair.request.RequestedAt, [new("Confirm archive", $"/tasks/{Uri.EscapeDataString(key)}")],
                    Title: $"Confirm archive of {key}") { RequiresPersonalApproval = true };
            }).ToList();
}
