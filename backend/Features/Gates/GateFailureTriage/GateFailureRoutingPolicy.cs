namespace AgentStudio.Gates;

/// <summary>Park categories a gate failure can carry (<c>[category]</c> in the park reason).</summary>
public static class GateFailureParkCategories
{
    /// <summary>The bounded environment replay ladder is spent; the gate host needs repair.</summary>
    public const string EnvironmentExhausted = "gate-environment-exhausted";

    /// <summary>A product failure whose bounded fix round is spent or disabled.</summary>
    public const string Product = "gate-product";

    /// <summary>The card waits on a shared cause card instead of paying for its own rounds.</summary>
    public const string SharedCause = "gate-shared-cause";

    /// <summary>
    /// The gate used up its gate-run budget without a red test (AGT-5316). The
    /// same tree with the same limit cannot end differently, so the delivery
    /// leaves the integration lane instead of replaying.
    /// </summary>
    public const string RunBudget = "gate-run-budget";

    /// <summary>The only category that asks a person to judge the failure.</summary>
    public const string Undecidable = "gate-undecidable";
}

public enum GateFailureRouteAction
{
    /// <summary>Leave the card where it is; the bounded gate-environment ladder replays the integration.</summary>
    ReplayGate,

    /// <summary>Start one agent fix round carrying the failing items and the reason line.</summary>
    FixRound,

    /// <summary>Open or join the cause card for this fingerprint and wait on it.</summary>
    AttachToCause,

    /// <summary>Cause creation failed; leave the card in place and retry on the next sweep.</summary>
    WaitForCause,

    /// <summary>Park for a person, stating the class and the missing evidence.</summary>
    ParkUndecidable,

    /// <summary>A bounded automatic route is spent; park with the typed category that names it.</summary>
    ParkExhausted,

    /// <summary>An active replay owns this card until the merge record settles.</summary>
    WaitForGate,

    /// <summary>Hold the reviewed delivery until the gate host answers or the outage bound passes.</summary>
    WaitForGateHost,
}

/// <param name="Category">Park category when the route parks or waits; null for <see cref="GateFailureRouteAction.ReplayGate"/> and <see cref="GateFailureRouteAction.FixRound"/>.</param>
/// <param name="Reason">Stable slug recorded on the route receipt.</param>
public sealed record GateFailureRoute(GateFailureRouteAction Action, string? Category, string Reason,
    DateTimeOffset? GateHostOutageSinceUtc = null)
{
    public bool Parks => Action is GateFailureRouteAction.ParkUndecidable
        or GateFailureRouteAction.ParkExhausted
        or GateFailureRouteAction.AttachToCause;
}

/// <param name="ReplayBudgetLeft">The gate-environment ladder still has a rung for this delivery SHA.</param>
/// <param name="OtherCardsWithFingerprint">
/// Distinct other cards that failed with the same fingerprint in the counting
/// window, or null when no counter could be read. An unreadable counter never
/// invents a shared cause.
/// </param>
/// <param name="FixRoundsForDelivery">Gate fix rounds already started for this delivery SHA.</param>
/// <param name="AutomaticRoundsEnabled">The project allows automatic failure continuations.</param>
/// <param name="FixRoundsForFingerprint">Gate fix rounds already started for this card and fingerprint, across delivery SHAs.</param>
/// <param name="EvidenceRetryHasPassedReview">The exact delivery has the passed review required for an evidence retry.</param>
/// <param name="RunBudgetSubjectChanged">
/// For a run-budget stop: the integration branch tip or the configured gate
/// budget changed since the stop was routed, so a new attempt tests a different subject.
/// </param>
public sealed record GateFailureRoutingFacts(
    bool ReplayBudgetLeft,
    int? OtherCardsWithFingerprint,
    int FixRoundsForDelivery,
    bool AutomaticRoundsEnabled,
    int FixRoundsForFingerprint = 0,
    bool EvidenceRetryHasPassedReview = false,
    DateTimeOffset? GateHostOutageSinceUtc = null,
    bool GateHostOutageExpired = false,
    bool RunBudgetSubjectChanged = false);

/// <summary>
/// Pure routing of a classified gate failure (AGT-3009). The human park is the
/// explicit fallback of every bounded route, never the default: environment
/// replays, product fixes, shared causes wait on one cause card, and only an
/// undecidable failure asks a person to judge it.
/// </summary>
public static class GateFailureRoutingPolicy
{
    internal const string EvidenceRetryWithoutPassedReview = "gate-evidence-no-passed-review";
    internal const string RunBudgetUnchanged = "run-budget-unchanged-subject";
    internal const string TransportRetrySpent = "transport-gate-retry-spent";
    private const string EvidenceRetry = "gate-evidence-retry";

