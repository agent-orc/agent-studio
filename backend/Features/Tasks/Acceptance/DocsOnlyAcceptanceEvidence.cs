using System.Text.RegularExpressions;
using AgentStudio.Integration;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5228: decides from the integrated delivery's changed paths whether it
/// only changes documentation, the ground of the <c>docs-only</c> acceptance
/// evidence class. It narrows <see cref="DocsOnlyDeliveryPolicy"/>, which picks
/// the light integration gate, so every path accepted here also integrates as
/// documentation.
/// <list type="bullet">
/// <item>Markdown anywhere outside dot directories such as <c>.agent-studio/</c>,
/// <c>.agents/</c> and <c>.github/</c>, and outside the folders that feed code,
/// prompts or tests.</item>
/// <item>Plain text, images, and documentation pages without script only below
/// <c>docs/</c>. A page counts only when its content is known and carries no
/// script.</item>
/// </list>
/// Fail closed: an unknown or empty change set is not documentation-only.
/// </summary>
public static class DocsOnlyAcceptanceClassifier
{
    private static readonly HashSet<string> TextAndImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif", ".bmp", ".ico",
    };

    private static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".svg",
    };

    private static readonly Regex Script = new(
        @"<script\b|javascript:|\son[a-z]+\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <param name="changedPaths">Repository-relative paths of the integrated delivery.</param>
    /// <param name="pageContent">Reads a page of the delivery; null when its content is unknown.</param>
    public static bool IsDocumentationOnly(IReadOnlyList<string>? changedPaths, Func<string, string?>? pageContent = null)
        => FirstNonDocumentationPath(changedPaths, pageContent) is null && changedPaths is { Count: > 0 };

    /// <summary>The first path that is not documentation, or null when all are.</summary>
    public static string? FirstNonDocumentationPath(IReadOnlyList<string>? changedPaths,
        Func<string, string?>? pageContent = null)
    {
        if (changedPaths is null || changedPaths.Count == 0) return null;
        return changedPaths.FirstOrDefault(path => !IsDocumentationPath(path, pageContent));
    }

    public static bool IsDocumentationPath(string path, Func<string, string?>? pageContent = null)
    {
        if (!DocsOnlyDeliveryPolicy.IsDocsPath(path)) return false;
        var normalized = path.Replace('\\', '/').TrimStart('/');
        var extension = Path.GetExtension(normalized);
        if (string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase)) return true;
        if (!normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)) return false;
        if (TextAndImageExtensions.Contains(extension)) return true;
        return PageExtensions.Contains(extension)
               && pageContent?.Invoke(normalized) is { } content
               && !ContainsScript(content);
    }

    public static bool ContainsScript(string content) => Script.IsMatch(content);
}

/// <summary>Facts of one Human Review card for the <c>docs-only</c> evidence class.</summary>
/// <param name="DecisionCard">The card is a decision card.</param>
/// <param name="NoApplicableBuildTestGate">The current review's plan had no applicable build/test gate.</param>
/// <param name="DocumentationOnly">The integrated delivery only changes documentation.</param>
/// <param name="ReviewPassed">The current delivery's review settled with a Pass verdict.</param>
/// <param name="IntegrationVerified">The delivery is integrated and its verification permits completion.</param>
public sealed record DocsOnlyAcceptanceFacts(
    bool DecisionCard,
    bool NoApplicableBuildTestGate,
    bool DocumentationOnly,
    bool ReviewPassed,
    bool IntegrationVerified);

public sealed record DocsOnlyAcceptanceVerdict(bool Satisfied, string Reason);

/// <summary>
/// AGT-5228: when a documentation-only delivery has no applicable build/test
/// gate, its passed review and verified integration satisfy the acceptance
/// evidence as class <c>docs-only</c>. Decision cards stay with the Owner.
/// </summary>
public static class DocsOnlyAcceptancePolicy
{
    public const string EvidenceClass = "docs-only";

    public static DocsOnlyAcceptanceVerdict Decide(DocsOnlyAcceptanceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.DecisionCard) return new(false, "Decision cards stay with the Owner.");
        if (!facts.NoApplicableBuildTestGate)
            return new(false, "The review plan has an applicable build/test gate, or no settled plan names none.");
        if (!facts.DocumentationOnly) return new(false, "The delivery changes more than documentation.");
        if (!facts.ReviewPassed) return new(false, "The current delivery has no passed review verdict.");
        if (!facts.IntegrationVerified) return new(false, "The delivery's integration is not verified.");
        return new(true, "Documentation-only delivery: no build/test gate applies, the review passed and the integration is verified.");
    }
}

