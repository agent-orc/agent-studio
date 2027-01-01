using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>AGT-5038: fenced writes of the executor and capability choice before launch.</summary>
public sealed partial class TaskServerClient
{
    internal async Task RecordCodingExecutionChoiceAsync(
        string taskKey, Contract.AttemptExecutionChoice choice, CancellationToken ct)
    {
        var authority = V1Authority(taskKey);
        await PostJsonAsync<Contract.AttemptExecutionChoiceRequest, Contract.AttemptExecutionChoiceReceipt>(
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/execution-choice",
            new Contract.AttemptExecutionChoiceRequest(authority.Lease.RunnerId, authority.InstanceId,
                authority.Lease.LeaseId, authority.Lease.FencingToken, choice), ct);
    }

    internal async Task RecordReviewExecutionChoiceAsync(
        string attemptId, Contract.AttemptExecutionChoiceRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.AttemptExecutionChoiceRequest, Contract.AttemptExecutionChoiceReceipt>(
            $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/execution-choice", request, ct);

    internal async Task RecordGateExecutionChoiceAsync(
        string attemptId, Contract.AttemptExecutionChoiceRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.AttemptExecutionChoiceRequest, Contract.AttemptExecutionChoiceReceipt>(
            $"/api/v1/gates/attempts/{Uri.EscapeDataString(attemptId)}/execution-choice", request, ct);
}
