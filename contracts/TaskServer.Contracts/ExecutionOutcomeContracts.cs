using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public enum ExecutionAttemptKind
{
    Coding,
    Review,
}

public enum ExecutionOutcomeKind
{
    AuthenticationFailure,
    QuotaExceeded,
    ProviderRejectedRequest,
    InvalidModelOrConfiguration,
    LaunchFailure,
    CliCrash,
    Timeout,
    OutOfMemory,
    TransportLoss,
    HostShutdown,
    LeaseLoss,
    OperatorCancellation,
    InvalidSession,
    ExplicitAgentBlocker,
    SuccessfulCompletion,
    ProtocolInconclusive,
    MechanicalFallback,
    TransientModelCapacity,
    ProviderSignInExpired,
}

public enum ExecutionRecoveryAction
{
    ResumeSameSession,
    RetryHandoff,
    RetryReviewAttemptOnSameSubject,
    StartFreshAttemptFromSalvage,
    WaitForCapabilityRecovery,
    AskForHumanInput,
    TerminateHonestly,
}

public enum ExecutionTransportState
{
    Connected,
    Degraded,
    Lost,
}

public enum ExecutionSessionState
{
    Unsupported,
    Unknown,
    Active,
    Resumable,
    Invalid,
}

public enum DurableOutputState
{
    Missing,
    LocalOnly,
    Published,
    Acknowledged,
}

public enum OutcomeConfidence
{
    Low,
    Medium,
    High,
}

