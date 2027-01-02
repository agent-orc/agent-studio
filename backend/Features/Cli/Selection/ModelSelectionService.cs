using System.Globalization;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.Cli;

/// <summary>
/// One consumer's selection question plus the host facts only the caller
/// knows: occupied slots, the claiming host's model acceptance and a lazy
/// correctness floor. A <paramref name="Preview"/> call plans the same route
/// but writes no ledger receipt, so a read-only forecast never changes routing.
/// </summary>
public sealed record ModelSelectionCall(
    SelectionRequest Request,
    string ExecutionPath,
    int OccupiedSlots = 0,
    Func<string, string?, bool>? HostAccepts = null,
    Func<string, string?, bool>? HostAcceptsFallback = null,
    Func<ModelRoutingTier?>? CorrectnessFloor = null,
    string? DecisionKey = null,
    bool RecordEveryCall = true,
    bool Preview = false,
    Func<string?, QuotaSnapshot?>? SnapshotOverride = null,
    string? TeamMemberCategory = null)
{
    public ModelQualificationDecision? Qualification { get; init; }
    internal bool CheckCardRoute { get; init; }
    internal Func<string, string?, bool>? OneShotHostAccepts { get; init; }
    public Func<string, string?, ModelAcceptanceAdmission>? HostAdmission { get; init; }

    /// <summary>The selection call behind a legacy admission request (adapter until MS-6).</summary>
    public static ModelSelectionCall FromAdmission(QuotaAdmissionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new ModelSelectionCall(
            new SelectionRequest
            {
                Consumer = ConsumerFor(request.ExecutionPath, request.SameClassOnly),
                Project = request.ProjectName,
                // A remote review claim rechecks quota for a route already frozen
                // in its ReviewAttempt. Consumer defaults must not replace it.
                IsExplicitPin = request.ExecutionPath == "remote-review-claim",
                StepId = request.StepId,
                TaskKey = request.TaskKey,
                WorkClass = request.WorkClass,
                AccountBindings = request.AccountBindings,
                Pins = new SelectionPins(request.CliType, request.Model, request.ThinkingLevel, request.PinMode),
                Required = new SelectionRequirements(SameClassOnly: request.SameClassOnly),
                Host = request.ClaimingHost is null ? null : new SelectionHost(request.ClaimingHost),
            },
            request.ExecutionPath,
            request.OccupiedSlots,
            request.ModelAccepted,
            request.FallbackModelAccepted);
    }

    private static string ConsumerFor(string executionPath, bool sameClassOnly) => executionPath switch
    {
        "local-coding-launch" or "remote-coding-claim" or "remote-model-rejection" => SelectionConsumers.Coding,
        "merge-resolver" => SelectionConsumers.MergeResolver,
        "remote-project-chat" => SelectionConsumers.Chat,
        "card-creation" => SelectionConsumers.CardCreation,
        _ when sameClassOnly => SelectionConsumers.ReviewAspect,
        _ => SelectionConsumers.OneShot(executionPath),
    };
}

/// <summary>The shared planner result and its legacy admission view, which the existing launch code applies.</summary>
public sealed record ModelSelectionDecision(SelectionResult Result, QuotaAdmissionPlan Admission)
{
    internal bool MissingQuotaEvidence { get; init; }
    public TeamMemberRouteEvidence? TeamMemberRouting { get; init; }
    public SelectionPinMode PinMode { get; init; }
    public bool HasContinuation { get; init; }
    public string? QuotaSubscriptionKey { get; init; }
}

/// <summary>
/// The selection boundary every CLI launch path asks before it starts a
/// route (Dossier model-selection-and-fallback, MS-5). Tests replace it with
/// a spy to prove a consumer goes through it.
/// </summary>
public interface IModelSelectionService
{
    ModelSelectionDecision Select(ModelSelectionCall call);

    bool IsOperatorSwitchActive(string? cliType);
    /// <param name="cause">One of <see cref="ProviderCallCauses"/>, decided by <see cref="ProviderOutagePolicy"/>.</param>
    bool RecordExecution(string? selectionId, string? provider, string cause) => false;
    void RecordCodingStart(string? selectionId, DateTime startedAt) { }
}

