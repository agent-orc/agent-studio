using System.Text.RegularExpressions;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5405: the sentences for the blocker codes, stop codes and fixed messages a
/// stored reason can hold. This is the only list of them. A sentence says what
/// happened and, where an agent or a person can do something, what.
/// <c>PlainReasonCatalogTests</c> fails for a code of the backend without a sentence.
/// </summary>
internal static class PlainReasonCatalog
{
    /// <summary>Codes the backend writes: escalation categories, lane-change causes and details, gate, merge and stop codes.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // Agent and run
        ["agent-blocked"] = "The agent could not continue and stopped. Read its report, then answer it or start another round.",
        ["agent-needs-input"] = "The agent has a question and waits for your answer.",
        ["needs-human-input"] = "The agent has a question and waits for your answer.",
        ["needs-input-escalate"] = "The agent has a question and waits for your answer.",
        ["human-decision-needed"] = "This card needs a decision from a person before work can continue.",
        ["operator-decision"] = "This card waits for a decision from a person.",
        ["decision-stop"] = "The agent reached a point that only a person can decide. Answer its question so that work can continue.",
        ["steer-unanswered"] = "The agent asked a question and nobody answered in time. Answer it so that work can continue.",
        ["no-completion-signal"] = "The agent stopped without saying whether the work is done. Start another round to continue.",
        ["remote-outcome-unknown"] = "The agent stopped without saying whether the work is done. Start another round to continue.",
        ["run-timeout-with-salvage"] = "The run took too long and was stopped. Its work so far is saved.",
        ["lost-worker-with-salvage"] = "The connection to the agent was lost. Its work so far is saved.",
        ["provider-rejected-request"] = "The model provider refused the request of the agent. Check the model and the account, then start the run again.",
        ["external-completion"] = "The work was finished outside Studio.",
        ["external-completion-blocked"] = "The work was finished outside Studio, but Studio could not accept the report. A person has to check it.",
        ["unverified-delivery"] = "Studio could not confirm that the reported work exists. A person has to check the delivery.",
        ["watchdog-kill"] = "The agent showed no progress for too long and was stopped. Start another round to continue.",
        ["permission-blocked"] = "The agent had no permission for a step it needs. A person has to grant it or change the card.",
        ["environment-blocker"] = "The machine is missing something the agent needs. Repair the machine, then start the run again.",
        ["environmental"] = "A technical fault outside the card stopped the work.",
        ["auto-failure-park"] = "The run failed several times in a row, so Studio stopped trying. A person has to look at the cause.",
        ["failure-intervention"] = "The run failed and Studio asked for help with the cause. A person has to look at it.",
        ["pickup-zombie"] = "The card was started, but no agent worked on it. Start the run again.",
        ["worktree-blocked"] = "Studio could not prepare the folder for the work. Repair the machine, then start the run again.",
        ["empty-fast-exit"] = "The agent ended at once without doing any work. Check the machine and the account, then start the run again.",
        ["infra-crash"] = "A technical fault ended the run. Start the run again.",
        ["spawn-failure"] = "The agent could not be started. Check the machine, then start the run again.",
        ["context-overflow"] = "The card is too large for the model. Split it into smaller cards.",
        ["model-invalid"] = "The chosen model does not work with this account. Choose another model on the card.",
        ["quota-exhausted"] = "The account has used its limit. Work continues when the limit resets.",
        ["cli-launch-failed"] = "The agent program could not be started. Check the machine, then start the run again.",
        ["auth-refresh-failed"] = "The sign-in to the model provider is no longer valid. A person has to sign in again.",
        ["agent-git-violation"] = "The agent changed work it must not change. A person has to check the history before work continues.",
        ["quarantined"] = "Studio took this card out of the queue after repeated failures. A person has to look at the cause.",
        ["remote-claim-environment"] = "The machine could not prepare the work on this card. Repair the machine, then start the run again.",
        ["remote-environment-preparation"] = "The machine could not prepare the work on this card. Repair the machine, then start the run again.",
        ["remote-repository-unavailable"] = "The machine could not read the repository. Check its access, then start the run again.",
        ["runner-environment-broken"] = "The machine that runs the agents is broken. Repair it, then start the run again.",
        ["runtime-compatibility"] = "The program on the machine does not fit this project. Update the machine, then start the run again.",
        ["model-capability-hold"] = "No machine can run the chosen model now. Choose another model or repair the machine.",
        ["card-definition-invalid"] = "The settings of the card contradict each other. A person has to correct the card.",
        ["project-definition-incompatible"] = "The settings of the project do not fit this version of Studio. A person has to correct them.",
        ["operator-stop"] = "A person stopped the run.",
        ["operator-stop-followup"] = "A person stopped the run and gave the agent a new instruction.",
        ["operator-sweep-fix-round"] = "The operator started another round to repair the work.",
        ["restore-from-failed-pickup"] = "The card came back from the list of cards that could not start.",
        ["noop-escalate"] = "The agent ended several times without doing any work. Check whether the card still needs to be done.",
        ["empty-followup-diff"] = "Another try of the agent changed nothing. A person has to decide how to continue.",
        ["dead-letter-failed-pickup"] = "The card could not be started several times. A person has to look at the cause.",
        ["run-liveness-process-lost"] = "The agent process disappeared while it worked. Start the run again.",
        ["crash-recovery-completion-marker"] = "Studio restarted after a fault and found the finished work.",
        ["stale-progress-orphan"] = "The card was marked as running, but no agent worked on it.",
        ["orchestrator-prep-bounce"] = "The card is not ready to start. A person has to complete it first.",
        ["orchestrator-inconclusive"] = "Studio could not decide from the result whether the work is done. A person has to look at it.",
        ["inconclusive-with-results"] = "The run ended without a clear answer, but it left results. A person has to check them.",
        ["unknown-legacy"] = "This card was stopped before Studio recorded reasons.",

