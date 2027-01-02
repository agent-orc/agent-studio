using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;
using AgentStudio.Shared;
using RunAttemptDto = AgentStudio.Shared.RunAttemptDto;

namespace AgentStudio.Tasks;

public partial class TaskMutationService
{
    private readonly AttemptAuthorityService? _routingAuthority;
    private readonly PickupLockFile? _pickupLocks;

    private static readonly string[] RoutingFields =
    [
        "cliType", "agent", "model", "thinkingLevel", "pinMode", "modelExplicit",
        "thinkingLevelExplicit", "sessionName", "useOwnSession", "nextRoundRouteSetAt",
    ];

    private T WithRoutingCard<T>(TaskInfo known, Func<TaskInfo, RunAttemptDto?, bool, T> action, T refused)
    {
        using var lane = _laneMutex.TryAcquireStrict(known.WatchPath);
        if (lane is null) return refused;
        using var mark = LeaseEndpoints.TryEnterCardAdmission(known, "routing-write", out _);
        if (mark is null) return refused;

        T ReadAndWrite(RunAttemptDto? attempt, bool leased)
        {
            using var routing = AcquireRoutingLock(known.FolderPath);
            var current = ReadCurrentRoutingCard(known);
            if (current is null || !File.Exists(Path.Combine(known.FolderPath, "task.json"))) return refused;
            var busy = leased || _pickupLocks?.HasLiveOwner(known.FolderPath) == true
                || current.Phase is LifecyclePhases.ExecutionRunning or LifecyclePhases.ExecutionStalled
                    or LifecyclePhases.IntakeRunning or LifecyclePhases.PostProcessingRunning;
            return action(current, attempt, busy);
        }

        return _routingAuthority is null ? ReadAndWrite(null, false)
            : _routingAuthority.WithRoutingFence(TaskIdentity.AuthorityKey(known), ReadAndWrite);
    }

    private bool WithUnclaimedRoutingCard(TaskInfo known, Func<TaskInfo, bool> write)
        => WithRoutingCard(known, (card, _, busy) => !busy && write(card), false);

    private bool WriteRoutingFields(TaskInfo card, Dictionary<string, object> fields)
    {
        // Reapplying a field or editing only the pin must preserve a pending round.
        bool Changed(string field, string? current) =>
            fields.TryGetValue(field, out var value)
            && !string.Equals(value as string ?? "", current ?? "", StringComparison.Ordinal);

        if (card.NextRoundRouteSetAt.HasValue && !fields.ContainsKey("nextRoundRouteSetAt")
            && (Changed("cliType", card.CliType) || Changed("model", card.Model)
                || Changed("thinkingLevel", card.ThinkingLevel)))
            fields["nextRoundRouteSetAt"] = JsonSerializer.SerializeToElement<DateTime?>(null);
        fields["routingRevision"] = Guid.NewGuid();
        var obsolete = RejectionIsObsolete(card,
            fields.TryGetValue("cliType", out var cli) ? cli as string : card.CliType,
            fields.TryGetValue("model", out var model) ? model as string : card.Model);
        return TaskJsonFile.UpdateFields(card.FolderPath, fields, _logger, _keyFileWriter,
            removeField: obsolete ? RemoteDispatchRejectionStore.FieldName : null);
    }

    /// <summary>AGT-5515: every stored route change drops an obsolete refusal in the same write.</summary>
    private static bool RejectionIsObsolete(TaskInfo card, string? cli, string? model)
        => card.State == TaskStates.Ready && DispatchRejectionRoutePolicy.IsObsolete(
            card.RemoteDispatchRejection, card.CliType, card.Model, cli, model);

    internal CardRouteSnapshot? PreviewCardRoute(string card, string watchPath)
    {
        var known = _scanner.FindJob(card, watchPath);
        return known is null ? null : WithRoutingCard<CardRouteSnapshot?>(known,
            (current, attempt, busy) => busy || !IsRouteTarget(current) ? null : Snapshot(current, attempt), null);
    }