/// <summary>The <c>docs-only</c> evidence of one card, as the review projection and the timeline carry it.</summary>
public sealed record DocsOnlyAcceptanceEvidence(bool Satisfied, string Reason, string? ReviewId, string? IntegrationSha)
{
    public string? EvidenceClass => Satisfied ? DocsOnlyAcceptancePolicy.EvidenceClass : null;
}

/// <summary>
/// Reads the <see cref="DocsOnlyAcceptanceFacts"/> of a card and records an
/// acceptance on <c>docs-only</c> evidence on its timeline. The operator accept
/// path, the acceptance rail and the team acceptance right share it.
/// </summary>
public static class DocsOnlyAcceptanceEvidenceReader
{
    /// <param name="readFile">
    /// Reads a file of the reviewed commit (<c>sha</c>, <c>path</c>) to check a
    /// documentation page for script. Null on a Git-free read path: a page then
    /// counts as unknown and the delivery is not documentation-only.
    /// </param>
    public static DocsOnlyAcceptanceEvidence Read(TaskInfo card, AttemptAuthorityService? authority,
        TaskIntegrationStatus? integration, Func<string, string, string?>? readFile)
    {
        var projection = authority?.GetTaskProjection(TaskIdentity.AuthorityKey(card));
        var review = AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(
            projection?.CurrentReviewAttempt, projection?.CurrentRunAttempt);
        var settlement = review is null ? null : RemoteReviewSettlementPolicy.ReadAcceptedEntry(card.FolderPath, review);
        var reviewPassed = review is { State: AttemptLifecycleState.Completed, Outcome: ReviewTerminalOutcome.Pass }
            && settlement is not null;
        var verification = ReviewVerificationStore.Read(card.FolderPath);
        var noGate = review is not null && verification is not null
            && string.Equals(verification.AttemptId, review.AttemptId, StringComparison.Ordinal)
            && string.Equals(verification.BuildTestGate, ReviewBuildTestGateClasses.NotApplicable, StringComparison.Ordinal);
        // A shortened path list hides the rest of the delivery: unknown, not documentation.
        var workspace = settlement?.Report.Workspace;
        var paths = workspace is null || workspace.PathsShortened || workspace.OriginalDeliveryChangedPathCount is not null
            ? null : workspace.DeliveryChangedPaths;
        var resultSha = review?.Subject.ExpectedResultSha;
        Func<string, string?>? pages = readFile is null || string.IsNullOrWhiteSpace(resultSha)
            ? null : path => readFile(resultSha, path);
        var decisionCard = TaskKinds.IsDecision(card.Kind);
        var nonDocumentation = noGate ? DocsOnlyAcceptanceClassifier.FirstNonDocumentationPath(paths, pages) : null;
        var integrated = integration is { Status: IntegrationStatuses.Integrated }
            && IntegrationVerificationStates.PermitsCompletion(integration.Verification)
            && integration.Verification?.GateFailed != true;
        var verdict = DocsOnlyAcceptancePolicy.Decide(new DocsOnlyAcceptanceFacts(
            decisionCard, noGate, noGate && paths is { Count: > 0 } && nonDocumentation is null,
            reviewPassed, integrated));
        var reason = nonDocumentation is null || decisionCard ? verdict.Reason
            : $"{verdict.Reason} First other path: {nonDocumentation}.";
        return new DocsOnlyAcceptanceEvidence(verdict.Satisfied, reason, review?.AttemptId,
            integration?.Verification?.Sha);
    }

    /// <summary>Records once per review that the card was accepted on <c>docs-only</c> evidence.</summary>
    public static bool Record(TimelineLog timeline, string folder, DocsOnlyAcceptanceEvidence evidence, string actor)
    {
        if (!evidence.Satisfied || string.IsNullOrWhiteSpace(evidence.ReviewId)) return false;
        return timeline.Append(folder, new TimelineEvent
        {
            Ts = DateTime.UtcNow,
            Kind = TimelineEventKinds.AcceptanceEvidenceRecorded,
            Actor = actor,
            Summary = $"Acceptance evidence class {DocsOnlyAcceptancePolicy.EvidenceClass}: review {evidence.ReviewId}, "
                + $"integration {evidence.IntegrationSha ?? "unknown"}. {evidence.Reason}",
            Details = new()
            {
                ["evidenceClass"] = DocsOnlyAcceptancePolicy.EvidenceClass,
                ["reviewId"] = evidence.ReviewId,
                ["integrationSha"] = evidence.IntegrationSha ?? "",
            },
        }, row => row.Kind == TimelineEventKinds.AcceptanceEvidenceRecorded
            && row.Details?.GetValueOrDefault("reviewId") == evidence.ReviewId);
    }
}