        // Review
        ["review-verdict"] = "The review is finished and the result waits for a decision.",
        ["auto-review-escalation"] = "The automatic review could not finish. A person has to look at the result.",
        ["auto-review-stranded"] = "The automatic review stopped and nobody continued it. Start the review again.",
        ["auto-review-stranding-retry"] = "The automatic review stopped and Studio started it again.",
        ["auto-review-stranding-undo"] = "Studio took back an automatic restart of the review.",
        ["review-source-unavailable"] = "The review could not read the finished work. Repair the machine that reviews, then start the review again.",
        ["review-baseline-unavailable"] = "The review could not read the state before the change. Repair the machine that reviews, then start the review again.",
        ["review-infrastructure-exhausted"] = "The review failed for a technical reason and all tries are used. Repair the machine that reviews, then start the review again.",
        ["review-infrastructure"] = "The review failed for a technical reason. Start the review again.",
        ["review-subject-unmaterialisierbar"] = "The review could not rebuild the work on the current version. The agent has to bring the card up to date.",
        ["review-checkout-read-failed"] = "The review could not read the finished work. Start the review again.",
        ["repository-git-read"] = "The review could not read the repository. Start the review again.",
        ["concept-review-failed"] = "The check of the concept failed. The agent has to correct the concept.",
        ["concept-review-gaps"] = "The concept has gaps. The agent has to close them.",
        ["concept-sight-review"] = "The concept is ready. A person has to look at it.",
        ["code-review-council"] = "The reviewers found serious problems. A person has to decide how to continue.",
        ["aspect-verdict-unparseable"] = "The answer of a reviewer could not be read. Start the review again.",
        ["aspect-verdict-infra-crash"] = "A reviewer stopped for a technical reason. Start the review again.",
        ["multi-aspect-concern"] = "The review found concerns. Read them, then accept the work or send it back.",
        ["report-review"] = "The report was reviewed and waits for a decision.",
        ["report-review-recovery"] = "The report was reviewed and waits for a decision.",
        ["evidence-gate"] = "The agent did not prove that every point of the card is done. A person has to check the result.",
        ["solution-quality-gate"] = "The quality check still has concerns after the automatic repairs. A person has to decide how to continue.",
        ["completion-gate"] = "The agent did not prove that every point of the card is done. A person has to check the result.",
        ["completion-gate-unresolved"] = "The agent did not prove that every point of the card is done. A person has to check the result.",
        ["post-processing-failure"] = "Studio could not evaluate the finished run. Start the review again.",
        ["quality-loop"] = "The work came back from the quality check.",
        ["ui-iteration-cap"] = "The agent used all its tries to match the wanted look. A person has to look at the result.",
        ["accept-with-concerns"] = "The review passed with concerns. Read them before you accept the work.",
        ["loop-break-accept"] = "The automatic rounds changed nothing more. A person has to look at the result.",
        ["orchestrator-prep-accept"] = "The card was already done when it was prepared. A person has to check it.",
        ["abort-review-accept"] = "The review was stopped and the result waits for a decision.",
        ["stale-verdict-backfill"] = "The review covers an earlier version of the work. Start the review again.",
        ["settled-run-recovery"] = "Studio found the finished work after a fault.",
        ["reissue-budget-exhausted"] = "The card used all its automatic rounds. Decide whether the agent gets another round.",
        ["card-round-budget"] = "The card used all its automatic rounds. Decide whether the agent gets another round.",
        ["delivery-verdict-stale-repair-2026-10-11"] = "Studio corrected a card whose review covered an earlier version of the work.",
        ["older-brief-offer"] = "The work was done for an earlier version of the card. Decide whether it still fits.",
        ["delivery-verdict-stale"] = "The review covers an earlier version of the work. Start the review again.",

