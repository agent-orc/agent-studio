using System.Globalization;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.RunnerProtocol;

/// <summary>Persists host preparation holds with the card across lease releases and lane moves.</summary>
internal sealed class CodingPreparationHolds(TimelineLog timeline, TimeProvider clock)
{
    private const string Field = "codingPreparationHolds";

    private sealed record Generation(DateTime? ReadyAt, string? BaseRef, string? BaseSha, string? IntentId, DateTime? IntentSavedAt);
    private sealed record HostFailure(string AttemptId, ReviewPlanFailure Failure);
    private sealed record State(Generation Generation, Dictionary<string, HostFailure> Hosts);

    internal ReviewPlanFailure? Waiting(TaskInfo task, string host)
    {
        var state = Read(task.FolderPath);
        if (state is null || state.Generation != CurrentGeneration(task.FolderPath, task.PendingIntent))
            return null;
        return state.Hosts.GetValueOrDefault(HostKey(host))?.Failure is { } failure
            && failure.Waits(Now) ? failure : null;
    }

    internal void PrepareForClaim(TaskInfo task)
    {
        var state = Read(task.FolderPath);
        if (state is null) return;
        var generation = CurrentGeneration(task.FolderPath, task.PendingIntent);
        if (state.Generation != generation)
            TaskJsonFile.UpdateFieldOrThrow(task.FolderPath, Field, new State(generation, []));
    }

    internal bool Recorded(string folder, string host, string attemptId)
        => Read(folder)?.Hosts.GetValueOrDefault(HostKey(host))?.AttemptId == attemptId;

    internal void Record(TaskInfo task, string host, string attemptId, string detail, PendingIntent? claimedIntent)
    {
        var folder = task.FolderPath;
        var generation = CurrentGeneration(folder, claimedIntent);
        var key = HostKey(host);
        var state = Read(folder);
        var hosts = state?.Generation == generation ? state.Hosts : [];
        var prior = hosts.GetValueOrDefault(key);
        if (prior?.AttemptId != attemptId)
        {
            var reason = RemoteClaimFailureBudget.NormalizeReason(CredentialRedactor.Redact(detail));
            prior = new HostFailure(attemptId, CodingPreparationFailure.Next(prior?.Failure, reason, Now));
            hosts[key] = prior;
            TaskJsonFile.UpdateFieldOrThrow(folder, Field, new State(generation, hosts));
        }
        if (prior.Failure.RetryAtUtc is not null) return;

        var entry = new TimelineEvent
        {
            Ts = Now,
            Kind = TimelineEventKinds.CodingPreparationHeld,
            Actor = TimelineActors.System,
            RunId = attemptId,
            Summary = $"Coding on {host} is held after {prior.Failure.Count} repository preparation failures.",
            Details = new()
            {
                ["host"] = host,
                ["attempts"] = prior.Failure.Count.ToString(CultureInfo.InvariantCulture),
                ["reason"] = prior.Failure.Reason,
            },
        };
        if (!timeline.Append(folder, entry, evt => evt.Kind == entry.Kind && evt.RunId == attemptId))
            throw new IOException("The coding preparation hold timeline entry could not be saved.");
    }

    /// <summary>Drops the hold of one host: its failures belonged to the host, not to the card.</summary>
    internal void Forgive(TaskInfo task, string host)
    {
        if (Read(task.FolderPath) is { } state && state.Hosts.Remove(HostKey(host)))
            TaskJsonFile.UpdateFieldOrThrow(task.FolderPath, Field, state);
    }

    private Generation CurrentGeneration(string folder, PendingIntent? intent)
    {
        var readyAt = timeline.ReadAll(folder).LastOrDefault(evt =>
            evt.Kind == TimelineEventKinds.LaneChanged
            && evt.Details?.GetValueOrDefault("to") == TaskStates.Ready
            && evt.Details.GetValueOrDefault(LaneChangeCauses.DetailKey) is not
                (LaneChangeCauses.LeaseRecovery or LaneChangeCauses.ClaimEnvironmentRetry))?.Ts;
        var pinned = ContinuationBaseStore.Read(folder);
        return new(readyAt, pinned?.Ref, pinned?.CommitSha, intent?.IntentId, intent?.SavedAt);
    }

    private static State? Read(string folder)
    {
        var path = Path.Combine(folder, "task.json");
        if (!File.Exists(path)) return null;
        var fields = TaskJsonFile.ReadFields(path);
        return fields.TryGetValue(Field, out var value) ? value.Deserialize<State>(TaskJsonFile.ReadOpts) : null;
    }

    internal static string Host(string? hostname, string runnerId)
        => string.IsNullOrWhiteSpace(hostname) ? runnerId : hostname.Trim();

    private static string HostKey(string host) => host.ToLowerInvariant();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