    internal RouteWriteResult WriteCardRoute(string card, string watchPath, ConfirmedRouteRequest request,
        string operation, TimeProvider clock, DateTimeOffset? approvedUntil = null, Func<bool>? hostSupported = null)
    {
        var known = _scanner.FindJob(card, watchPath);
        if (known is null) return new("target-changed");
        return WithRoutingCard(known, (current, attempt, busy) =>
        {
            var fields = TaskJsonFile.ReadFields(Path.Combine(current.FolderPath, "task.json"));
            var marker = "routeRequest:" + request.Id.ToString("N") + ":" + operation;
            if (fields.ContainsKey(marker))
            {
                AtomicJsonFileWriter.FlushDirectory(Path.Combine(current.FolderPath, "task.json"));
                return new RouteWriteResult("applied");
            }
            if (clock.GetUtcNow() >= (approvedUntil ?? request.ExpiresAt)) return new("request-expired");
            if (busy || !IsRouteTarget(current)) return new("card-claimed");
            var snapshot = Snapshot(current, attempt, fields);
            var before = request.Card!;
            var expected = operation == "undo"
                ? TupleRevision(ProposedTuple(request.Route, before), request.Id.ToString("N")) : before.Revision;
            if (snapshot.AttemptId != before.AttemptId || snapshot.Fence != before.Fence ||
                snapshot.Epoch != before.Epoch || snapshot.Lane != before.Lane ||
                snapshot.Revision != expected)
                return new("target-changed");

            foreach (var field in RoutingFields) fields.Remove(field);
            var tuple = operation == "undo" ? before.Tuple : ProposedTuple(request.Route, before);
            foreach (var field in tuple) fields[field.Key] = field.Value;
            string? Written(string field) => tuple.TryGetValue(field, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (RejectionIsObsolete(current, Written("cliType"), Written("model")))
                fields.Remove(RemoteDispatchRejectionStore.FieldName);
            fields["routingRevision"] = JsonSerializer.SerializeToElement(
                operation == "undo" ? Guid.NewGuid().ToString("N") : request.Id.ToString("N"));
            fields[marker] = JsonSerializer.SerializeToElement(true);
            if (hostSupported?.Invoke() == false) return new("host-route-unsupported");
            TaskJsonFile.Write(Path.Combine(current.FolderPath, "task.json"), fields, _keyFileWriter);
            RoutingUpdated(current);
            return new("applied");
        }, new RouteWriteResult("card-claimed"));
    }

    private static Dictionary<string, JsonElement> ProposedTuple(ScopedRoute route, CardRouteSnapshot before)
    {
        var fields = new Dictionary<string, JsonElement>(before.Tuple, StringComparer.Ordinal);
        void Set<T>(string field, T value) => fields[field] = JsonSerializer.SerializeToElement(value);
        if (!string.Equals(before.Cli, route.Cli, StringComparison.OrdinalIgnoreCase)) Set("sessionName", "");
        Set("cliType", route.Cli);
        Set("agent", route.Cli);
        Set("model", route.Model);
        Set("thinkingLevel", route.Thinking);
        fields.Remove("nextRoundRouteSetAt");
        Set("pinMode", route.Pin);
        Set("modelExplicit", true);
        Set("thinkingLevelExplicit", true);
        return fields;
    }

    private static string TupleRevision(Dictionary<string, JsonElement> tuple, string? token) =>
        OperatorAdmissionJournal.Digest(new { token, fields = tuple.OrderBy(field => field.Key, StringComparer.Ordinal).ToArray() });

    private static bool IsRouteTarget(TaskInfo card) => OperatorOperationCatalog.QueueLanes.Contains(card.State);

    private static CardRouteSnapshot Snapshot(TaskInfo card, RunAttemptDto? attempt,
        Dictionary<string, JsonElement>? fields = null)
    {
        fields ??= TaskJsonFile.ReadFields(Path.Combine(card.FolderPath, "task.json"));
        var tuple = RoutingFields.Where(fields.ContainsKey).ToDictionary(key => key, key => fields[key]);
        var token = fields.TryGetValue("routingRevision", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var revision = TupleRevision(tuple, token);
        return new(card.State, attempt?.AttemptId, attempt?.LastFence ?? 0, attempt?.AuthorityEpoch ?? 0,
            revision, card.CliType, tuple);
    }
}