/// <summary>Collects the selection facts, asks the pure planner and writes the ledger.</summary>
public sealed class ModelSelectionService : IModelSelectionService
{
    private readonly QuotaService _quota;
    private readonly CliQuotaCapsService _caps;
    private readonly CliQuotaFallbackService _fallback;
    private readonly CliQuotaWaitPolicyService _waitPolicy;
    private readonly ProjectSettingsService _projectSettings;
    private readonly BetterCandidateService _betterCandidates;
    private readonly CliFallbackPreferenceService? _preference;
    private readonly ModelRoutingPolicyRegistry? _routing;
    private readonly IModelSelectionLedger? _ledger;
    private readonly ModelSelectionPolicyStore? _policy;
    private readonly TimeProvider _timeProvider;
    private readonly ITokenPricing? _pricing;
    private readonly ProviderRoutingHealth? _health;
    private readonly Review.V1ReviewExecutorRegistry? _executors;
    private readonly Runner.RunnerIdentity? _localRunner;
    private readonly Func<CardMoveService>? _cardMoves;
    private readonly CardMoveStore? _distribution;
    private readonly object _receiptSync = new();
    private readonly Dictionary<string, string> _receiptIds = new(StringComparer.Ordinal);

    public ModelSelectionService(
        QuotaService quota,
        CliQuotaCapsService caps,
        CliQuotaFallbackService fallback,
        CliQuotaWaitPolicyService waitPolicy,
        ProjectSettingsService projectSettings,
        TimeProvider? timeProvider = null,
        BetterCandidateService? betterCandidates = null,
        CliFallbackPreferenceService? preference = null,
        ModelRoutingPolicyRegistry? routing = null,
        IModelSelectionLedger? ledger = null,
        ModelSelectionPolicyStore? policy = null,
        ITokenPricing? pricing = null,
        ProviderRoutingHealth? health = null,
        Func<CardMoveService>? cardMoves = null,
        CardMoveStore? distribution = null,
        Review.V1ReviewExecutorRegistry? executors = null,
        Runner.RunnerIdentity? localRunner = null)
    {
        _quota = quota;
        _caps = caps;
        _fallback = fallback;
        _waitPolicy = waitPolicy;
        _projectSettings = projectSettings;
        _betterCandidates = betterCandidates ?? new BetterCandidateService();
        _preference = preference;
        _routing = routing;
        _ledger = ledger;
        _policy = policy;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pricing = pricing;
        _health = health;
        _cardMoves = cardMoves;
        _distribution = distribution;
        _executors = executors;
        _localRunner = localRunner;
    }

    /// <summary>AGT-5244: the windows whose active reset-tail allowance lifts the coding reserve.</summary>
    private Func<string, string, string?, DateTime?, bool>? ReserveLifted(DateTime now)
    {
        IReadOnlyList<TailAllowance> allowances;
        try { allowances = _distribution?.ReadAllowances() ?? []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException)
        {
            // Without readable allowances the reserve stays; admission is never widened on doubt.
            return null;
        }
        var active = allowances.Where(allowance => allowance.Status == DistributionMoveStatus.Active
            && allowance.Applied && now < allowance.Until).ToArray();
        return active.Length == 0 ? null : (cli, window, subscription, reset) =>
            active.Any(allowance => allowance.Lifts(cli, subscription, window, reset, now));
    }

    public void RecordCodingStart(string? selectionId, DateTime startedAt)
    {
        if (selectionId is not null) _ledger?.RecordCodingStart(selectionId, startedAt);
    }

    public bool RecordExecution(string? selectionId, string? provider, string cause)
    {
        var added = selectionId is not null && _ledger?.RecordExecution(selectionId, cause) == true;
        if ((added || selectionId is null) && !string.IsNullOrWhiteSpace(provider)) _health?.Observe(provider, cause);
        return added;
    }

    internal ModelSelectionExecutionStatus RecordTaskServerExecution(ModelSelectionLedger ledger, ModelRouteExecutionReport report)
    {
        var status = ledger.RecordTaskServerExecution(report, out var provider);
        if (provider is not null) _health?.Observe(provider, report.EffectiveCause);
        return status;
    }

