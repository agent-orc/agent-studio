using AgentStudio.TaskServer.Contracts;
namespace AgentRunner;

/// <summary>
/// Builds the prompt handed to a standalone remote-runner CLI.
/// <para>
/// The task server deliberately exposes the operator-authored <c>prompt.md</c>
/// verbatim. The standalone runner adds the completion protocol at its execution
/// boundary. Repository-specific guidance is selected by the task server.
/// </para>
/// </summary>
public static class RemoteRunPrompt
{
    private const string FollowUpMarkerPrefix = "agent-studio-follow-up-claim-sha256:";

    /// <summary>
    /// AGT-4822: the block that opens the round prompt when the card checkout's
    /// own definition was invalid and the round was prepared with the
    /// integration target's definition. It names the file and the issue text
    /// (<see cref="AgentStudio.TaskServer.Contracts.ProjectDefinitionIssueText.RefusalReason"/>)
    /// as the first thing to fix.
    /// </summary>
    public static string CardDefinitionRepairPreface(
        AgentStudio.TaskServer.Contracts.ProjectDefinitionFallback fallback, string? cardSha)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        var path = AgentStudio.TaskServer.Contracts.ProjectPreparationPaths.Definition;
        return $"## First: repair `{path}`" + PromptText.NewLine + PromptText.NewLine
            + $"This card's branch{(string.IsNullOrWhiteSpace(cardSha) ? string.Empty : $" (commit {cardSha})")} "
            + $"carries an invalid `{path}`. This round was prepared with the integration target's definition "
            + $"({fallback.TargetRef} at {fallback.TargetSha}) instead. Fix `{path}` on this branch before any other "
            + "work, and check it with the repository's definition validation. The gate refuses the delivery while "
            + "the file stays invalid." + PromptText.NewLine + PromptText.NewLine
            + fallback.CardIssueText + PromptText.NewLine + PromptText.NewLine
            + "---" + PromptText.NewLine + PromptText.NewLine;
    }

    /// <summary>One-line timeline text of a definition substitution: both SHAs and the card's issues.</summary>
    public static string CardDefinitionSubstitutionEvent(
        AgentStudio.TaskServer.Contracts.ProjectDefinitionFallback fallback, string? cardSha)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return $"card-definition-substituted cardSha={(string.IsNullOrWhiteSpace(cardSha) ? "unknown" : cardSha)} "
            + $"targetRef={fallback.TargetRef} targetSha={fallback.TargetSha}: {fallback.CardIssueText}";
    }

    /// <summary>
    /// Adds a claimed follow-up as an identity-marked prompt block. Authored
    /// task text is deliberately not used for deduplication: a short follow-up
    /// such as "continue" may already occur in the task without having been
    /// delivered by this claim.
    /// </summary>
    public static ClaimedFollowUpApplication ApplyClaimedFollowUp(
        string taskPrompt,
        AgentStudio.TaskServer.Contracts.FollowUpDeliveryDto? followUp)
    {
        ArgumentNullException.ThrowIfNull(taskPrompt);
        if (followUp is null)
            return new ClaimedFollowUpApplication(taskPrompt, null);

        var block = ClaimedFollowUpBlock(followUp);
        if (ContainsClaimedFollowUp(taskPrompt, followUp))
            return new ClaimedFollowUpApplication(taskPrompt, followUp);

        var marker = ClaimedFollowUpMarker(followUp);
        if (taskPrompt.Contains(marker, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Claimed follow-up '{followUp.ClaimId ?? followUp.PromptSha256}' has an incomplete prompt block.");
        }

        var composed = taskPrompt.TrimEnd()
            + PromptText.NewLine + PromptText.NewLine
            + "---" + PromptText.NewLine + PromptText.NewLine
            + block;
        return new ClaimedFollowUpApplication(
            composed,
            ContainsClaimedFollowUp(composed, followUp) ? followUp : null);
    }

    /// <summary>
    /// A durable spec written by an older Windows runner has CRLF framing,
    /// but its authored follow-up body may still contain LF. Match the complete
    /// block with either framing while leaving that body unchanged.
    /// </summary>
    internal static bool ContainsClaimedFollowUp(
        string prompt,
        AgentStudio.TaskServer.Contracts.FollowUpDeliveryDto followUp)
    {
        return prompt.Contains(ClaimedFollowUpBlock(followUp), StringComparison.Ordinal)
               || prompt.Contains(ClaimedFollowUpBlock(followUp, "\r\n"), StringComparison.Ordinal);
    }

    private static string ClaimedFollowUpBlock(
        AgentStudio.TaskServer.Contracts.FollowUpDeliveryDto followUp,
        string newline = PromptText.NewLine)
    {
        var marker = ClaimedFollowUpMarker(followUp);
        return $"<!-- {marker} -->" + newline
            + $"## Follow-up for this run ({followUp.Mode})" + newline + newline
            + followUp.Prompt + newline
            + $"<!-- /{marker} -->" + newline;
    }

    private static string ClaimedFollowUpMarker(
        AgentStudio.TaskServer.Contracts.FollowUpDeliveryDto followUp)
    {
        var identity = string.IsNullOrWhiteSpace(followUp.ClaimId)
            ? $"legacy:{followUp.PromptSha256}"
            : followUp.ClaimId.Trim();
        return FollowUpMarkerPrefix
            + AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(identity);
    }

    public const string ModelRoutingPolicyInstruction =
        "Consult `docs/system/domains/model-routing-policy.md` as the authoritative source whenever " +
        "you select, recommend, override, or explain a model and thinking level. Never let quota or " +
        "cost cross its correctness-risk floors.";

    public const string ContributionGuideInstruction =
        "Consult `docs/start/contribution-and-style-guide.html` and treat it as the authoritative " +
        "source for contribution and style conventions.";

    public const string WorkflowDeliveryInstruction =
        "For GitHub repositories, files under `.github/workflows/` cannot be delivered because the Studio GitHub App lacks workflows permission. "
        + "Leave those files unchanged. Put any needed workflow change as a unified diff with its reason under the heading `## Owner step` in `JOB_RESULTS_DIR/status.md`.";

    public const string CompletionProtocol =
        "Orchestrator note: your reply MUST end with exactly one of " +
        "`[[TASK_DONE]]`, `[[TASK_BLOCKED:missing-dependency-xyz]]`, " +
        "`[[TASK_NEEDS_INPUT:choose-primary-column]]`, or `[[TASK_NOOP]]` as the final line. " +
        "Replace the example reason with the actual short reason; never emit the example text unchanged. " +
        "This is required, not optional. The orchestrator parses this token; " +
        "without it the run lands in review as missing-terminal-sentinel.";

    public static string Build(string taskPrompt) =>
        Build(taskPrompt, modeFraming: null, resultsDirectory: null);

    /// <summary>
    /// Builds the remote prompt with the server-composed per-mode framing block
    /// between the task body and the standing instructions. Prompt enrichment is
    /// one marked block inside this framing value, rather than a parallel prompt
    /// argument or a separately mutable runner-side channel.
    /// </summary>
    public static string Build(
        string taskPrompt,
        string? modeFraming,
        string? resultsDirectory = null,
        ArtifactTransferLimitsResponse? artifactLimits = null,
        string? summary = null,
        string? skillPreface = null,
        string? readOnlyCheckout = null)
    {
        ArgumentNullException.ThrowIfNull(taskPrompt);
        var framingBlock = string.IsNullOrWhiteSpace(modeFraming)
            ? string.Empty
            : modeFraming.Trim() + PromptText.NewLine + PromptText.NewLine;
        var resultsBlock = string.IsNullOrWhiteSpace(resultsDirectory)
            ? string.Empty
            : "Run context: result files (reports, screenshots, evidence - e.g. `results/report.html`) must be "
              + $"written into the absolute directory `{resultsDirectory.Trim()}` (also exported as the "
              + "`JOB_RESULTS_DIR` environment variable). Only files in that directory are collected and shipped "
              + "to the reviewer; a relative `results/` path inside the repository checkout is NOT collected and "
              + "is discarded with the temporary worktree."
              + (artifactLimits is null
                  ? string.Empty
                  : $" Keep each result file at or below {ArtifactTransferPolicy.FormatMb(artifactLimits.TransferFileLimitBytes)} MB "
                    + $"and all result files at or below {ArtifactTransferPolicy.FormatMb(artifactLimits.MaxTotalBytes)} MB total. "
                    + "Playwright traces and videos are not kept unless the task explicitly asks for them; "
                    + "do not copy node_modules or bin/obj output into results.")
              + PromptText.NewLine + PromptText.NewLine;
        // AGT-5655: Codex starts in the results folder, so the checkout must be named.
        var checkoutBlock = string.IsNullOrWhiteSpace(readOnlyCheckout)
            ? string.Empty
            : $"The repository checkout for this run is `{readOnlyCheckout.Trim()}`. It is read-only: read files there "
              + "by absolute path and write only into the results directory."
              + PromptText.NewLine + PromptText.NewLine;
        return skillPreface + AgentStudio.TaskServer.Contracts.TaskSummaryText.PrependToLaunch(taskPrompt.TrimEnd(), summary)
            + PromptText.NewLine + PromptText.NewLine
            + "---" + PromptText.NewLine + PromptText.NewLine
            + framingBlock
            + resultsBlock
            + checkoutBlock
            + "If the task asks for `status.md` or a result SHA, write the report under `JOB_RESULTS_DIR` "
            + "(for example `JOB_RESULTS_DIR/status.md`). Do not create or commit a repository-root `status.md` "
            + "for a card result report; edit that path only when the task explicitly treats it as project content. "
            + "The runner records the immutable result SHA on the card after delivery."
            + PromptText.NewLine + PromptText.NewLine
            + WorkflowDeliveryInstruction
            + PromptText.NewLine + PromptText.NewLine
            + CompletionProtocol + PromptText.NewLine;
    }
}

public sealed record ClaimedFollowUpApplication(
    string Prompt,
    AgentStudio.TaskServer.Contracts.FollowUpDeliveryDto? AcknowledgedFollowUp)
{
    public bool ShouldAcknowledge => AcknowledgedFollowUp is not null;
}
