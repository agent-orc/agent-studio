using System.Text.Json;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.Execution;

/// <summary>Builds the executor and capability choice from the host's containment decision.</summary>
public static class AttemptExecutionChoices
{
    /// <summary>
    /// The coding and review daemons start a detached worker process and the
    /// gate daemon runs its commands as bounded processes, in every containment
    /// mode (SM-11: the detached worker stays a process until provider attempt
    /// tokens exist). The containment capability that admitted the claim is
    /// recorded beside the executor.
    /// </summary>
    public static AttemptExecutionChoice ForDaemonWorker(AttemptContainmentDecision decision, DateTime chosenAt)
    {
        var capability = AttemptContainmentCapability.Describe(decision);
        return new AttemptExecutionChoice(AttemptExecutorKinds.Process, capability.Key,
            capability.Identity ?? "unknown", decision.Enforced, Truncate(decision.Reason), chosenAt);
    }

    /// <summary>The work-container route runs the attempt in a container with the selected pinned image.</summary>
    public static AttemptExecutionChoice ForWorkContainer(bool enforced, string reason, string image, DateTime chosenAt)
        => new(AttemptExecutorKinds.Container, CapabilityProtocol.AttemptContainment,
            ContainmentVerdict.Container.ToString().ToLowerInvariant(), enforced, Truncate(reason), chosenAt, image);

    private static string Truncate(string value) => value.Length <= 400 ? value : value[..400];
}

/// <summary>
/// Persists the choice on the host before it is recorded on the Task Server
/// and before launch. A daemon that restarts before launch reads its persisted
/// choice instead of deciding again, so a retried record is a replay and never
/// a conflict. A lost reply is retried. Only a definitive refusal of the
/// attempt authority (stale fence, another choice, unknown attempt, identity
/// mismatch) stops the launch. The choice is evidence beside the lease, not
/// authority: a Task Server that does not map the route yet (an older release)
/// or a record that still fails after the retries is logged, and the launch
/// continues with the host-persisted choice.
/// </summary>
public sealed class AttemptExecutionChoiceRecorder(string stateDirectory, Action<string> log, TimeProvider? clock = null)
{
    public const int RecordAttempts = 3;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(14);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Directory { get; } = Path.Combine(stateDirectory, "execution-choices");

    public async Task<AttemptExecutionChoice> RecordBeforeLaunchAsync(
        string role, AttemptExecutionKey key, Func<DateTime, AttemptExecutionChoice> choose,
        Func<AttemptExecutionChoice, CancellationToken, Task> record, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var path = PathFor(role, key);
        var choice = TryRead(path) ?? Persist(path, choose(_clock.GetUtcNow().UtcDateTime));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await record(choice, ct);
                log($"execution-choice recorded role={role} attempt={key.AttemptId} fence={key.Fence} " +
                    $"executor={choice.Executor} capability={choice.Capability}:{choice.CapabilityIdentity}");
                return choice;
            }
            catch (TaskServerException ex) when (IsRouteAbsent(ex))
            {
                log($"execution-choice not recorded role={role} attempt={key.AttemptId}: this Task Server does not map the route; launch continues");
                return choice;
            }
            catch (Exception ex) when (attempt < RecordAttempts && !ct.IsCancellationRequested
                && RemoteRunnerDaemon.IsTransientServerFault(ex))
            {
                log($"execution-choice record retry {attempt} role={role} attempt={key.AttemptId}: {ex.Message}");
                await (delay ?? Task.Delay)(TimeSpan.FromSeconds(attempt), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !IsAuthorityRefusal(ex))
            {
                log($"execution-choice not recorded role={role} attempt={key.AttemptId} fence={key.Fence}: " +
                    $"{ex.GetType().Name}: {ex.Message}; launch continues with the host-persisted choice");
                return choice;
            }
        }
    }

    /// <summary>An older v1 Task Server answers an unmapped route with an empty 404; the monolith names its absence.</summary>
    public static bool IsRouteAbsent(TaskServerException exception)
        => exception.StatusCode == 404 && exception.ErrorCode is null or RouteAbsenceContract.ErrorCode;

    /// <summary>True when the Task Server refused the choice for this lease and fence.</summary>
    public static bool IsAuthorityRefusal(Exception exception)
        => exception is TaskServerException { StatusCode: 403 or 404 or 409 } refused && !IsRouteAbsent(refused);

    public AttemptExecutionChoice? Read(string role, AttemptExecutionKey key) => TryRead(PathFor(role, key));

    private string PathFor(string role, AttemptExecutionKey key)
        => Path.Combine(Directory, $"{role}-{WorkerCgroup.Sanitize(key.AttemptId)}-f{key.Fence}.json");

    private static AttemptExecutionChoice? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<AttemptExecutionChoice>(File.ReadAllText(path), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private AttemptExecutionChoice Persist(string path, AttemptExecutionChoice choice)
    {
        AttemptExecutionContract.Validate(choice);
        System.IO.Directory.CreateDirectory(Directory);
        Prune();
        var temporary = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(choice, Json));
        File.Move(temporary, path, overwrite: true);
        return choice;
    }

    /// <summary>Choices are needed only until the attempt launched; old files are removed.</summary>
    private void Prune()
    {
        var cutoff = _clock.GetUtcNow().UtcDateTime - Retention;
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            try { if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
