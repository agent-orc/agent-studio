using AgentStudio.Runner;

namespace AgentStudio.Projects.CycleTime.RunTime;

/// <summary>
/// Every accepted review settlement, on each orchestration path and on the
/// restart replay, hands its report to the evidence projection queue. This
/// decorator forwards it unchanged and queues the review's run-time breakdown
/// next to it, so no settlement handler carries a second hook.
/// </summary>
public sealed class RunTimeReviewQueue(IRemoteReviewEvidenceProjectionQueue inner, RunTimeRecorder recorder)
    : IRemoteReviewEvidenceProjectionQueue
{
    public void Enqueue(RemoteReviewEvidenceProjectionRequest request)
    {
        inner.Enqueue(request);
        recorder.EnqueueReview(request.TaskKey, request.AttemptId, request.Report);
    }
}
