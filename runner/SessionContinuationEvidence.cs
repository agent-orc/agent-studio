using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class SessionContinuationEvidence
{
    internal static SessionContinuationLedgerEntry Build(
        PersistedRunnerSlot slot,
        GitWorkspace workspace,
        WorktreeTeardownResult teardown,
        string host,
        string provider)
    {
        var usage = ReadWorkerEvidence(slot.WorkerDirectory,
            slot.InputSessionId is null ? 0 : slot.PreviousSession?.TotalTokens);
        bool hasHome;
        string? home;
        try { hasHome = TaskCleanContextStore.TryGetExistingHome(provider, slot.TaskKey, out home); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            hasHome = false;
            home = null;
        }
        var resumed = slot.InputSessionId is not null;
        var result = DurableAgentProcess.Attach(slot).ReadResult();
        var startedAt = slot.ProcessStartedAtUtc ?? slot.Lease.AcquiredAt;
        var finishedAt = result?.CompletedAtUtc ?? DateTime.UtcNow;
        return new SessionContinuationLedgerEntry(
            FencedAttemptId(slot),
            slot.TaskKey,
            provider,
            workspace.RepositoryUrl ?? string.Empty,
            workspace.RepoPath,
            workspace.WorkBranch,
            teardown.ImmutableResultRef ?? teardown.Branch,
            teardown.ResultSha,
            hasHome ? host + "|" + home : null,
            slot.InputSessionId,
            usage.SessionId ?? slot.InputSessionId,
            slot.ResumeDecision ?? "fresh-run",
            slot.ResumeRejectionReason,
            slot.MechanicalDelta is not null,
            Math.Min(1, (slot.PreviousSession?.MechanicalResumesUsed ?? 0) + (resumed && slot.MechanicalDelta is not null ? 1 : 0)),
            null,
            null,
            null,
            usage.TotalTokens,
            Math.Max(0, (finishedAt - startedAt).TotalSeconds),
            DateTime.UtcNow, Model: slot.RunSpec?.Model, ThinkingLevel: slot.RunSpec?.ThinkingLevel,
            IntegrationConflictResolved: teardown.IntegrationConflictResolved);
    }

    /// <summary>
    /// The attempt id the Task Server fenced for this slot. The completion
    /// request sends the lease's attempt id and the server rejects continuation
    /// evidence whose attempt id differs from it. Since AGT-2985
    /// <see cref="RunnerStateStore.Create"/> already sets the slot's id from the
    /// lease, but a slot persisted by an older runner on the legacy plane still
    /// carries the lease id (there is no run id there), so the lease's id wins
    /// here; the slot's id is the fallback for a lease without one.
    /// </summary>
    internal static string FencedAttemptId(PersistedRunnerSlot slot)
        => string.IsNullOrWhiteSpace(slot.Lease.AttemptId) ? slot.AttemptId : slot.Lease.AttemptId;

    internal static (string? SessionId, long? TotalTokens) ReadWorkerEvidence(
        string workerDirectory, long? priorSessionTokens = 0)
    {
        var logPath = Path.Combine(workerDirectory, "output.jsonl");
        if (!File.Exists(logPath)) return (ReadParentSessionId(workerDirectory), null);
        string? sessionId = null;
        long turns = 0;
        long cumulative = 0;
        long? baseline = priorSessionTokens;
        var observed = false;
        try
        {
            foreach (var line in File.ReadLines(logPath))
            {
                try
                {
                    var output = JsonSerializer.Deserialize<DetachedJobLogLine>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (output?.Stream != "stdout") continue;
                    sessionId = ProviderOutputEvidenceExtractor.Extract(output.Text).SessionId ?? sessionId;
                    if (MechanicalTokenUsage.TryRead(output.Text, out var tokens, out var isCumulative))
                    {
                        observed = true;
                        if (isCumulative)
                        {
                            baseline ??= tokens;
                            cumulative = Math.Max(cumulative, tokens - baseline.Value);
                        }
                        else turns += tokens;
                    }
                }
                catch (JsonException) { /* An incomplete final line cannot create usage. */ }
            }
        }
        catch (IOException) { /* Keep evidence from complete lines. */ }
        catch (UnauthorizedAccessException) { /* Keep evidence from complete lines. */ }
        return (sessionId ?? ReadParentSessionId(workerDirectory),
            observed ? Math.Max(turns, cumulative) : null);
    }

    private static string? ReadParentSessionId(string workerDirectory)
    {
        if (!Path.GetFileName(workerDirectory).StartsWith("resume-", StringComparison.Ordinal))
            return null;
        var parent = Path.GetDirectoryName(workerDirectory);
        if (parent is null) return null;
        var logPath = Path.Combine(parent, "output.jsonl");
        if (!File.Exists(logPath)) return null;
        string? sessionId = null;
        try
        {
            foreach (var line in File.ReadLines(logPath))
            {
                try
                {
                    var output = JsonSerializer.Deserialize<DetachedJobLogLine>(line,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (output?.Stream == "stdout")
                        sessionId = ProviderOutputEvidenceExtractor.Extract(output.Text).SessionId ?? sessionId;
                }
                catch (JsonException) { /* Ignore an incomplete final line. */ }
            }
        }
        catch (IOException) { /* Keep the session id already read. */ }
        catch (UnauthorizedAccessException) { /* Keep the session id already read. */ }
        return sessionId;
    }
}