        // Test runs
        ["gate-failure"] = "The test run failed. The agent has to repair the cause.",
        ["gate-infrastructure"] = "The test run stopped for a technical reason. Repair the test machine, then start the test run again.",
        ["gate-environment-exhausted"] = "The test run failed for a technical reason and all tries are used. Repair the test machine, then start the test run again.",
        ["gate-environment-failure"] = "The test run failed for a technical reason. Start the test run again.",
        ["gate-product"] = "The test run found an error in the work. The agent has to repair it.",
        ["gate-shared-cause"] = "The test run failed for the same reason on several cards. The common cause needs one repair.",
        ["gate-run-budget"] = "The card used all its automatic rounds after failed test runs. Decide whether the agent gets another round.",
        ["run-budget-unchanged-subject"] = "The same work failed the test run again and all tries are used. The agent has to change the work first.",
        ["transport-gate-retry-spent"] = "The connection to the test machine failed again. Repair the connection, then start the test run again.",
        ["gate-undecidable"] = "The test run gave no clear result. A person has to look at it.",
        ["gate-evidence-undecidable"] = "The test run gave no clear result. A person has to look at it.",
        ["gate-evidence-no-passed-review"] = "The test run cannot be repeated because the work has no passed review. Start the review again.",
        ["gate-evidence-retry"] = "The result of the test run was not complete. Studio runs the tests again.",
        ["gate-capacity"] = "No test machine was free. Start the test run again later.",
        ["gate-interrupted"] = "The test run was interrupted. Start the test run again.",
        ["gate-unavailable"] = "The test run could not start. Check the test machine, then start the test run again.",
        ["delivery-gate-failed"] = "The test run of this work failed. The agent has to repair the cause.",
        ["build-gate-failed"] = "The merged code did not pass the test run. The agent has to repair the cause.",
        ["build-test-gate-infrastructure"] = "The test run stopped for a technical reason. Repair the test machine, then start the test run again.",
        ["build-test-gate-double-fail"] = "The test run failed twice in a row. A person has to look at the cause.",
        ["lint-scss-double-fail"] = "The check of the styles failed twice in a row. A person has to look at the cause.",
        ["verify-definition-missing"] = "The project does not say how it is built and tested. A person has to add these commands to the project.",
        ["runtime-asset-fixture-limit"] = "The test data of this work is larger than allowed. The agent has to make it smaller.",
        ["batch-gate-infrastructure-retry"] = "The shared test run stopped for a technical reason. Studio starts it again.",
        ["per-task-gate-passed"] = "The test run of this work passed.",
        ["batch-gate-passed"] = "The shared test run passed.",
        ["batch-gate-evidence-missing"] = "A passing test run of the merged code is missing.",
        ["machine-blocker-quarantine"] = "A fault in Studio holds this card back. Another card repairs it.",

