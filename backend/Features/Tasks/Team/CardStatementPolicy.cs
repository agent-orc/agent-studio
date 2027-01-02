using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.Tasks;

/// <summary>
/// Turns the stored facts of a card into one statement per role (AGT-5870). Pure: no files, clock or model.
/// </summary>
internal static class CardStatementPolicy
{
    internal const int HeadlineLimit = 90;
    /// <summary>A card may cost this many times the median of its project.</summary>
    internal const int MedianFactor = 3;

    private static readonly (string Topic, string Label)[] Topics =
    [
        (CardReviewTopics.Requirements, "Requirements"), (CardReviewTopics.Code, "Code"),
        (CardReviewTopics.Documentation, "Documentation"), (CardReviewTopics.Tests, "Tests and proof"), (CardReviewTopics.Look, "Look"),
    ];

    /// <summary>What a role says, before the member that holds it is known.</summary>
    internal sealed record Words(string State, string Headline, string Text, CardStatementSource Source, int Objections = 0);

    /// <summary>The verdict of the review lead on the current delivery, with the reasons the member wrote.</summary>
    internal sealed record Verdict(string Choice, string Reasons, DateTimeOffset At);

    internal static CardReviewRound Round(CardReviewVerdicts round)
    {
        var aspects = Topics.SelectMany(topic => round.Verdicts.Where(verdict => CardReviewTopics.Of(verdict.Aspect) == topic.Topic).TakeLast(1)
                .Select(verdict => Aspect(topic.Topic, verdict)))
            .Concat(round.Verdicts.Where(verdict => CardReviewTopics.Of(verdict.Aspect) is null)
                .Select(verdict => Aspect(CardReviewTopics.Checks, verdict))
                .Where(aspect => aspect.State is CardReviewResults.Remarks or CardReviewResults.Failed))
            .ToArray();
        var result = round.Outcome is ReviewOutcomeKinds.ReviewInfra || aspects.Length == 0 && round.Outcome is not ReviewOutcomeKinds.Pass
                ? CardReviewResults.CouldNotRun
            : aspects.Any(aspect => aspect.State == CardReviewResults.Failed)
                || round.Outcome is ReviewOutcomeKinds.ProductFailure or ReviewOutcomeKinds.DeliveryMergeConflict
                    or ReviewOutcomeKinds.DesignChangesRequired ? CardReviewResults.Failed
            : aspects.Any(aspect => aspect.State == CardReviewResults.Remarks) ? CardReviewResults.Remarks
            : CardReviewResults.Passed;
        return new(round.Number, round.AttemptId, result, round.FinishedAt, round.Machine, round.Summary, aspects);
    }

    private static CardReviewAspect Aspect(string topic, ReviewVerdictDto verdict)
        => new(topic, verdict.Aspect, AspectVerdictMarkerParser.NormalizeStatusToken(verdict.Status) switch
        {
            "pass" => CardReviewResults.Passed,
            "concerns" => CardReviewResults.Remarks,
            "block" => CardReviewResults.Failed,
            _ => verdict.Status.Equals("infrastructure", StringComparison.OrdinalIgnoreCase) ? CardReviewResults.Failed : null,
        }, DecisionShortText.Plain(verdict.Summary), verdict.CarriedOverFrom is not null);

