using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.Operator;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects.Settings;

public partial class ProjectSettingsService
{
    private static string RouteKey(string type, string step) => type + ":" + step;

    private static ProjectSettings WithReviewRouteRevision(ProjectSettings settings, string type, string step)
    {
        var revisions = new Dictionary<string, Guid>(settings.ReviewRouteRevisions ?? [], StringComparer.OrdinalIgnoreCase)
        {
            [RouteKey(type, step)] = Guid.NewGuid(),
        };
        return settings with { ReviewRouteRevisions = revisions };
    }

    internal StepRouteSnapshot PreviewStepRoute(string project, string type, string step)
        => ReadStepRoute(Get(project), type, step);

    private static StepRouteSnapshot ReadStepRoute(ProjectSettings settings, string type, string step)
    {
        var configured = PipelineTypeSettings.ForType(settings, type)?.PipelineSteps?.GetValueOrDefault(step);
        var consumer = settings.ModelSelectionOverrides?.GetValueOrDefault(ModelConsumerForStep(step));
        var selection = consumer?.ByPipelineType?.GetValueOrDefault(type)?.ByStep?.GetValueOrDefault(step);
        var revision = OperatorAdmissionJournal.Digest(new
        {
            Step = configured,
            Selection = selection,
            Parent = consumer is null ? null : consumer with { ByStep = null, ByPipelineType = null },
            Type = consumer?.ByPipelineType?.GetValueOrDefault(type) is { } entry ? entry with { ByStep = null } : null,
            Revision = settings.ReviewRouteRevisions?.GetValueOrDefault(RouteKey(type, step)),
        });
        return new(type, step, revision, configured, selection);
    }