        // Merge and publication
        ["integrated"] = "The work is merged and waits for a decision.",
        ["delivery-integrated"] = "The work is merged and waits for a decision.",
        ["strategy-handoff-integrated"] = "The work is merged and waits for a decision.",
        ["batch-release-attribution-repaired"] = "Studio repaired the list of commits that belong to this card.",
        ["integration-retry"] = "Studio tries the merge again.",
        ["acceptance-rail"] = "Studio accepted the card because nothing was missing.",
        ["server-checkout-damage-repair-2026-12-22"] = "Studio repaired a card after the copy of the repository on the server was damaged.",
        ["integration-failed"] = "The work could not be merged. Try the merge again or send the card back.",
        ["integration-error"] = "The work could not be merged for a technical reason. Try the merge again.",
        ["integration-dead-end"] = "The work could not be merged and no automatic step is left. Send the card back or merge it by hand.",
        ["integration-recovery"] = "Studio repairs a failed merge.",
        ["integration-recovery-exhausted"] = "The work could not be merged and all automatic tries are used. Try the merge again or send the card back.",
        ["integration-repair-published"] = "The repair of a failed merge is finished.",
        ["integration-push-blocked"] = "The merged work could not be sent to the shared repository. Try the merge again.",
        ["integration-ref-unresolved"] = "Studio could not find the branch it merges into. A person has to check the settings of the project.",
        ["integration-git-command-timeout"] = "The merge took too long and was stopped. Try the merge again.",
        ["acceptance-integration-failed"] = "The work was accepted, but it could not be merged. Try the merge again or send the card back.",
        ["acceptance-integration-recovered"] = "A failed merge was repaired and the work waits for a decision.",
        ["merge-conflict"] = "The work conflicts with other changes. The agent has to bring it up to date.",
        ["source-needs-rebase"] = "The work is based on an old version. The agent has to bring it up to date.",
        ["reviewed-attribution-pending"] = "Studio still checks which commits belong to this card.",
        ["delivery-attribution-ambiguous"] = "Studio could not tell which commits belong to this card. The agent has to deliver the work again.",
        ["rebase-attribution-failed"] = "Studio could not tell which commits belong to this card after bringing it up to date. A person has to check them.",
        ["post-merge-attribution"] = "Studio could not tell which card caused an error after the merge. A person has to look at it.",
        ["review-subject-task-key-unavailable"] = "The reviewed work does not name its card. The agent has to deliver it again.",
        ["review-subject-invalid"] = "The record of the reviewed work is damaged. Start the review again.",
        ["no-task-branch"] = "Studio found no work to merge for this card. The agent has to deliver it again.",
        ["no-delivery-branch"] = "Studio found no work to merge for this card. The agent has to deliver it again.",
        ["missing-delivery"] = "Studio found no finished work for this card. The agent has to deliver it again.",
        ["repository-root-unavailable"] = "Studio could not find the repository of the project. A person has to check the settings of the project.",
        ["server-checkout-missing"] = "The server has no copy of the repository. A person has to set it up.",
        ["server-checkout-damaged"] = "The copy of the repository on the server is damaged. A person has to repair it.",
        ["stale-attempt"] = "A newer try has replaced this one.",
        ["card-left-lane"] = "The card was moved before its work was merged. Move it back to merge the same work.",
        ["worktree-unavailable"] = "Studio could not prepare the folder for the merge. Try the merge again.",
        ["branch-sync-failed"] = "Studio could not read the newest state of the shared repository. Try the merge again.",
        ["git-credential-unavailable"] = "The sign-in to the shared repository is missing. A person has to add it.",
        ["lineage-blocked"] = "This work builds on work that is not merged yet. That work has to be merged first.",
        ["release-line-moving"] = "The shared branch changed during every try. Try the merge again.",
        ["concept-dossier-rejected"] = "The document of the concept is not valid. The agent has to correct it.",
        ["steering-scope-refused"] = "The work changes files this card must not change. The agent has to take these changes out.",
        ["waiting-for-integration"] = "The work waits until it is merged.",