    /// <summary>The four aspects of the quality lead in the latest round that has verdicts, and the conditions.</summary>
    internal static Words Quality(IReadOnlyList<CardReviewRound> rounds, CardConditions conditions)
    {
        var round = rounds.LastOrDefault(item => item.Aspects.Any(Judged));
        if (round is null) return Unreviewed(rounds);
        var aspects = round.Aspects.Where(Judged).ToArray();
        var failed = aspects.Where(aspect => aspect.State == CardReviewResults.Failed).ToArray();
        var remarks = aspects.Where(aspect => aspect.State == CardReviewResults.Remarks
            // The conditions say what the requirements lack. Once each of them was checked, the remark is answered.
            && (aspect.Topic != CardReviewTopics.Requirements || !conditions.Recorded
                || conditions.Items.All(item => item.Check is null) && conditions.Unresolved == 0)).ToArray();
        var objections = remarks.Length + conditions.Unresolved;
        var shown = failed.Length > 0 ? failed : remarks.Length > 0 ? remarks : [];
        var first = shown.FirstOrDefault() ?? aspects[0];
        var headline = shown.Length == 0 && conditions.Items.FirstOrDefault(item => item.Objects) is { } open
            ? Headline("Not fully proven: " + open.Text) : Headline(first.Summary);
        var text = string.Join('\n', aspects.Select(aspect => $"{Label(aspect.Topic)}: {aspect.Summary}"));
        if (conditions is { Recorded: true, Items.Count: > 0 })
            text += $"\n{conditions.Items.Count - conditions.Unresolved} of {conditions.Items.Count} conditions are proven"
                + (conditions.Items.Any(item => item.Check is not null) ? " or were checked again." : ".");
        var topics = (shown.Length > 0 ? shown : aspects).Select(aspect => Label(aspect.Topic)).ToList();
        if (shown.Length == 0 && objections > 0) topics = [Label(CardReviewTopics.Requirements)];
        return new(failed.Length > 0 ? CardStatementStates.DoesNotFit : objections > 0 ? CardStatementStates.Objection : CardStatementStates.Fits,
            headline, text, new($"Review round {round.Number}, {Join(topics)}", round.FinishedAt), failed.Length > 0 ? 0 : objections);

        static bool Judged(CardReviewAspect aspect)
            => aspect.State is not null && aspect.Topic is not (CardReviewTopics.Documentation or CardReviewTopics.Checks);
    }

    /// <summary>The acceptance verdict of the member, else the result of the latest round.</summary>
    internal static Words Review(IReadOnlyList<CardReviewRound> rounds, Verdict? verdict)
    {
        if (verdict is not null)
        {
            var accepts = verdict.Choice == AcceptanceTeamDecisions.Accept;
            var reasons = DecisionShortText.Plain(verdict.Reasons);
            return new(accepts ? CardStatementStates.Fits : CardStatementStates.DoesNotFit,
                reasons.Length > 0 ? Headline(reasons) : accepts ? "The delivery can be accepted." : "The delivery needs another round.",
                reasons, new("Acceptance verdict", verdict.At));
        }
        if (rounds.LastOrDefault() is not { } round) return Unreviewed(rounds);
        var (state, headline) = round.Result switch
        {
            CardReviewResults.Passed => (CardStatementStates.Fits, $"Review round {round.Number} passed."),
            CardReviewResults.Remarks => (CardStatementStates.Objection, $"Review round {round.Number} passed with remarks."),
            CardReviewResults.Failed => (CardStatementStates.DoesNotFit, $"Review round {round.Number} did not pass."),
            _ => (CardStatementStates.Waits, $"Review round {round.Number} could not run to its end."),
        };
        var objections = state == CardStatementStates.Objection ? round.Aspects.Count(aspect => aspect.State == CardReviewResults.Remarks) : 0;
        return new(state, headline, DecisionShortText.Plain(round.Summary), new($"Review round {round.Number}", round.FinishedAt), objections);
    }

    private static Words Unreviewed(IReadOnlyList<CardReviewRound> rounds)
        => rounds.Count == 0
            ? new(CardStatementStates.Waits, "Waits for the first review.", "No review of this card has finished yet.", new("No review yet", null))
            : new(CardStatementStates.Waits, "Waits for a review that runs to its end.", "No review round gave a verdict yet.",
                new($"Review round {rounds[^1].Number}", rounds[^1].FinishedAt));