    public bool IsOperatorSwitchActive(string? cliType)
        => _preference?.Get(cliType ?? CliTypes.Claude).Active == true;

    private ModelSelectionDecision SelectTeamMember(ModelSelectionCall call, SelectionRequest request, SelectionFacts facts,
        ConsumerModelPolicy? policy, ProviderPreference? preference)
    {
        var category = call.TeamMemberCategory ?? policy?.Category ?? TeamMemberModelCategory.Default;
        var thinking = request.Pins.ThinkingLevel ?? TeamMemberModelCategory.DefaultThinking;
        var preferred = preference is not null
            && ProviderPreferencePolicy.EndReason(preference, _timeProvider.GetUtcNow(),
                facts.SnapshotFor(preference.Provider)) is null
            ? preference.Provider : null;
        // A benchmark or hiring occurrence carries an explicit hard pin. Use the same
        // admission planner as other hard pins before considering the category ranking.
        facts = facts with { Routing = null, OperatorSwitch = null, ActiveSwitch = null, ConfiguredFallbacks = null };
        if (request.Pins.Mode == SelectionPinMode.Hard)
        {
            var pinned = ModelSelectionPlanner.Plan(request, facts);
            return new(pinned, QuotaAdmissionPlan.From(pinned)) { PinMode = SelectionPinMode.Hard };
        }
        // The category ranking owns the alternatives. The existing planner admits each
        // exact candidate against provider health, host acceptance, and model quota.
        foreach (var candidate in TeamMemberModelCategory.Rank(category, thinking, facts.NowUtc, _pricing, preferred))
        {
            var route = candidate.Route;
            var snapshot = facts.SnapshotFor(route.CliType);
            var modelQuota = SelectionQuotaMath.ForModel(snapshot, route.Model);
            if (modelQuota?.Windows.Any(window => window.UsedPct is not null
                    && (window.ResetAt is null || window.ResetAt > facts.NowUtc)) != true
                || facts.HostAccepts?.Invoke(route.CliType, route.Model) != true)
                continue;
            var plan = ModelSelectionPlanner.Plan(request with { Pins = new(route.CliType, route.Model, thinking) }, facts);
            if (!plan.ShouldLaunch || plan.Route != route) continue;

            var release = candidate.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown";
            var price = candidate.PricePerMillion!.Value.ToString(CultureInfo.InvariantCulture);
            var reason = $"Token Economy tier {category}. Newest eligible release ({release}), then lowest list price "
                + $"({price} USD for 1M input plus 1M output tokens at {thinking} thinking).";
            var result = plan with { Rule = "team-member-category", Reason = reason };
            return new(result, QuotaAdmissionPlan.From(result))
            {
                TeamMemberRouting = new(category, candidate.ReleaseDate, candidate.PricePerMillion, reason),
            };
        }

        var unassigned = new SelectionRoute("", null, thinking);
        var wait = new SelectionResult
        {
            Outcome = SelectionOutcome.Wait, Primary = unassigned, Route = unassigned, Rule = "team-member-category",
            Reason = $"No priced model in Token Economy tier {category} supports {thinking} thinking and has both host acceptance and quota.",
        };
        return new(wait, QuotaAdmissionPlan.From(wait)) { TeamMemberRouting = new(category, null, null, wait.Reason) };
    }