        // Acceptance and stops of the decision page
        ["run-attempt-missing"] = "Studio has no record of the run that made this work. Check the result yourself before you accept it.",
        ["completion-content-gap"] = "The review of the content is missing or covers an earlier version.",
        ["lane"] = "The card cannot be accepted right now.",
        ["decision"] = "Your answer to an open question is missing.",
        ["lineage"] = "This work builds on work that is not merged yet.",
        ["content"] = "The review of the content is missing or has concerns.",
        ["batch-gate"] = "A passing test run of the merged code is missing.",
        ["integration-unverified"] = "A passing test run of the merged code is missing.",
        ["integration-missing"] = "The work is not merged yet.",
        ["contract"] = "The result does not have everything the card asks for.",
        ["binding"] = "Studio could not match the result to this card.",
        ["admitted"] = "Nothing is missing for acceptance.",

        // Lane changes
        ["promoted"] = "The card moved on to the next step.",
        ["claimed"] = "An agent started to work on the card.",
        ["delivered"] = "The agent finished its work.",
        ["escalated"] = "Studio could not continue alone. A person has to look at the card.",
        ["accepted"] = "The card was accepted.",
        ["archived"] = "The card was archived.",
        ["operator-move"] = "A person moved the card here.",
        ["system-move"] = "Studio moved the card here.",
        ["lease-recovery"] = "The connection to the agent was lost. Studio continues the work.",
        ["claim-environment-retry"] = "The machine could not prepare the work. Studio tries again.",
        ["runner-requeue"] = "The run was put back into the queue.",
        ["completed-reopen"] = "The accepted card was opened again.",
        ["escalation-requeue"] = "The stopped card was put back into the queue.",
        ["operator-requeue"] = "A person put the card back into the queue.",
        ["unclassified"] = "Studio recorded no exact cause.",
    };

    /// <summary>Codes agents have named as their blocker. A new one gets the general sentence until it is added here.</summary>
    internal static readonly IReadOnlyDictionary<string, string> AgentCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["h11-codex-delivery-proof"] = "The agent could not continue: the proof of a delivery with Codex is missing.",
        ["deck-panel-v1-decision-missing"] = "The agent could not continue: the decision about the first version of the panel is missing.",
        ["windows-sandbox"] = "The agent could not continue: the protected environment on Windows blocked a step.",
        ["reserved-worker-unavailable"] = "The agent could not continue: the machine reserved for this work was not available.",
        ["owner-card-export-missing"] = "The agent could not continue: the export of the card, which the owner has to provide, is missing.",
        ["operator-release-missing"] = "The agent could not continue: a person has to release the work first.",
        ["missing-cross-executor-diagnostic-lease"] = "The agent could not continue: it had no permission to test on a second machine.",
        ["agt-2404-phase-b-not-approved"] = "The agent could not continue: the second phase of the plan is not approved yet.",
        ["t2-not-deployed"] = "The agent could not continue: an earlier step of the plan is not in use yet.",
        ["progress-view-missing"] = "The agent could not continue: the page for progress that it builds on does not exist yet.",
        ["plan-platform-not-deployed"] = "The agent could not continue: the part of Studio for plans is not in use yet.",
        ["goal-fields-not-deployed"] = "The agent could not continue: the new fields for goals are not in use yet.",
        ["design-kinds-not-deployed"] = "The agent could not continue: the new kinds of design cards are not in use yet.",
        ["needs-evidence"] = "The agent could not continue: a proof that it needs is missing.",
        ["choose-rebase-or-hold"] = "The agent needs your decision: bring the work up to date now, or wait.",
        ["choose-lockfile-strategy"] = "The agent needs your decision: how to update the list of fixed package versions.",
        ["car-repository-not-in-worktree"] = "The agent could not continue: a second repository that it needs was not available.",
        ["car-agy-descriptor-release"] = "The agent could not continue: a new release of a package that it needs is missing.",
        ["bounded-review-reissue"] = "The review used all its automatic rounds. Decide whether the agent gets another round.",
    };

    /// <summary>
    /// Fixed backend messages, recognised by their first words. <c>*</c> stands for a key or a
    /// number. The first match wins, so a longer message comes before a shorter one.
    /// </summary>
    internal static readonly IReadOnlyList<PlainReasonMessage> Messages =
    [
        // RemoteCommitAttributionGuard
        new("Remote commit attribution rejected: branch", "The work was delivered on a branch that belongs to another card. The agent has to deliver it again on the branch of this card."),
        new("Remote commit attribution rejected for '*': the continuation range carries new commits", "The agent was only allowed to merge, but the delivery contains other new commits. The agent has to deliver it again without them."),
        new("Remote commit attribution rejected for '*': commits lacking task attribution", "The delivery contains commits that do not name this card. The agent has to add the card key to them."),
        new("Remote commit attribution rejected for '*': commit", "The delivery contains a commit that names another card. The agent has to deliver only the work of this card."),
        // Run
        new("The remote runner ended without a recognized terminal outcome", "The agent stopped without saying whether the work is done. Start another round to continue."),
        new("The remote runner retained an unsecured worktree", "The agent stopped and its unfinished work could not be saved to the shared repository. A person has to look at the machine."),
        new("Run finished without a terminal sentinel", "The agent stopped without saying whether the work is done, and the card has no description. A person has to complete the card."),
        new("Agent emitted [[TASK_BLOCKED]] without further detail", "The agent could not continue and did not say why. Start another round or change the card."),
        new("Genuine git damage was verified", "The agent changed work it must not change. A person has to check the history before work continues."),
        new("The run exceeded the model's context window", "The card is too large for the model. Split it into smaller cards."),
        new("The configured model is invalid", "The chosen model does not work with this account. Choose another model on the card."),
        new("The agent CLI could not refresh its OAuth session", "The sign-in to the model provider is no longer valid. A person has to sign in again."),
        new("The agent CLI could not launch or resume", "The agent program could not be started. Check the machine, then start the run again."),
        new("A transient environmental fault", "A technical fault did not go away after several tries. Start the run again when the machine works."),
        new("Escalated: * consecutive NOOPs", "The agent ended several times without doing any work. Check whether the card still needs to be done."),
        // Review
        new("Remote Review passed and delivery integration completed", "The review passed and the work is merged. Decide whether to accept it."),
        new("Remote Review finished, but the delivery or review result needs", "The review is finished, but its result is not clear. Decide whether to accept the work or send it back."),
        new("Remote Review exhausted its budget", "The review failed for a technical reason and all tries are used. Repair the machine that reviews, then start the review again."),
        new("Remote v1 review parked the card", "The review ended without a clear pass. A person has to look at the result."),
        new("Post-processing could not reach a review decision", "Studio could not evaluate the finished run. Start the review again."),
        new("Structured completion evidence remained incomplete", "The agent did not prove that every point of the card is done. A person has to check the result."),
        new("Evidence gate could not clear", "The agent did not prove that every point of the card is done. A person has to check the result."),
        new("Solution-quality gate could not clear", "The quality check still has concerns after the automatic repairs. A person has to decide how to continue."),
        new("Automatic round budget spent", "The card used all its automatic rounds. Decide whether the agent gets another round."),
        new("Review round * of * spent the review budget", "The card used all its automatic rounds. Decide whether the agent gets another round."),
        new("lint-scss failed twice in a row", "The check of the styles failed twice in a row. A person has to look at the cause."),
        // Test runs and merge
        new("Gate escalated: the gate host has been unreachable", "The test machine cannot be reached. Repair it, then start the test run again."),
        new("The verification gate could not run or complete", "The test run could not finish. Check the test machine, then start the test run again."),
        new("Integration conflict parked", "The work conflicts with other changes and could not be merged. A person has to decide how to continue."),
        new("Integration recovery stopped after", "The work could not be merged and all automatic tries are used. Try the merge again or send the card back."),
        new("Acceptance refused by the integration check", "The work was accepted, but it is not merged yet. Try the merge again."),
        new("The delivery is integrated and waits for the human verdict", "The work is merged and waits for a decision."),
        // Decision stream
        new("Batch record unreadable", "Studio cannot read its record of a shared test run. A person has to restore the record."),
        new("Batch running without a live gate", "A shared test run stopped before it was finished. Studio starts it again."),
        new("Batch * isolates its red members", "The shared test run of several cards failed. Studio now tests them in smaller groups to find the cause."),
        new("Batch * is red", "The shared test run of several cards failed. The cards wait until the cause is found."),
        new("Push of * has been pending", "Merged work was not sent to the shared repository for longer than expected."),
        new("Push of * is blocked", "Merged work could not be sent to the shared repository. Try the merge again on the card."),
        new("Review retry scheduler is", "The part of Studio that repeats failed reviews does not work. The waiting cards go to a person if it does not start again."),
        new("Line guardian budget exhausted", "The automatic repair of the main branch used all its tries. A person has to decide how to continue."),
        new("Line guardian requests", "The automatic repair of the main branch asks for permission for its next step."),
        // Records without a cause
        new("Parked with no recorded cause", "No reason was given."),
        new("Parked in human review before the escalation funnel existed", "This card was stopped before Studio recorded reasons."),
    ];

    /// <summary>A code an agent builds from a card key, such as "agt-12-implementation-not-integrated".</summary>
    internal const string WaitsForOtherCard = "The agent could not continue: the work of another card that it builds on is not merged yet.";

    /// <summary>The longest sentence of <see cref="Missing"/>.</summary>
    internal const int MissingLimit = 120;

    /// <summary>The sentence that names what is missing for the acceptance of a finished card, or null when nothing is.</summary>
    internal static string? Missing(string? readiness) => readiness switch
    {
        AcceptanceReadinessClasses.ReviewConcerns => "The review still has open concerns.",
        AcceptanceReadinessClasses.IntegratedUnverified => "A passing test run of the merged code is missing.",
        AcceptanceReadinessClasses.NotIntegrated => "The work is not merged yet.",
        AcceptanceReadinessClasses.VerdictStale => "The review covers an earlier version of the card or of the work.",
        AcceptanceReadinessClasses.NoContentVerdict => "The review of the content is missing.",
        AcceptanceReadinessClasses.WaitingDeploy => "The new version is not in use yet.",
        AcceptanceReadinessClasses.OwnerDecision => "Your answer to an open question is missing.",
        AcceptanceReadinessClasses.Blocked => "Studio cannot confirm yet that the work is complete.",
        _ => null,
    };

    internal static string? Find(string code)
        => Codes.GetValueOrDefault(code) ?? AgentCodes.GetValueOrDefault(code)
            ?? (code.EndsWith("-implementation-not-integrated", StringComparison.OrdinalIgnoreCase) ? WaitsForOtherCard : null);
}

/// <summary>A fixed message and the sentence that replaces the whole stored reason.</summary>
internal sealed record PlainReasonMessage(string FirstWords, string Sentence)
{
    private readonly Regex _pattern = new("^" + Regex.Escape(FirstWords).Replace(@"\*", ".{1,80}?", StringComparison.Ordinal),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal bool Matches(string reason) => _pattern.IsMatch(reason);
}