    /// <summary>One fix round per delivery SHA. A round that changes nothing leaves the same SHA red.</summary>
    public const int MaxFixRoundsPerDelivery = 1;

    /// <summary>A repeated invalid preparation may use two rounds across new delivery SHAs.</summary>
    public const int MaxDefinitionFixRoundsPerFingerprint = 2;

    /// <summary>
    /// The fingerprint becomes one cause at its second card: the first card
    /// pays for a fix round, every later card waits on the cause card.
    /// </summary>
    public const int SharedCauseOtherCards = 1;

    public static GateFailureRoute Decide(GateFailureTriage triage, GateFailureRoutingFacts facts)
    {
        ArgumentNullException.ThrowIfNull(triage);
        ArgumentNullException.ThrowIfNull(facts);

        switch (triage.Class)
        {
            case GateFailureClasses.Environment:
                if (triage.Kind == GateEnvironmentKinds.Transport)
                {
                    if (facts.GateHostOutageSinceUtc is { } since && !facts.GateHostOutageExpired)
                        return new(GateFailureRouteAction.WaitForGateHost, null, "gate-host-reachable", since);
                    return new(GateFailureRouteAction.ParkExhausted,
                        GateFailureParkCategories.EnvironmentExhausted, TransportRetrySpent,
                        facts.GateHostOutageSinceUtc);
                }
                // AGT-5316: a used-up run budget without a red test repeats on
                // the same tree with the same limit. Only a changed subject earns
                // its one new attempt; otherwise the lane continues without it.
                if (triage.Kind == GateEnvironmentKinds.RunBudget && triage.RunBudget is not null)
                    return facts.RunBudgetSubjectChanged && facts.ReplayBudgetLeft
                        ? new(GateFailureRouteAction.ReplayGate, null, "run-budget-subject-changed")
                        : new(GateFailureRouteAction.ParkExhausted,
                            GateFailureParkCategories.RunBudget, RunBudgetUnchanged);
                return facts.ReplayBudgetLeft
                    ? new(GateFailureRouteAction.ReplayGate, null, "environment-replay")
                    : new(GateFailureRouteAction.ParkExhausted,
                        GateFailureParkCategories.EnvironmentExhausted, "environment-replay-budget-spent");

            case GateFailureClasses.IntegrationBranch:
                return new(GateFailureRouteAction.AttachToCause,
                    GateFailureParkCategories.SharedCause, "integration-branch-cause");

            case GateFailureClasses.Product:
                // A definition issue lives in this delivery's tree; another card
                // with the same issue code made its own mistake, not a shared one.
                if (triage.Kind != GateProductKinds.Definition
                    && facts.OtherCardsWithFingerprint >= SharedCauseOtherCards)
                    return new(GateFailureRouteAction.AttachToCause,
                        GateFailureParkCategories.SharedCause, "fingerprint-seen-on-other-cards");
                if (!facts.AutomaticRoundsEnabled)
                    return new(GateFailureRouteAction.ParkExhausted,
                        GateFailureParkCategories.Product, "automatic-fix-rounds-disabled");
                if (triage.Kind == GateProductKinds.Definition
                    && facts.FixRoundsForFingerprint >= MaxDefinitionFixRoundsPerFingerprint)
                    return new(GateFailureRouteAction.ParkExhausted,
                        GateFailureParkCategories.Product, "definition-fingerprint-budget-spent");
                return facts.FixRoundsForDelivery < MaxFixRoundsPerDelivery
                    ? new(GateFailureRouteAction.FixRound, null, "product-fix-round")
                    : new(GateFailureRouteAction.ParkExhausted,
                        GateFailureParkCategories.Product, "fix-round-budget-spent");

            case GateFailureClasses.Undecidable when triage.CanReplayEvidence && !facts.EvidenceRetryHasPassedReview:
                return new(GateFailureRouteAction.ParkUndecidable,
                    GateFailureParkCategories.Undecidable, EvidenceRetryWithoutPassedReview);

            case GateFailureClasses.Undecidable when triage.CanReplayEvidence:
                return facts.ReplayBudgetLeft
                    ? new(GateFailureRouteAction.ReplayGate, null, "gate-evidence-replay")
                    : new(GateFailureRouteAction.ParkUndecidable,
                        GateFailureParkCategories.Undecidable, EvidenceRetry);

            default:
                return new(GateFailureRouteAction.ParkUndecidable,
                    GateFailureParkCategories.Undecidable, "undecidable");
        }
    }

