namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    internal Task RecordCpuSampleAsync(string actor, CancellationToken ct)
        => InWriteTransactionAsync((connection, transaction) =>
            AuditAsync(connection, transaction, actor, "diagnostics.cpu-sample.requested", "server", _serverId, "{}", ct), ct);
}
