using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Dispatch;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

/// <summary>The answer to an Owner decision on a fit proposal; <see cref="Error"/> is null on success.</summary>
public sealed record FitProposalAnswer(StudioDecisionRecord? Record, string? CardKey, string? Error);

/// <summary>
/// AGT-5249, QD-D5 option B: the fit outcome report per fit rule, provider and month, and the monthly
/// pass that opens an Owner decision record for each fit table change the previous month supports. It
/// never edits <see cref="TablePath"/>: accepting a proposal creates a coding card that edits it.
/// </summary>
public sealed class FitOutcomeService(IFitOutcomeSource source, ProviderFitRegistry registry, StudioDecisionStore decisions,
    TaskScannerService scanner, TaskMutationService mutations, TimeProvider clock, ILogger<FitOutcomeService> logger)
{
    public const string TablePath = "backend/Policies/provider-fit.v1.json";
    internal const string DecisionKind = "provider-fit-proposal";
    internal const string Actor = "system:fit-outcomes";
    internal const string CreationSourcePrefix = "provider-fit-proposal:";
    private readonly object _gate = new();
    private string? _proposedMonth;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public FitOutcomeReport Report(DateTime from, DateTime to) =>
        MonolithTransitionAdapter.FitOutcomes(registry.Table, source.Collect(from, to), from, to);

    /// <summary>
    /// Opens the proposals of the last finished calendar month once. The decision source names the rule,
    /// month and table revision, so a repeated pass or a restart finds the open record instead of a second one.
    /// </summary>
    public IReadOnlyList<string> ProposeDue()
    {
        var now = Now;
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-1);
        lock (_gate)
        {
            if (_proposedMonth == MonthOf(month)) return [];
            var ids = Propose(month);
            _proposedMonth = MonthOf(month);
            return ids;
        }
    }

    /// <summary>Opens one Owner decision record per proposal of the calendar month that starts at <paramref name="month"/>.</summary>
    public IReadOnlyList<string> Propose(DateTime month)
    {
        var from = new DateTime(month.Year, month.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var report = Report(from, from.AddMonths(1));
        var now = Now;
        var ids = new List<string>();
        foreach (var proposal in report.Proposals)
        {
            var id = decisions.Create(
                StudioDecisionWriter.Source(DecisionKind, proposal.RuleId, MonthOf(from), proposal.TableRevision),
                null, Question(proposal), [new("accept", "Accept and create the card"), new("decline", "Decline")], new(),
                StudioDecisionWriter.Step(DecisionKind, now, null, Summary(proposal), Actor, "engine", StudioDecisionStatuses.Open)
                    with { FitProposal = proposal })
                ?? throw new InvalidOperationException("The decision record store is not configured.");
            logger.LogInformation("Fit outcome proposal {DecisionId}: rule {Rule} from {Current} to {Proposed}",
                id, proposal.RuleId, proposal.CurrentFit, proposal.ProposedFit);
            ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// The Owner accepts a proposal: a Ready coding card in <paramref name="project"/> edits the table, and
    /// the record links it. The card carries the record id, so a retry after a failed record write finds
    /// the card instead of creating a second one.
    /// </summary>
    public FitProposalAnswer Accept(string id, string project, string ownerId)
    {
        lock (_gate)
        {
            var (record, proposal, error) = Find(id);
            if (error is not null) return new(record, null, error);
            if (record!.Status == StudioDecisionStatuses.Decided && record.Choice == "accept")
                return new(record, record.Places.CardKeys.FirstOrDefault(), null);
            if (record.Status != StudioDecisionStatuses.Open) return new(record, null, "proposal-decided");
            var entry = scanner.GetWatchPaths().FirstOrDefault(path => path.Name.Equals(project, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return new(record, null, "project-not-found");

            var slug = "provider-fit-" + record.Id.ToLowerInvariant();
            var card = scanner.FindJob(slug, entry.Path);
            if (card is null)
            {
                var created = mutations.CreateJob(new()
                {
                    Id = slug, WatchPath = entry.Path, Mode = TaskModes.Coding, TargetState = TaskStates.Ready,
                    CreationSource = CreationSourcePrefix + record.Id, Title = Title(proposal!),
                    PromptMarkdown = Brief(record.Id, proposal!), CitedPaths = [TablePath],
                });
                card = created is null ? null : scanner.FindJob(created, entry.Path);
            }
            if (card is null) return new(record, null, "card-not-created");
            var key = card.Key ?? card.TaskKey;
            var step = StudioDecisionWriter.Step("provider-fit-proposal-accepted", Now, "accept",
                $"Accepted. Card {key} changes rule {proposal!.RuleId} to {proposal.ProposedFit} in {TablePath}.",
                "human:" + ownerId, "owner");
            decisions.Append(record.Id, "accept", step, linkedCard: key);
            return new(decisions.Read(record.Id), key, null);
        }
    }

    /// <summary>The Owner declines a proposal; the table stays as it is.</summary>
    public FitProposalAnswer Decline(string id, string ownerId, string? reason)
    {
        lock (_gate)
        {
            var (record, _, error) = Find(id);
            if (error is not null) return new(record, null, error);
            if (record!.Status == StudioDecisionStatuses.Decided && record.Choice == "decline") return new(record, null, null);
            if (record.Status != StudioDecisionStatuses.Open) return new(record, null, "proposal-decided");
            decisions.Append(record.Id, "decline", StudioDecisionWriter.Step("provider-fit-proposal-declined", Now, "decline",
                string.IsNullOrWhiteSpace(reason) ? "Declined the proposal." : reason.Trim(), "human:" + ownerId, "owner"));
            return new(decisions.Read(record.Id), null, null);
        }
    }

    private static string MonthOf(DateTime at) => at.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private (StudioDecisionRecord? Record, FitOutcomeProposal? Proposal, string? Error) Find(string id) =>
        decisions.Read(id) is { } record && record.Timeline[0].FitProposal is { } proposal
            ? (record, proposal, null) : (null, null, "proposal-not-found");

    private static string Question(FitOutcomeProposal proposal) =>
        $"Change the provider fit of rule {proposal.RuleId} from {proposal.CurrentFit} to {proposal.ProposedFit}";

    internal static string Summary(FitOutcomeProposal proposal) => FormattableString.Invariant(
        $"From {proposal.From:yyyy-MM-dd} to {proposal.To:yyyy-MM-dd}, rule {proposal.RuleId} (table {proposal.TableRevision}): ")
        + Line("claude", proposal.Claude) + "; " + Line("codex", proposal.Codex) + FormattableString.Invariant(
        $". First-round acceptance differs by {Math.Abs(proposal.DifferencePoints):0.0} points in favour of {proposal.ProposedFit}.");

    private static string Line(string provider, FitOutcomeStats stats) => FormattableString.Invariant(
        $"{provider} {stats.FirstRoundAccepted} of {stats.Cards} finished cards accepted in the first round ({100 * (stats.FirstRoundAcceptance ?? 0):0.0} %), ")
        + FormattableString.Invariant($"{stats.MeanReviewRounds ?? 0:0.00} review rounds per card, ")
        + (stats.MedianPointsPerCard is { } points
            ? FormattableString.Invariant($"median {points:0.###} points per card over {stats.PointsSampleCards} cards")
            : "no measured points per card");

    private static string Title(FitOutcomeProposal proposal) =>
        $"Provider fit table: rule {proposal.RuleId} to {proposal.ProposedFit}";

    private static string Brief(string decisionId, FitOutcomeProposal proposal) => $"""
        ## Goal

        In `{TablePath}`, set the `fit` of rule `{proposal.RuleId}` from `{proposal.CurrentFit}` to `{proposal.ProposedFit}`
        and raise the table `revision`. Change no other rule.

        ## Why

        The Owner accepted decision {decisionId} (QD-D5 option B: the fit table changes only through recorded
        Owner decisions backed by measured outcomes). {Summary(proposal)}

        ## Acceptance

        - `ProviderFitPolicyTests` pass with the new table.
        - The table revision is new, so later fit outcome proposals name it.
        """;
}