    /// <summary>Integration, full check and deploy, in fixed sentences.</summary>
    internal static Words Release(CardDeliveryResponse delivery)
    {
        var branch = delivery.IntegrationBranch;
        if (delivery.Deploys is { Live: true } live)
        {
            var deploy = live.Items.FirstOrDefault(item => item.Id == live.LiveId);
            return Say(CardStatementStates.Fits, deploy is null ? "Live." : $"Live with deploy {deploy.Name}.", "Production runs this change.",
                "Deploy", deploy?.LiveSince);
        }
        if (delivery.Document || delivery.IntegrationStatus == IntegrationStatuses.NotApplicable)
            return Say(CardStatementStates.Fits, "Nothing to merge or to deploy.", "The card changes no code.", "Delivery", delivery.DeliveredAt);
        if (delivery.Merge is not { } merge || delivery.IntegrationStatus is IntegrationStatuses.Partial)
            return delivery.IntegrationStatus switch
            {
                IntegrationStatuses.ConflictSkipped => Say(CardStatementStates.DoesNotFit, $"Could not be merged into {branch}.",
                    "The delivery has to be repaired before it can go live.", "Merge", delivery.DeliveredAt),
                IntegrationStatuses.Partial => Say(CardStatementStates.Waits, $"Only a part of the change is on {branch}.",
                    "The rest waits for its merge.", "Merge", delivery.Merge?.At),
                _ when delivery.DeliveredAt is null => Say(CardStatementStates.Waits, "Waits for a delivery.",
                    "The card has no change to merge yet.", "No delivery yet", null),
                _ => Say(CardStatementStates.Waits, $"Not on {branch} yet.", "The change waits for its merge.", "Delivery", delivery.DeliveredAt),
            };
        var next = delivery.Deploys is null ? "The project records no deploys." : "Goes live with the next deploy.";
        return delivery.FullCheck switch
        {
            { State: "green" } check => Say(CardStatementStates.Fits, delivery.Deploys is null ? $"Already on {branch}." : $"Already on {branch}. {next}",
                $"The full check of {branch} is green." + (delivery.Deploys is null ? " " + next : ""), "Merge and full check", check.At ?? merge.At),
            { State: "red" } check => Say(CardStatementStates.DoesNotFit, $"Already on {branch}, but its full check is red.",
                "It cannot go live before the check is green.", "Merge and full check", check.At ?? merge.At),
            { State: "running" } => Say(CardStatementStates.Waits, $"Already on {branch}. Its full check is running.", next, "Merge and full check", merge.At),
            { } => Say(CardStatementStates.Waits, $"Already on {branch}. Its full check has not run yet.", next, "Merge and full check", merge.At),
            null => Say(CardStatementStates.Fits, delivery.Deploys is null ? $"Already on {branch}." : $"Already on {branch}. {next}",
                "The project runs no full check." + (delivery.Deploys is null ? " " + next : ""), "Merge", merge.At),
        };

        static Words Say(string state, string headline, string text, string source, DateTimeOffset? at) => new(state, headline, text, new(source, at));
    }

    /// <summary>The cost of the card against the median of the cards its project finished.</summary>
    internal static Words Cost(CardCostFigure cost, CardCostMedian? median, int days)
    {
        var source = new CardStatementSource("Usage of this card", null);
        if (cost.CostUsd is not { } usd)
            return new(CardStatementStates.Waits, "No usage is recorded yet.", "The card has used no model that reports its usage.", source);
        var partial = cost.Complete ? "" : " A model without a price is not counted.";
        if (median is null)
            return new(CardStatementStates.Waits, $"Cost {Usd(usd)} so far, with nothing to compare it with.",
                $"The project finished no card with a cost in the last {days} days.{partial}", source);
        var fits = usd <= median.CostUsd * MedianFactor;
        var times = (usd / median.CostUsd).ToString("0.0", CultureInfo.InvariantCulture);
        return new(fits ? CardStatementStates.Fits : CardStatementStates.DoesNotFit,
            fits ? $"Cost {Usd(usd)}, {times} times the median of the project."
                : $"Cost {Usd(usd)}, more than {MedianFactor} times the median of the project.",
            $"The median of {(median.Cards == 1 ? "1 card" : $"{median.Cards} cards")} from the last {days} days is {Usd(median.CostUsd)}."
                + (fits ? "" : $" This card cost {times} times as much.") + partial, source);
    }

    internal static CardStatement Statement(string roleId, string role, string memberId, string name, string? portraitUrl, Words words)
    {
        var statement = new CardStatement(roleId, role, memberId, name, portraitUrl, words.State, words.Objections, words.Headline, words.Text, words.Source, "");
        return statement with { Revision = Revision(statement) };
    }

    internal static CardTeamResponse WithRevision(CardTeamResponse view) => view with { Revision = Revision(view with { Revision = "" }) };

    internal static string Headline(string text) => DecisionShortText.Sentence(text, HeadlineLimit);

    private static string Label(string topic) => Topics.First(item => item.Topic == topic).Label;

    private static string Join(IReadOnlyList<string> labels)
        => labels.Count < 2 ? string.Concat(labels) : $"{string.Join(", ", labels.SkipLast(1))} and {labels[^1]}";

    private static string Usd(decimal value) => "$" + value.ToString(value is > 0 and < 0.01m ? "0.0000" : "0.00", CultureInfo.InvariantCulture);

    private static string Revision<T>(T view)
        => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(view, JsonSerializerOptions.Web)))[..16];
}