public sealed record ImmutableReviewSubject(
    string RepositoryIdentity,
    string? ResultSha = null,
    string? ArtifactDigest = null)
{
    private static readonly Regex GitObjectId = new(
        @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ContentDigest = new(
        @"\A(?:sha256:)?[0-9a-f]{64}\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(RepositoryIdentity)
        && (GitObjectId.IsMatch(ResultSha ?? string.Empty)
            || ContentDigest.IsMatch(ArtifactDigest ?? string.Empty));
}

public sealed record ExecutionRawFacts(
    string AttemptId,
    ExecutionAttemptKind AttemptKind,
    string? ProviderTerminalEvent = null,
    string? FinalAssistantOutput = null,
    string? StdOut = null,
    string? StdErr = null,
    int? ExitCode = null,
    int? Signal = null,
    bool LaunchFailed = false,
    bool TimedOut = false,
    bool OomKilled = false,
    bool OperatorCancelled = false,
    bool HostShutdown = false,
    bool LeaseLost = false,
    ExecutionTransportState TransportState = ExecutionTransportState.Connected,
    ExecutionSessionState SessionState = ExecutionSessionState.Unsupported,
    string? SessionId = null,
    DurableOutputState DurableOutputState = DurableOutputState.Missing,
    string? DurableOutputReference = null,
    int SameSessionResumeAttempts = 0,
    int FreshSalvageAttempts = 0,
    ImmutableReviewSubject? ReviewSubject = null,
    string? EffectiveCliType = null,
    string? EffectiveModel = null,
    string? EffectiveThinkingLevel = null,
    IReadOnlyList<string>? ObservedModels = null,
    int ModelCapacityRetryAttempts = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SkillDeliveryFailure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? WorkflowDeliveryFailure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CodexSandboxFailure = null);

/// <summary>
/// Safe provider refusal evidence. The request and raw response are deliberately
/// excluded: operators need the provider code, parameter, and message only.
/// </summary>
public sealed record ProviderRequestRejection(
    string? Code,
    string? Parameter,
    string Message,
    int? HttpStatus = null);

public sealed record ModelUsageMismatch(
    string PinnedModel,
    IReadOnlyList<string> ObservedModels);

public sealed record ExecutionOutcomeDecision(
    string ClassifierVersion,
    ExecutionOutcomeKind Outcome,
    ExecutionRecoveryAction RecoveryAction,
    OutcomeConfidence Confidence,
    string? Ambiguity,
    bool IsInfrastructureOutcome,
    bool ConsumesProductDefectBudget,
    bool ConsumesCompletionBudget,
    bool ConsumesCodingReworkBudget,
    bool InvokesCodingModel,
    ExecutionRawFacts RawFacts,
    string? Detail = null,
    ProviderRequestRejection? ProviderRejection = null,
    ModelUsageMismatch? ModelMismatch = null);

public sealed record ProviderOutputEvidence(
    string? TerminalEvent,
    string? FinalAssistantOutput,
    string? SessionId,
    bool ProviderReportedCompletion,
    bool ProviderReportedFailure,
    string? FailureMessage = null,
    IReadOnlyList<string>? ObservedModels = null);

/// <summary>
/// Shared terminal-outcome adapter for Remote coding and review execution.
/// It treats sentinels and exit codes as evidence among the complete process,
/// provider, transport, session, lease, and durable-output facts.
/// </summary>
public static class ExecutionOutcomeAdapter
{
    public const string Version = "execution-outcome/v1";
    public const int MaxSameSessionResumeAttempts = 1;
    public const int MaxModelCapacityRetryAttempts = 3;
    public const int MaxFreshSalvageAttempts = 1;

    private static readonly Regex Sentinel = new(
        @"\[\[\s*TASK[\s_-]*(?<keyword>DONE|BLOCKED|NEEDS[\s_-]*INPUT|NOOP)\s*(?::\s*(?<reason>[^\]]*?))?\s*\]\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InvalidConfiguration = new(
        @"(?:invalid|unknown|unsupported)\s+(?:model|configuration|config)|model\s+(?:not\s+found|does\s+not\s+exist)|configuration\s+error",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InvalidSession = new(
        @"(?:session|thread)\s+(?:is\s+)?(?:invalid|expired|not\s+found|cannot\s+be\s+resumed)|invalid\s+(?:session|thread)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OutOfMemory = new(
        @"(?:out\s+of\s+memory|oom(?:\s*killed)?|memory\s+limit\s+exceeded|cannot\s+allocate\s+memory)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProviderCompleted = new(
        @"""type""\s*:\s*""(?:result|turn\.completed|response\.completed)""|""subtype""\s*:\s*""success""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProviderFailed = new(
        @"""type""\s*:\s*""(?:error|turn\.failed|response\.failed)""|""subtype""\s*:\s*""error[^""]*""|""is_error""\s*:\s*true|""status""\s*:\s*""(?:error|failed|failure)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ClaudeUnrecognizedModel = new(
        @"\[claude-code:unrecognized_model\]\s*(?<payload>\{[^\r\n]*\})?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ExecutionOutcomeDecision Classify(ExecutionRawFacts facts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(facts.AttemptId);
        if (facts.SameSessionResumeAttempts < 0 || facts.ModelCapacityRetryAttempts < 0 || facts.FreshSalvageAttempts < 0)
            throw new ArgumentOutOfRangeException(nameof(facts), "Recovery attempt counters cannot be negative.");

        var providerFailed = ProviderFailed.IsMatch(facts.ProviderTerminalEvent ?? string.Empty);
        var providerFailureEvent = providerFailed
            ? facts.ProviderTerminalEvent
            : null;
        var failedStdOut = (providerFailed || facts.ExitCode is < 0 or > 0)
                           && string.IsNullOrWhiteSpace(facts.FinalAssistantOutput)
            ? facts.StdOut
            : null;
        var diagnostic = Join(providerFailureEvent, facts.StdErr, failedStdOut);
        var allOutput = Join(diagnostic, facts.FinalAssistantOutput, facts.StdOut);
        var sentinel = LastSentinel(
            string.IsNullOrWhiteSpace(facts.FinalAssistantOutput)
                ? facts.StdOut ?? string.Empty
                : facts.FinalAssistantOutput);

        // An honest terminal (exit 0 + any explicit sentinel) must never be
        // overridden by regex matches on diagnostic narrative. Agent CLIs stream
        // their working text over stderr, so a run that merely discusses "out of
        // memory" or "quota" would otherwise be misclassified as infrastructure.
        // Hard facts such as OomKilled, LeaseLost, timeout, and transport loss
        // still win because they are observations rather than text.
        var honestTerminal = facts.ExitCode == 0 && sentinel is not null;

        if (facts.LeaseLost)
            return Decide(facts, ExecutionOutcomeKind.LeaseLoss, OutcomeConfidence.High,
                "The current fence no longer owns the attempt.", infrastructure: true);
        if (facts.HostShutdown)
            return Decide(facts, ExecutionOutcomeKind.HostShutdown, OutcomeConfidence.High, null, infrastructure: true);
        if (facts.OperatorCancelled)
            return Decide(facts, ExecutionOutcomeKind.OperatorCancellation, OutcomeConfidence.High, null, infrastructure: true);
        if (facts.TransportState == ExecutionTransportState.Lost)
            return Decide(facts, ExecutionOutcomeKind.TransportLoss, OutcomeConfidence.High, null, infrastructure: true);
        if (facts.AttemptKind == ExecutionAttemptKind.Coding && facts.WorkflowDeliveryFailure is { } workflowFailure)
            return Decide(facts, ExecutionOutcomeKind.ExplicitAgentBlocker, OutcomeConfidence.High,
                null, infrastructure: false, detail: workflowFailure);
        if (facts.TimedOut)
            return Decide(facts, ExecutionOutcomeKind.Timeout, OutcomeConfidence.High, null, infrastructure: true);
        if (facts.OomKilled || (!honestTerminal && OutOfMemory.IsMatch(diagnostic)))
            return Decide(facts, ExecutionOutcomeKind.OutOfMemory, OutcomeConfidence.High, null, infrastructure: true);
        if (!honestTerminal && facts.Signal is null
            && string.Equals(facts.EffectiveCliType, "claude", StringComparison.OrdinalIgnoreCase)
            && ProviderAccessClassifier.IsClaudeSignInExpired(facts.ExitCode ?? 1,
                facts.StdOut ?? providerFailureEvent, facts.StdErr))
            return Decide(facts, ExecutionOutcomeKind.ProviderSignInExpired, OutcomeConfidence.High, null,
                infrastructure: true,
                detail: facts.StdErr?.Trim() == ProviderAccessClassifier.InteractiveClaudeUnsupported
                    ? ProviderAccessClassifier.InteractiveClaudeUnsupported : ProviderAccessClassifier.ClaudeSignInExpiredDetail);
        if (facts.SessionState == ExecutionSessionState.Invalid || (!honestTerminal && InvalidSession.IsMatch(diagnostic)))
            return Decide(facts, ExecutionOutcomeKind.InvalidSession, OutcomeConfidence.High, null, infrastructure: true);
        if (TryClassifyClaudeUnrecognizedModel(diagnostic, facts.EffectiveModel, out var unrecognized))
        {
            return BuildProviderRejection(facts, unrecognized, modelMismatch: null);
        }
        if (TryModelMismatch(facts.EffectiveModel, facts.ObservedModels, out var mismatch))
        {
            var observed = string.Join(", ", mismatch.ObservedModels);
            var rejection = new ProviderRequestRejection(
                "model_mismatch",
                "model",
                $"Pinned model '{mismatch.PinnedModel}' was not used; provider reported {observed}.");
            return BuildProviderRejection(facts, rejection, mismatch);
        }
        if (!honestTerminal
            && ProviderRequestRejectionClassifier.TryClassify(
                diagnostic,
                out var providerRejection))
        {
            // execution.outcome.classified is durable. Persist only the bounded,
            // safe refusal fields, never a provider frame that could grow to
            // include a request body or credential-bearing metadata.
            return BuildProviderRejection(facts, providerRejection, modelMismatch: null);
        }
        var providerAccess = ProviderAccessClassifier.ClassifyRun(
            facts.ExitCode ?? (providerFailed ? 1 : 0),
            Join(providerFailureEvent, facts.StdOut),
            facts.StdErr,
            completedSuccessfully: honestTerminal);
        if (!honestTerminal
            && facts.Signal is null
            && providerAccess.Kind == ProviderAccessEvidenceKind.RateLimited)
            return Decide(facts, ExecutionOutcomeKind.QuotaExceeded, OutcomeConfidence.High, null,
                infrastructure: true, detail: providerAccess.Detail);
        if (!honestTerminal
            && facts.Signal is null
            && providerAccess.Kind == ProviderAccessEvidenceKind.ModelCapacity)
            return Decide(facts, ExecutionOutcomeKind.TransientModelCapacity, OutcomeConfidence.High, null, infrastructure: true);
        if (!honestTerminal && providerAccess.Kind == ProviderAccessEvidenceKind.AuthenticationFailure)
            return Decide(facts, ExecutionOutcomeKind.AuthenticationFailure, OutcomeConfidence.High, null, infrastructure: true);
        if (!honestTerminal && InvalidConfiguration.IsMatch(diagnostic))
            return Decide(facts, ExecutionOutcomeKind.InvalidModelOrConfiguration, OutcomeConfidence.High, null, infrastructure: true);
        if (facts.AttemptKind == ExecutionAttemptKind.Coding && facts.EffectiveCliType == "codex"
            && facts.CodexSandboxFailure is { } sandboxFailure)
            return Decide(facts, ExecutionOutcomeKind.LaunchFailure, OutcomeConfidence.High,
                null, infrastructure: true, detail: sandboxFailure);
        if (facts.LaunchFailed)
            return Decide(facts, ExecutionOutcomeKind.LaunchFailure, OutcomeConfidence.High, null, infrastructure: true);

        if (facts.AttemptKind == ExecutionAttemptKind.Coding && facts.SkillDeliveryFailure is { } skillFailure)
            return Decide(facts, ExecutionOutcomeKind.ExplicitAgentBlocker, OutcomeConfidence.High,
                null, infrastructure: false, detail: skillFailure);

        if (sentinel?.Keyword is "BLOCKED" or "NEEDS_INPUT")
            return Decide(
                facts,
                ExecutionOutcomeKind.ExplicitAgentBlocker,
                OutcomeConfidence.High,
                null,
                infrastructure: false,
                detail: sentinel.Reason);

        if (sentinel?.Keyword is "DONE" or "NOOP")
            return Decide(facts, ExecutionOutcomeKind.SuccessfulCompletion, OutcomeConfidence.High, null, infrastructure: false);

        var providerCompleted = !providerFailed
                                && ProviderCompleted.IsMatch(facts.ProviderTerminalEvent ?? string.Empty);
        if (facts.ExitCode == 0 && providerCompleted && !string.IsNullOrWhiteSpace(facts.FinalAssistantOutput))
        {
            return Decide(
                facts,
                ExecutionOutcomeKind.SuccessfulCompletion,
                OutcomeConfidence.Medium,
                "No terminal sentinel was present; provider completion plus a final assistant result supplied the terminal evidence.",
                infrastructure: false);
        }

        if (providerFailed || facts.Signal is not null || facts.ExitCode is < 0 or > 0)
            return Decide(facts, ExecutionOutcomeKind.CliCrash, OutcomeConfidence.High, null, infrastructure: true);

        return Decide(
            facts,
            ExecutionOutcomeKind.ProtocolInconclusive,
            string.IsNullOrWhiteSpace(allOutput) ? OutcomeConfidence.High : OutcomeConfidence.Low,
            facts.ExitCode == 0
                ? "The process exited zero without a terminal marker or authoritative provider completion."
                : "No terminal fact established success, a blocker, or a typed infrastructure failure.",
            infrastructure: false);
    }

    private static ExecutionOutcomeDecision Decide(
        ExecutionRawFacts facts,
        ExecutionOutcomeKind outcome,
        OutcomeConfidence confidence,
        string? ambiguity,
        bool infrastructure,
        string? detail = null,
        ProviderRequestRejection? providerRejection = null)
    {
        var recovery = SelectRecovery(facts, outcome);
        var invokesCoding = facts.AttemptKind == ExecutionAttemptKind.Coding
                            && recovery is ExecutionRecoveryAction.ResumeSameSession
                                or ExecutionRecoveryAction.StartFreshAttemptFromSalvage;
        return new ExecutionOutcomeDecision(
            Version,
            outcome,
            recovery,
            confidence,
            ambiguity,
            infrastructure,
            ConsumesProductDefectBudget: false,
            ConsumesCompletionBudget: false,
            ConsumesCodingReworkBudget: false,
            InvokesCodingModel: invokesCoding,
            RawFacts: facts,
            Detail: detail,
            ProviderRejection: providerRejection);
    }

    private static ExecutionOutcomeDecision BuildProviderRejection(
        ExecutionRawFacts facts,
        ProviderRequestRejection rejection,
        ModelUsageMismatch? modelMismatch)
    {
        var safeFacts = facts with
        {
            ProviderTerminalEvent = null,
            FinalAssistantOutput = null,
            StdOut = null,
            StdErr = null,
        };
        return Decide(
            safeFacts,
            ExecutionOutcomeKind.ProviderRejectedRequest,
            OutcomeConfidence.High,
            null,
            infrastructure: true,
            detail: rejection.Message,
            providerRejection: rejection) with
        {
            ModelMismatch = modelMismatch,
        };
    }

    private static bool TryClassifyClaudeUnrecognizedModel(
        string diagnostic,
        string? effectiveModel,
        out ProviderRequestRejection rejection)
    {
        rejection = null!;
        var match = ClaudeUnrecognizedModel.Match(diagnostic);
        if (!match.Success) return false;

        var model = effectiveModel?.Trim();
        if (match.Groups["payload"].Success)
        {
            try
            {
                using var document = JsonDocument.Parse(match.Groups["payload"].Value);
                if (document.RootElement.TryGetProperty("model", out var value)
                    && value.ValueKind == JsonValueKind.String)
                    model = value.GetString()?.Trim() ?? model;
            }
            catch (JsonException)
            {
                // The marker itself is authoritative even when its optional
                // bounded metadata is malformed.
            }
        }

        rejection = new ProviderRequestRejection(
            "unrecognized_model",
            "model",
            string.IsNullOrWhiteSpace(model)
                ? "The installed Claude CLI does not recognize the pinned model."
                : $"The installed Claude CLI does not recognize pinned model '{model}'.");
        return true;
    }

    private static bool TryModelMismatch(
        string? pinnedModel,
        IReadOnlyList<string>? observedModels,
        out ModelUsageMismatch mismatch)
    {
        mismatch = null!;
        if (string.IsNullOrWhiteSpace(pinnedModel) || observedModels is null) return false;
        var observed = observedModels
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Select(model => model.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // A run that used the pinned model may also call other models (a CLI
        // side call, a subagent on a smaller model). Those stay visible in
        // RawFacts.ObservedModels; only a run that never used the pinned model
        // is a mismatch.
        if (observed.Length == 0 || observed.Any(model => ModelsEquivalent(pinnedModel.Trim(), model)))
            return false;
        mismatch = new ModelUsageMismatch(pinnedModel.Trim(), observed);
        return true;
    }

    private static bool ModelsEquivalent(string pinned, string observed)
        => ExecutionModelIdentity.Equivalent(pinned, observed);

    private static ExecutionRecoveryAction SelectRecovery(
        ExecutionRawFacts facts,
        ExecutionOutcomeKind outcome)
    {
        if (outcome == ExecutionOutcomeKind.SuccessfulCompletion)
        {
            return facts.TransportState != ExecutionTransportState.Connected
                   || facts.DurableOutputState is DurableOutputState.LocalOnly or DurableOutputState.Published
                ? ExecutionRecoveryAction.RetryHandoff
                : ExecutionRecoveryAction.TerminateHonestly;
        }

        if (outcome == ExecutionOutcomeKind.ExplicitAgentBlocker)
            return ExecutionRecoveryAction.AskForHumanInput;

        if (outcome == ExecutionOutcomeKind.ProtocolInconclusive)
            return ExecutionRecoveryAction.AskForHumanInput;

        if (outcome == ExecutionOutcomeKind.TransientModelCapacity)
            return facts.SessionState == ExecutionSessionState.Resumable
                   && !string.IsNullOrWhiteSpace(facts.SessionId)
                   && facts.ModelCapacityRetryAttempts < MaxModelCapacityRetryAttempts
                ? ExecutionRecoveryAction.ResumeSameSession
                : ExecutionRecoveryAction.StartFreshAttemptFromSalvage;

        if (outcome is ExecutionOutcomeKind.ProviderSignInExpired or ExecutionOutcomeKind.AuthenticationFailure
            or ExecutionOutcomeKind.QuotaExceeded
            or ExecutionOutcomeKind.InvalidModelOrConfiguration
            or ExecutionOutcomeKind.LaunchFailure)
            return ExecutionRecoveryAction.WaitForCapabilityRecovery;

        if (outcome == ExecutionOutcomeKind.ProviderRejectedRequest)
        {
            return !string.IsNullOrWhiteSpace(facts.DurableOutputReference)
                   && facts.DurableOutputState is DurableOutputState.Published or DurableOutputState.Acknowledged
                ? ExecutionRecoveryAction.StartFreshAttemptFromSalvage
                : ExecutionRecoveryAction.AskForHumanInput;
        }

        if (outcome is ExecutionOutcomeKind.LeaseLoss or ExecutionOutcomeKind.OperatorCancellation)
            return ExecutionRecoveryAction.TerminateHonestly;

        if (facts.AttemptKind == ExecutionAttemptKind.Review)
        {
            return facts.ReviewSubject?.IsValid == true
                ? ExecutionRecoveryAction.RetryReviewAttemptOnSameSubject
                : ExecutionRecoveryAction.AskForHumanInput;
        }

        if (outcome == ExecutionOutcomeKind.TransportLoss
            && facts.DurableOutputState is DurableOutputState.Published or DurableOutputState.Acknowledged)
            return ExecutionRecoveryAction.RetryHandoff;

        if (outcome != ExecutionOutcomeKind.InvalidSession
            && facts.SessionState == ExecutionSessionState.Resumable
            && !string.IsNullOrWhiteSpace(facts.SessionId)
            && facts.SameSessionResumeAttempts < MaxSameSessionResumeAttempts)
            return ExecutionRecoveryAction.ResumeSameSession;

        if (!string.IsNullOrWhiteSpace(facts.DurableOutputReference)
            && facts.DurableOutputState is DurableOutputState.Published or DurableOutputState.Acknowledged
            && facts.FreshSalvageAttempts < MaxFreshSalvageAttempts)
            return ExecutionRecoveryAction.StartFreshAttemptFromSalvage;

        return ExecutionRecoveryAction.TerminateHonestly;
    }

    /// <summary>
    /// Rebinds a classified decision to later durable-output facts without
    /// asking the classifier to rediscover evidence that was intentionally
    /// redacted from a provider-rejection decision.
    /// </summary>
    public static ExecutionOutcomeDecision WithUpdatedFacts(
        ExecutionOutcomeDecision decision,
        ExecutionRawFacts facts)
    {
        if (decision.Outcome == ExecutionOutcomeKind.MechanicalFallback)
            return decision with { RawFacts = facts };
        if (decision.Outcome != ExecutionOutcomeKind.ProviderRejectedRequest)
            return Classify(facts);

        var recovery = SelectRecovery(facts, decision.Outcome);
        return decision with
        {
            RawFacts = facts,
            RecoveryAction = recovery,
            InvokesCodingModel = facts.AttemptKind == ExecutionAttemptKind.Coding
                                 && recovery == ExecutionRecoveryAction.StartFreshAttemptFromSalvage,
        };
    }

    private static SentinelEvidence? LastSentinel(string text)
    {
        Match? last = null;
        foreach (Match match in Sentinel.Matches(text)) last = match;
        if (last is null) return null;
        var keyword = Regex.Replace(last.Groups["keyword"].Value, @"[\s_-]+", "_").ToUpperInvariant();
        var reason = last.Groups["reason"].Success && last.Groups["reason"].Value.Length > 0
            ? last.Groups["reason"].Value.Trim()
            : null;
        return new SentinelEvidence(keyword, reason);
    }

    private static string Join(params string?[] values)
        => string.Join('\n', values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private sealed record SentinelEvidence(string Keyword, string? Reason);
}

/// <summary>Extracts provider terminal, final reply, and session evidence without interpreting product prose.</summary>
public static class ProviderOutputEvidenceExtractor
{
    private static readonly string[] SessionKeys = ["session_id", "sessionId", "thread_id", "threadId"];

    public static ProviderOutputEvidence Extract(string? stdout)
    {
        string? terminal = null;
        string? final = null;
        string? sessionId = null;
        var completed = false;
        var failed = false;
        string? failureMessage = null;
        var observedModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in (stdout ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (document)
            {
                var root = document.RootElement;
                var type = StringProperty(root, "type");
                ObserveModels(root, type, observedModels);
                var terminalFailed = IsFailure(root, type);
                if (terminalFailed)
                {
                    terminal = line;
                    failed = true;
                    completed = false;
                    failureMessage = ExtractFailureMessage(root) ?? failureMessage;
                }
                else if (type is "result" or "turn.completed" or "response.completed")
                {
                    terminal = line;
                    completed = true;
                    failed = false;
                }

                sessionId ??= FindString(root, SessionKeys);
                var candidate = ExtractAssistantText(root, type);
                if (!string.IsNullOrWhiteSpace(candidate)) final = candidate;
            }
        }

        return new ProviderOutputEvidence(
            terminal,
            final,
            sessionId,
            completed,
            failed,
            failureMessage,
            observedModels.ToArray());
    }

    private static void ObserveModels(
        JsonElement root,
        string? type,
        ISet<string> observed)
    {
        if (TryProperty(root, "modelUsage", out var modelUsage)
            && modelUsage.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in modelUsage.EnumerateObject())
                if (!string.IsNullOrWhiteSpace(property.Name)) observed.Add(property.Name.Trim());
        }

        if (type is not ("result" or "turn.completed" or "response.completed")) return;
        var model = StringProperty(root, "model")?.Trim();
        if (!string.IsNullOrWhiteSpace(model)) observed.Add(model);
    }

    private static string? ExtractFailureMessage(JsonElement root)
        => FindString(root, ["message", "error", "reason"]);

    private static bool IsFailure(JsonElement root, string? type)
    {
        if (type is "error" or "turn.failed" or "response.failed") return true;
        if (TryProperty(root, "is_error", out var isError)
            && isError.ValueKind is JsonValueKind.True)
            return true;
        var subtype = StringProperty(root, "subtype");
        if (subtype?.StartsWith("error", StringComparison.OrdinalIgnoreCase) == true) return true;
        var status = StringProperty(root, "status");
        return status is not null
               && (status.Equals("error", StringComparison.OrdinalIgnoreCase)
                   || status.Equals("failed", StringComparison.OrdinalIgnoreCase)
                   || status.Equals("failure", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ExtractAssistantText(JsonElement root, string? type)
    {
        if (type == "result") return StringProperty(root, "result");
        if (type == "item.completed"
            && TryProperty(root, "item", out var item)
            && string.Equals(StringProperty(item, "type"), "agent_message", StringComparison.OrdinalIgnoreCase))
            return StringProperty(item, "text");
        if (type is "turn.completed" or "response.completed")
            return FindString(root, ["output_text", "text", "result"]);
        return null;
    }

    private static string? FindString(JsonElement element, IReadOnlyList<string> keys)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in keys)
                if (TryProperty(element, key, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindString(property.Value, keys);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindString(item, keys);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        }
        return null;
    }

    private static string? StringProperty(JsonElement element, string name)
        => TryProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }
}