    internal RouteWriteResult WriteStepRoute(string project, ConfirmedRouteRequest request, string operation,
        TimeProvider clock, ReviewRouteUsageReceipt? usage, DateTimeOffset? approvedUntil = null, Func<bool>? hostSupported = null)
    {
        var before = request.Step!;
        var routeKey = RouteKey(before.PipelineType, before.Step);
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            var current = _cache.GetValueOrDefault(key) ?? new();
            var experiments = new Dictionary<string, ReviewRouteCanary>(current.ReviewRouteCanaries ?? [],
                StringComparer.OrdinalIgnoreCase);
            var experiment = experiments.GetValueOrDefault(routeKey);
            var own = experiment?.RequestId == request.Id;
            var writeKey = request.Id.ToString("N") + ":" + operation;
            var writes = new Dictionary<string, ReviewRouteUsageReceipt?>(current.ReviewRouteWrites ?? []);
            if (writes.TryGetValue(writeKey, out var savedUsage))
            {
                if (ResolveStorePath() is { } path) AtomicJsonFileWriter.FlushDirectory(path);
                return new("applied", savedUsage);
            }
            if (clock.GetUtcNow() >= (approvedUntil ?? request.ExpiresAt)) return new("request-expired");
            var snapshot = ReadStepRoute(current, before.PipelineType, before.Step);
            var expected = operation == "undo" && own ? experiment!.AppliedRevision ?? before.Revision : before.Revision;
            if (snapshot.Revision != expected) return new("target-changed");
            var updated = current;
            switch (operation)
            {
                case "apply":
                    if (experiments.Values.Any(trial => trial.Status == "apply" && trial.ExpiresAt > clock.GetUtcNow()))
                        return new("canary-active");
                    experiments[routeKey] = new(request.Id, request.Route, request.ExpiresAt, before.Revision, Status: operation, RunnerId: request.Host.RunnerId);
                    break;
                case "extend" when own && experiment is { Status: "apply", ClaimedAttempt: not null } && usage?.AttemptId == experiment.ClaimedAttempt
                    && ConfirmedRouteRequests.CanExtend(request.Route, usage):
                    updated = WithTypedPipelineStep(current, before.PipelineType, before.Step,
                        (snapshot.Setting ?? new PipelineStepSetting()) with
                        {
                            CliType = request.Route.Cli, Model = request.Route.Model,
                            ThinkingLevel = request.Route.Thinking, PinMode = request.Route.Pin,
                        });
                    updated = WithModelSelectionStepOverride(updated, before.PipelineType, before.Step,
                        (snapshot.Selection ?? new ModelSelectionOverride()) with
                        {
                            Primary = new SelectionRoute(request.Route.Cli, request.Route.Model, request.Route.Thinking),
                            PinMode = request.Route.Pin,
                        });
                    updated = WithReviewRouteRevision(updated, before.PipelineType, before.Step);
                    experiments[routeKey] = experiment with
                    {
                        Status = operation, Usage = usage,
                        AppliedRevision = ReadStepRoute(updated, before.PipelineType, before.Step).Revision,
                    };
                    break;
                case "undo" when own && experiment is { Status: "apply" or "extend" }:
                    if (experiment.Status == "extend")
                    {
                        updated = WithTypedPipelineStep(current, before.PipelineType, before.Step, before.Setting);
                        updated = WithModelSelectionStepOverride(updated, before.PipelineType, before.Step, before.Selection);
                        updated = WithReviewRouteRevision(updated, before.PipelineType, before.Step);
                    }
                    experiments[routeKey] = experiment with { Status = operation };
                    break;
                default:
                    return new("canary-evidence-unavailable");
            }
            writes.Add(writeKey, usage);
            if (hostSupported?.Invoke() == false) return new("host-route-unsupported");
            PersistScopedRoute(key, current, updated with { ReviewRouteCanaries = experiments, ReviewRouteWrites = writes });
            return new("applied", usage);
        }
    }

    internal static ReviewPlanDto StampReviewRouteRequests(ProjectSettings settings, string type, ReviewPlanDto plan)
    {
        if (settings.ReviewRouteCanaries is not { Count: > 0 } experiments) return plan;
        return plan with
        {
            Commands = plan.Commands.Select(command =>
                command.ExecutionKind == ReviewCommandKinds.AgentAspect &&
                experiments.GetValueOrDefault(RouteKey(type, command.StepId)) is { Status: "apply", ClaimedAttempt: null } trial
                    && trial.BaselineRevision == ReadStepRoute(settings, type, command.StepId).Revision
                ? command with { RouteCanaryOccurrence = trial.RequestId }
                : command).ToArray(),
        };
    }

    private static ReviewRouteCanary? CurrentCanary(ProjectSettings settings, string type, ReviewCommandDto command,
        string runner, DateTimeOffset now)
    {
        if (command.RouteCanaryOccurrence is not { } id ||
            settings.ReviewRouteCanaries?.GetValueOrDefault(RouteKey(type, command.StepId)) is not
                { Status: "apply", ClaimedAttempt: null } trial ||
            trial.RequestId != id || trial.RunnerId != runner || trial.ExpiresAt <= now ||
            trial.BaselineRevision != ReadStepRoute(settings, type, command.StepId).Revision)
            return null;
        return trial;
    }

    internal ReviewPlanDto SelectReviewCanaries(string project, string type, string runner, ReviewPlanDto plan,
        Func<string, string, bool> accepted, DateTimeOffset now)
    {
        var settings = Get(project);
        return plan with
        {
            Commands = plan.Commands.Select(command =>
            {
                if (CurrentCanary(settings, type, command, runner, now) is not { } trial ||
                    !accepted(trial.Route.Cli, trial.Route.Model))
                    return command with { RouteCanaryOccurrence = null };
                return command with
                {
                    FileName = trial.Route.Cli, CliType = trial.Route.Cli, Model = trial.Route.Model,
                    ThinkingLevel = trial.Route.Thinking, ModelSelection = null, RouteCanaryPin = trial.Route.Pin,
                };
            }).ToArray(),
        };
    }

    internal bool TryClaimReviewCanaries(string project, string type, string runner, string attempt,
        ReviewPlanDto plan, TimeProvider clock)
    {
        var commands = plan.Commands.Where(command => command.RouteCanaryOccurrence is not null).ToArray();
        if (commands.Length == 0) return true;
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            var current = _cache.GetValueOrDefault(key);
            if (current?.ReviewRouteCanaries is not { } experiments) return false;
            var updated = new Dictionary<string, ReviewRouteCanary>(experiments, StringComparer.OrdinalIgnoreCase);
            foreach (var command in commands)
            {
                if (CurrentCanary(current, type, command, runner, clock.GetUtcNow()) is not { } trial) return false;
                updated[RouteKey(type, command.StepId)] = trial with { ClaimedAttempt = attempt };
            }
            PersistScopedRoute(key, current, current with { ReviewRouteCanaries = updated });
            return true;
        }
    }

    private void PersistScopedRoute(string key, ProjectSettings previous, ProjectSettings next)
    {
        if (ResolveStorePath() is null)
            throw new OperatorAdmissionException(503, "project-settings-authority-unavailable");
        var existed = _cache.ContainsKey(key);
        _cache[key] = next;
        try { Persist(requireDurability: true); }
        catch (DirectoryDurabilityException)
        {
            // The replacement landed. Replays confirm its directory before replying.
            throw;
        }
        catch
        {
            if (existed) _cache[key] = previous;
            else _cache.Remove(key);
            _version--;
            throw;
        }
    }
}