    /// <summary>
    /// The route that ends a wait for the gate host whose replay was refused
    /// for good (AGT-5438). It keeps the outage start, which identifies the
    /// receipt as the end of this wait.
    /// </summary>
    public static GateFailureRoute EndHostWait(GateFailureRoute wait)
        => new(GateFailureRouteAction.ParkExhausted, GateFailureParkCategories.EnvironmentExhausted,
            TransportRetrySpent, wait.GateHostOutageSinceUtc);

    private static string Sentence(string text) => text.Trim().TrimEnd('.') + ".";

    /// <summary>
    /// The park reason the card shows. It names the class, the fingerprint, and
    /// for an undecidable failure the evidence that would have decided it, so
    /// the person it reaches does not need to open the gate log to learn why.
    /// </summary>
    /// <param name="replayRefusal">Why the replay after a gate host wait was refused, or null.</param>
    public static string ParkReason(GateFailureTriage triage, GateFailureRoute route, string? causeKey = null,
        string? replayRefusal = null)
    {
        if (route.Action == GateFailureRouteAction.WaitForGateHost && replayRefusal is not null)
            return $"Waiting for the gate host to answer. Last retry refused: {Sentence(replayRefusal)}";
        if (route.Action == GateFailureRouteAction.WaitForGateHost)
            return $"Waiting for the gate host since {route.GateHostOutageSinceUtc:yyyy-MM-dd HH:mm}Z. "
                + "Integration resumes automatically with the retained review when the host answers.";

        var detail = route.Action switch
        {
            GateFailureRouteAction.AttachToCause => causeKey is null
                ? "Waiting on the shared cause of this fingerprint."
                : $"Waiting on {causeKey}, the shared cause of this fingerprint.",
            GateFailureRouteAction.ParkUndecidable when route.Reason == EvidenceRetry =>
                "Use Retry integration to run the gate again for the same reviewed delivery.",
            GateFailureRouteAction.ParkUndecidable when route.Reason == EvidenceRetryWithoutPassedReview =>
                "A passed review of this delivery is required before the gate can be retried.",
            GateFailureRouteAction.ParkUndecidable =>
                $"Missing evidence: {triage.MissingEvidence ?? "unknown"}. Decide whether the delivery or the environment caused the red gate.",
            _ when route.Reason == RunBudgetUnchanged =>
                "The same tree with the same limit cannot end differently, so the gate is not replayed and the "
                + "integration lane continues with the next delivery. Next steps: make the check faster or the change "
                + "smaller and deliver again; one automatic attempt follows when the integration branch or the gate "
                + "budget changes; or use Retry integration for one operator attempt.",
            _ when route.Reason == "environment-replay-budget-spent"
                   && triage.Kind == GateEnvironmentKinds.Credential =>
                "The bounded replay ladder is spent and origin still refuses this host's Git credential; reconnect the GitHub App or repair the host credential, then use Retry integration.",
            _ when route.Reason == "environment-replay-budget-spent" =>
                "The bounded environment replay ladder is spent or disabled for this project; repair the gate host, then use Retry integration.",
            _ when route.Reason == TransportRetrySpent && replayRefusal is not null =>
                $"The integration check cannot be repeated: {Sentence(replayRefusal)}",
            _ when route.Reason == TransportRetrySpent =>
                "The same exact-subject gate was retried after a transport failure and remains unavailable; repair the gate transport, then retry the gate.",
            _ when route.Reason == "automatic-fix-rounds-disabled" =>
                "Automatic fix rounds are disabled for this project; start a steer round with the failing items.",
            _ when route.Reason == "definition-fingerprint-budget-spent" =>
                "The same preparation failure remains after two automatic fix rounds; correct the named rule before retrying.",
            _ => "The bounded fix round is spent and the gate is still red on the same delivery.",
        };
        // A refused replay means the host answered again, so no outage is named.
        if (replayRefusal is null && route.GateHostOutageSinceUtc is { } outageStart)
            detail += $" The gate host has been unreachable since {outageStart:yyyy-MM-dd HH:mm}Z.";
        var kind = triage.Kind is null ? string.Empty : $"/{triage.Kind}";
        return HumanReviewEscalation.FormatReason(
            route.Category ?? GateFailureParkCategories.Undecidable,
            $"Merge gate class {triage.Class}{kind} ({triage.Fingerprint}). {triage.ReasonLine} {detail}");
    }
}