    public ModelSelectionDecision Select(ModelSelectionCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var request = call.Request;
        if (request.PipelineType is null && request.TaskMode is not null)
            request = request with { PipelineType = PipelineTypes.Resolve(request.TaskType, request.TaskMode) };
        var project = string.IsNullOrWhiteSpace(request.Project)
            ? null
            : _projectSettings.Get(request.Project);
        var step = PipelineCatalogue.FindStep(request.StepId);
        var stepSettings = PipelineTypeSettings.ForType(project, request.PipelineType)?.PipelineSteps
            ?.GetValueOrDefault(request.StepId ?? "");
        var summaryDefault = step?.WorkClass == SelectionWorkClasses.Summary && OneShotEffortDial.IsOneShot(request.Consumer);
        request = request with
        {
            WorkClass = request.WorkClass ?? step?.WorkClass ?? SelectionWorkClasses.ForConsumer(request.Consumer),
            IsExplicitPin = request.IsExplicitPin || (step is not null && !summaryDefault)
                || !string.IsNullOrWhiteSpace(stepSettings?.Model)
                || !string.IsNullOrWhiteSpace(stepSettings?.CliType),
            Pins = stepSettings?.PinMode == "hard" ? request.Pins with { Mode = SelectionPinMode.Hard } : request.Pins,
        };
        if (step?.WorkClass is SelectionWorkClasses.Review or SelectionWorkClasses.Grade)
            request = request with
            {
                Consumer = step.WorkClass == SelectionWorkClasses.Grade ? SelectionConsumers.ReviewGrade : SelectionConsumers.ReviewAspect,
                Required = request.Required with { SameClassOnly = true },
            };
        var consumer = OneShotEffortDial.IsOneShot(request.Consumer) ? "one-shot" : request.Consumer;
        var workspacePolicy = _policy?.Get();
        var consumerPolicy = workspacePolicy?.Consumers.GetValueOrDefault(consumer);
        var teamMember = consumer == SelectionConsumers.TeamMember;
        var projectOverride = teamMember ? null : project?.ModelSelectionOverrides?.GetValueOrDefault(consumer);
        projectOverride = projectOverride?.ByPipelineType?.GetValueOrDefault(
            request.PipelineType ?? PipelineTypes.Task) ?? projectOverride;
        if (request.StepId is not null)
            projectOverride = projectOverride?.ByStep?.GetValueOrDefault(request.StepId) ?? projectOverride;
        var preferred = projectOverride?.Primary ?? consumerPolicy?.Primary?.ToSelectionRoute();
        var useDial = OneShotEffortDial.Applies(request, consumerPolicy, projectOverride);
        if (useDial)
        {
            preferred = OneShotEffortDial.Primary;
            request = request with { WorkClass = SelectionWorkClasses.Summary };
        }
        if (!teamMember && !request.IsExplicitPin && call.Qualification is null
            && request.Continuation is null && preferred is not null)
            request = request with { Pins = new SelectionPins(preferred.CliType, preferred.Model,
                preferred.ThinkingLevel, request.Pins.Mode) };
        if (projectOverride?.PinMode == "hard")
            request = request with { Pins = request.Pins with { Mode = SelectionPinMode.Hard } };
        IReadOnlyList<SelectionRoute>? configuredFallback = projectOverride?.Fallbacks
            ?? (request.IsExplicitPin ? null
                : consumerPolicy?.Fallbacks?.Routes.Select(route => route.ToSelectionRoute()).ToArray());
        var explicitKey = $"{request.Pins.Model}:{request.Pins.ThinkingLevel}";
        var modelFallbacks = workspacePolicy?.ModelFallbacks;
        if (modelFallbacks is not null && modelFallbacks.TryGetValue(explicitKey, out var explicitFallback))
            configuredFallback = [explicitFallback];
        if (request.Continuation is not null) configuredFallback = null;
        var routing = _fallback.RoutingFacts();
        // Automatic alternatives must be published Token Economy pairs. Legacy
        // profiles still supply primary preferences, but cannot invent equivalence.
        var profile = routing.Profile;
        routing = routing with { Profile = cli => profile(cli) is { } preferredProfile
            ? preferredProfile with { FallbackCliType = null, FallbackModel = null, FallbackThinkingLevel = null }
            : null };
        // The dial publishes both routes for summary, independently of catalogue equivalence.
        if (useDial)
            configuredFallback = [OneShotEffortDial.Alternative];
        else if (configuredFallback is not null)
            configuredFallback = configuredFallback.Where(candidate =>
                routing.Equivalence?.Routes.Any(pair => pair.FromCliType == request.Pins.CliType
                    && pair.FromModel == request.Pins.Model && pair.FromThinkingLevel == request.Pins.ThinkingLevel
                    && pair.ToCliType == candidate.CliType && pair.ToModel == candidate.Model
                    && pair.ToThinkingLevel == candidate.ThinkingLevel) == true).ToArray();
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var active = _ledger?.GetActive(request);
        var bindings = request.AccountBindings;
        SelectionAccountBinding? BindingFor(string cli) => bindings?.FirstOrDefault(binding => binding.Provider == cli);
        if (bindings is not null && active is not null
            && (active.AccountQuota?.Binding is not { } priorBinding || priorBinding != BindingFor(active.To.CliType)
                || active.QuotaSubscriptionKey != BindingFor(active.From.CliType)?.SubscriptionKey))
            active = null;
        var snapshotOverride = bindings is null ? call.SnapshotOverride : null;
        // Freeze account evidence once per provider for this decision. Display
        // rows can contain old probe errors and are never routing facts.
        var quotaEvidence = new Dictionary<string, QuotaRoutingEvidence>(StringComparer.OrdinalIgnoreCase);
        QuotaRoutingEvidence EvidenceFor(string cli)
        {
            if (!quotaEvidence.TryGetValue(cli, out var evidence))
                quotaEvidence[cli] = evidence = bindings is null ? _quota.GetRoutingEvidence(cli)
                    : _quota.GetRoutingEvidence(cli, BindingFor(cli)?.SubscriptionKey);
            return evidence;
        }
        string? AccountWait(string cli) => snapshotOverride is not null ? null : EvidenceFor(cli).Kind switch
        {
            QuotaRoutingEvidenceKind.MultipleAccounts => $"Waiting for an account binding: multiple {cli} accounts report quota.",
            QuotaRoutingEvidenceKind.UnresolvedBinding => $"Waiting for a current canonical {cli} account binding on this role.",
            QuotaRoutingEvidenceKind.Missing when bindings is not null => $"Waiting for a fresh {cli} quota reading for the bound account.",
            _ => null,
        };
        string RecoveryAction(string cli)
        {
            var (reading, failed) = _quota.LastHostObservations(cli);
            return QuotaRecoveryText.Facts(cli, reading, failed, now)
                + " On an execution host, sign in to the current account and refresh quota";
        }
        string? Unavailable(string cli) => _health?.UnavailableReason(cli)
            ?? (bindings is null && snapshotOverride is null && EvidenceFor(cli).Kind == QuotaRoutingEvidenceKind.Missing
                ? RecoveryAction(cli) : null);
        var dialHosts = useDial ? call.OneShotHostAccepts : null;
        if (call.ExecutionPath == Runner.CodingSelectionCalls.ExecutionPath && call.HostAdmission is null
            && call.HostAccepts is null && _localRunner is { } local && _executors is { } registry
            && registry.CurrentInstanceId(local.RunnerId) is { } instance)
            call = call with { HostAdmission = (cli, model) => registry.ModelAdmission(local.RunnerId, instance, cli, model) };
        var facts = new SelectionFacts
        {
            NowUtc = now,
            Caps = _caps,
            PaceFor = (cli, window) => workspacePolicy?.PaceFor(cli, window) ?? QuotaPace.Steady,
            ShortStepReservePoints = workspacePolicy?.ShortStepReservePoints ?? 10,
            ReserveLifted = ReserveLifted(now),
            ProviderUnavailable = Unavailable,
            AccountQuotaUnavailable = AccountWait,
            SnapshotFor = snapshotOverride ?? (cli => string.IsNullOrWhiteSpace(cli) ? null : EvidenceFor(cli).Snapshot),
            Routing = routing,
            ConfiguredFallbacks = configuredFallback,
            OccupiedSlots = call.OccupiedSlots,
            WaitPolicy = _waitPolicy.Resolve(project),
            OperatorSwitch = _preference?.Get(request.Pins.CliType ?? CliTypes.Claude),
            FallbackProviderAllowed = cli => _preference?.Get(cli).Active != true,
            HostAdmission = call.HostAdmission,
            HostAccepts = dialHosts ?? call.HostAccepts,
            HostAcceptsFallback = dialHosts ?? call.HostAcceptsFallback,
            OlderReleaseSibling = useDial || _routing is null ? null : _routing.OlderReleaseSibling,
            Tiers = _routing?.Policy.Tiers ?? [],
            NormalizeModelId = ModelMetadataRegistry.NormalizeId,
            CorrectnessFloor = call.CorrectnessFloor,
            ActiveSwitch = active,
            ReturnBelowCapPoints = workspacePolicy?.Hysteresis.ReturnBelowCapPoints ?? 10,
            MinDwellMinutes = workspacePolicy?.Hysteresis.MinDwellMinutes ?? 30,
            CostGuardFactor = consumerPolicy?.CostGuardFactor ?? workspacePolicy?.CostGuardFactor ?? 2.0,
            PricePerMTok = model => string.IsNullOrWhiteSpace(model) ? null
                : _pricing?.Estimate(model, 0, 0, 0, 0).PriceBasis is { } price
                    ? price.InputPerMillion + price.OutputPerMillion : null,
        };

        if (teamMember)
            return SelectTeamMember(call, request, facts, consumerPolicy, workspacePolicy?.ProviderPreference);

        // A temporary substitute can resume if ordinary fresh admission still blocks the card.
        // Both plans see the same host and quota evidence. Only the chosen plan gets a receipt.
        var substitute = call.CheckCardRoute ? request.Continuation : null;
        if (substitute is not null) request = request with { Continuation = null };

        // AGT-4746: a provider preference moves a fresh coding selection to its equivalent on the
        // preferred provider, as the operator switch does for this one call. Without a usable
        // equivalent the card keeps the decision it would get without the preference.
        var providerPreference = workspacePolicy?.ProviderPreference;
        var preferenceSwitch = ProviderPreferencePolicy.SwitchFor(providerPreference, request, _timeProvider.GetUtcNow(),
            cli => facts.SnapshotFor(cli));
        var onPreferredProvider = preferenceSwitch is null ? null
            : ModelSelectionPlanner.Plan(request, facts with { OperatorSwitch = preferenceSwitch });
        var result = onPreferredProvider is { Outcome: SelectionOutcome.Fallback }
                     && string.Equals(onPreferredProvider.Route.CliType, providerPreference!.Provider, StringComparison.OrdinalIgnoreCase)
            ? onPreferredProvider with
            {
                Reason = $"{onPreferredProvider.Reason}; provider preference {providerPreference.Provider}"
                    + (providerPreference.Until is { } until ? $" until {until:yyyy-MM-ddTHH:mm}Z" : "")
                    + (providerPreference.UntilUsedPercent is { } limit ? $" or {limit} percent quota" : ""),
            }
            : ModelSelectionPlanner.Plan(request, facts);
        if (substitute is not null && result.Outcome != SelectionOutcome.Primary)
        {
            request = request with { Continuation = substitute };
            result = ModelSelectionPlanner.Plan(request, facts);
        }
        string? moveRefusal = null;
        CardMove? move = null;
        if (request.Consumer == SelectionConsumers.Coding && request.TaskKey is not null)
        {
            try { move = _cardMoves?.Invoke().ForSelection(request, call.Preview); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // A failed preference lookup or receipt repair must leave ordinary admission available.
                SilentCatch.Note(ex, "ModelSelectionService: distribution move lookup failed");
            }
        }
        if (move is not null)
        {
            var moved = ModelSelectionPlanner.Plan(request, facts with
            {
                OperatorSwitch = new CliFallbackPreference(move.From.CliType, true, move.SetAt, move.Until),
                ActiveSwitch = null,
            });
            if (moved.Outcome == SelectionOutcome.Fallback && moved.Rule != SelectionRules.HostCapability
                && moved.Route == new SelectionRoute(move.TargetCli, move.Model, move.ThinkingLevel)
                && moved.Primary == move.From)
                result = moved with { Rule = "team-distribution", Reason = $"{moved.Reason}; distribution move {move.Id}", ReturnToPrimaryAt = move.Until };
            else
                moveRefusal = $"distribution move {move.Id} refused: {moved.Rule}, no usable target route";
        }
        // Missing account evidence has an explicit recovery action. It must not
        // renew a provider-unavailable wait on every pickup tick. The planner
        // still chooses any usable equivalent before this recovery is surfaced.
        var missingQuotaEvidence = bindings is null && snapshotOverride is null && result.Outcome == SelectionOutcome.Wait
            && result.Rule is SelectionRules.Capacity or SelectionRules.Pin
            && EvidenceFor(result.Primary.CliType).Kind == QuotaRoutingEvidenceKind.Missing
            && _health?.UnavailableReason(result.Primary.CliType) is null;
        if (missingQuotaEvidence)
            result = result with
            {
                Outcome = SelectionOutcome.Refused,
                Reason = $"Recovery required: {RecoveryAction(result.Primary.CliType)}; then retry selection. No permitted equivalent is available.",
                RetryAt = null,
            };
        if (moveRefusal is not null) result = result with { Reason = $"{result.Reason}; {moveRefusal}" };
        result = result with { EquivalentRoutes = useDial ? [OneShotEffortDial.Alternative]
            : routing.Equivalence?.Routes.Where(pair =>
            pair.FromCliType == result.Primary.CliType && pair.FromModel == result.Primary.Model
            && pair.FromThinkingLevel == result.Primary.ThinkingLevel
            && (!request.Required.SameClassOnly || routing.Equivalence.SameCapabilityClass(pair.FromModel, pair.ToModel)))
            .Select(pair => new SelectionRoute(pair.ToCliType, pair.ToModel, pair.ToThinkingLevel)).Distinct().ToArray() ?? [] };
        var subscriptionKey = BindingFor(result.Primary.CliType)?.SubscriptionKey
            ?? facts.SnapshotFor(result.Primary.CliType)?.SubscriptionKey;
        var evidenceProvider = result.ShouldLaunch ? result.Route.CliType : result.Primary.CliType;
        if (BindingFor(evidenceProvider) is { } binding)
        {
            var observed = EvidenceFor(evidenceProvider).Snapshot;
            result = result with { AccountQuota = new(binding, observed?.FetchedAt,
                observed is null ? null : observed.FetchedAt + _quota.AdmissionTtl(observed)) };
        }
        // Temporary distribution selections must not enter fallback hysteresis.
        var returnedToCardRoute = substitute is not null && request.Continuation is null
            && result.Outcome == SelectionOutcome.Primary;
        var retained = returnedToCardRoute && call.Qualification is { } original
            ? original with { SelectionSource = "task-override" } : call.Qualification;
        var qualification = retained?.ForLaunch(result.Route.CliType, result.Route.Model, result.Route.ThinkingLevel);
        if (qualification?.Dial is not null && result.ShouldLaunch)
        {
            var reason = result.IsFallback
                ? $"{qualification.Reason.TrimEnd('.')} after a switch ({result.Reason.TrimEnd('.')})."
                : qualification.Reason;
            qualification = qualification with { Reason = reason };
            result = result with { Reason = reason };
        }
        var entry = result.Rule == "team-distribution"
            ? new SelectionLedgerEntry(ModelSelectionLedger.NewId(), now, SelectionLedgerKinds.Selected,
                request.Consumer, request.Host?.HostId, request.Project, request.PipelineType, request.StepId, request.TaskKey,
                request.AttemptId, request.Round, call.ExecutionPath, result.Primary, result.Route, result.Rule, result.Reason,
                result.Quota, result.Equivalence, null, result.ReturnToPrimaryAt)
            : result.Outcome == SelectionOutcome.Primary && active is not null
            && (request.Continuation is null || active.From == result.Route)
            ? new SelectionLedgerEntry(
                ModelSelectionLedger.NewId(), now,
                SelectionLedgerKinds.Returned, request.Consumer, request.Host?.HostId,
                request.Project, request.PipelineType, request.StepId, request.TaskKey,
                request.AttemptId, request.Round, call.ExecutionPath, active.To, result.Route,
                active.Rule, moveRefusal is null ? "Returned to the primary route after the quota return rule cleared."
                    : $"Returned to the primary route after the quota return rule cleared; {moveRefusal}.",
                result.Quota, result.Equivalence, null, null) { ClosesId = active.Id }
            : result.Outcome == SelectionOutcome.Primary && (call.RecordEveryCall || useDial || move is not null)
                ? new SelectionLedgerEntry(ModelSelectionLedger.NewId(), now,
                    SelectionLedgerKinds.Selected, request.Consumer, request.Host?.HostId,
                    request.Project, request.PipelineType, request.StepId, request.TaskKey,
                    request.AttemptId, request.Round, call.ExecutionPath, result.Primary, result.Route,
                    result.Rule, result.Reason, result.Quota, result.Equivalence, null, null)
            : result.Outcome == SelectionOutcome.Fallback && active?.Rule == result.Rule
                && active.From == result.Primary && active.To == result.Route
                ? (call.RecordEveryCall || useDial || move is not null)
                    ? new SelectionLedgerEntry(ModelSelectionLedger.NewId(), now,
                        SelectionLedgerKinds.Selected, request.Consumer, request.Host?.HostId,
                        request.Project, request.PipelineType, request.StepId, request.TaskKey,
                        request.AttemptId, request.Round, call.ExecutionPath, result.Primary, result.Route,
                        result.Rule, result.Reason, result.Quota, result.Equivalence, null, null)
                    : null
                : SelectionLedgerEntry.For(
            request, result, call.ExecutionPath,
            ModelSelectionLedger.NewId(), now);
        if (entry is not null && _ledger is not null && !call.Preview)
        {
            entry = entry with
            {
                Dial = qualification?.Dial,
                Reason = qualification?.Dial is not null && result.ShouldLaunch ? qualification.Reason : entry.Reason,
                FromPricePerMTok = facts.PricePerMTok(entry.From.Model),
                ToPricePerMTok = facts.PricePerMTok(entry.To.Model),
                AdmissionOutcome = result.Outcome,
                QuotaSubscriptionKey = subscriptionKey,
                AccountQuota = result.AccountQuota,
                ExecutorId = request.ExecutorId,
                EffortDial = useDial ? OneShotEffortDial.Evidence(result.Route) : null,
                DistributionMoveId = move?.Id,
            };
            try
            {
                if (string.IsNullOrWhiteSpace(call.DecisionKey))
                {
                    _ledger.Record(entry);
                    result = result with { LedgerId = entry.Id };
                }
                else
                {
                    // Preflight and dispatch can select the same remote claim twice.
                    var key = string.Join("|", call.ExecutionPath, call.DecisionKey,
                        request.Project, request.TaskKey, request.Host?.HostId, request.ExecutorId,
                        result.Outcome, result.Rule, move?.Id, result.Primary, result.Route, subscriptionKey, result.AccountQuota,
                        System.Text.Json.JsonSerializer.Serialize(result.Quota?.WindowPaces));
                    lock (_receiptSync)
                    {
                        if (!_receiptIds.TryGetValue(key, out var id))
                        {
                            _ledger.Record(entry);
                            id = entry.Id;
                            if (_receiptIds.Count >= 4096) _receiptIds.Clear();
                            _receiptIds[key] = id;
                        }
                        result = result with { LedgerId = id };
                    }
                }
            }
            catch (Exception ex)
            {
                // Recording must not change an already planned launch route.
                SilentCatch.Note(ex, "ModelSelectionService: selection receipt write failed");
            }
        }
        else if (entry is null && result.Outcome == SelectionOutcome.Fallback
                 && active?.To == result.Route)
        {
            result = result with { LedgerId = active.Id };
        }

        var admission = QuotaAdmissionPlan.From(result) with
        {
            Qualification = qualification,
            ContinuesSession = request.Continuation is not null,
            ReturnedToCardRoute = returnedToCardRoute,
            BetterCandidates = _betterCandidates.FindRoute(
                result.Route.Model,
                result.Route.ThinkingLevel,
                project?.BenchmarkCapabilityClass),
        };
        return new ModelSelectionDecision(result, admission)
        {
            MissingQuotaEvidence = missingQuotaEvidence,
            PinMode = request.Pins.Mode,
            HasContinuation = request.Continuation is not null,
            QuotaSubscriptionKey = subscriptionKey,
        };
    }
}
