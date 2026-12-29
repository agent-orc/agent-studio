namespace AgentStudio.Deploy;

public sealed partial class QuickMasterService
{
    private static readonly string[] Steps = ["trial", "waiting", "restart"];

    private DeployOutcome<string> RecordStep(View view, QuickChangeRecord record, QuickMasterJob job, string step)
    {
        if (job.ServerCommit is null || !IsSwitching(record))
            return DeployOutcome<string>.Conflict("Confirm this server switch first.");
        var next = Array.IndexOf(Steps, step);
        var previous = Array.IndexOf(Steps, job.Step);
        if (next <= previous) return DeployOutcome<string>.Ok(job.State);
        if (next != previous + 1) return DeployOutcome<string>.Conflict("Report the earlier step first.");
        if (step == "restart" && job.Kind == Switch
            && (deploy.DeploySettings(view.Project)?.QuickScope != QuickScopes.InterfaceAndServer
                || QuickChangeWatchPolicy.Decide(evidence.Read(record, Cards(view.Project)[record.CardKey].FirstOrDefault())) is
                    { State: QuickChangeStates.TakenBack }))
            return DeployOutcome<string>.Conflict("Studio stopped the change before the restart.");
        var message = step switch
        {
            "trial" => "Trial start",
            "waiting" => "Waiting for a quiet moment",
            _ => "Restart",
        };
        var updated = record with
        {
            Job = job with { Step = step, AtUtc = Now },
            States = [.. record.States, new(message, Now)],
        };
        Save(updated, record.State, record.Reason);
        if (step == "restart") _restartUntil = Now.AddMinutes(3);
        return DeployOutcome<string>.Ok(job.State);
    }

    // The old process announces the interruption. The process that comes up starts with no notice.
    // Read the durable job on the first poll only. Other tabs share the same deadline.
    private DateTime? _restartUntil;

    public bool Restarting()
    {
        lock (_gate)
        {
            if (_restartUntil is null)
            {
                _restartUntil = DateTime.MinValue;
                if (Read() is { } view && view.Records.FirstOrDefault(IsSwitching)?.Job is
                    { Step: "restart" } job && QuickMasterPolicy.Same(job.PreviousServerCommit, view.Studio.ServerCommit))
                    _restartUntil = job.AtUtc.AddMinutes(3);
            }
            return Now < _restartUntil.Value;
        }
    }

    internal QuickChangeRecord? ServerSource(string id)
    {
        lock (_gate)
        {
            return Read() is { } view && Find(view, id) is
                { Server: true, Job: { Kind: Switch, State: QuickMasterJobStates.Switching } } record
                ? record : null;
        }
    }
}
