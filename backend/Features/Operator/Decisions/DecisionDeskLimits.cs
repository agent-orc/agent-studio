using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5401: bounds the lists of one decision answer that grow with the
/// delivery. The bound belongs to the read; the shared delivery types and the
/// other pages that use them keep their full content.
/// </summary>
internal static class DecisionDeskLimits
{
    internal const int Entries = 50;

    /// <summary>AGT-5395: the entries of each list in the brief view, which a phone reads.</summary>
    internal const int BriefEntries = 20;

    /// <summary>The entry limit of a read. File names keep their limit in every read.</summary>
    internal static int For(bool allEntries) => allEntries ? int.MaxValue : Entries;

    internal static int For(DecisionDeskQuery query) => query.IsBrief ? BriefEntries : For(query.AllEntries);

    /// <summary>
    /// The brief view of an answer: the lists outside the delivery share its limit
    /// and state their full size. Options, permitted actions and recorded Dossier
    /// answers stay complete, because an answer needs all of them. The texts a
    /// person reads before the answer are plain, without markup and machine identifiers.
    /// </summary>
    internal static DecisionDeskDetail Brief(DecisionDeskDetail detail, TaskInfo? card) => detail with
    {
        Question = Plain(detail.Question),
        WhyNow = DecisionShortText.Plain(detail.WhyNow),
        Requester = Plain(detail.Requester),
        NoAnswerOutcome = Plain(detail.NoAnswerOutcome),
        Options = detail.Options.Select(option => option with
        {
            Label = DecisionShortText.Plain(option.Label) is { Length: > 0 } label ? label : option.Id,
            Consequences = Plain(option.Consequences), Effort = Plain(option.Effort), Risk = Plain(option.Risk),
        }).ToArray(),
        Recommendation = detail.Recommendation.Value is { } advice
            ? detail.Recommendation with { Value = advice with { Reason = Plain(advice.Reason) } } : detail.Recommendation,
        Delivery = detail.Delivery is { } delivery
            ? delivery with { Brief = delivery.Brief with { Original = Plain(delivery.Brief.Original),
                Current = delivery.Brief.Current is { } current ? Plain(current) : null } } : null,
        ShortText = card?.Decision is not null && detail.Delivery is null ? PlainReason.OfCard(card) : detail.PlainReason,
        Totals = new(detail.WhatWaits.Value?.Count ?? 0, detail.Delivery?.Totals.Evidence ?? detail.Evidence.Count,
            detail.DecisionPoints?.Count ?? 0),
        WhatWaits = detail.WhatWaits.Value is { } waits
            ? detail.WhatWaits with { Value = First(waits, BriefEntries) } : detail.WhatWaits,
        Evidence = First(detail.Evidence, BriefEntries),
        DecisionPoints = detail.DecisionPoints is { } points ? First(points, BriefEntries) : null,
        PersonStep = detail.PersonStep is { } step ? step with { Evidence = First(step.Evidence, BriefEntries) } : null,
    };

    private static string? Plain(string? text) => text is null ? null : DecisionShortText.Plain(text);

    private static DeskEvidence<string> Plain(DeskEvidence<string> text) => text with { Value = Plain(text.Value) };

    private static DeskBrief Plain(DeskBrief brief) => brief with
    {
        Goal = brief.Goal with { Sentence = Plain(brief.Goal.Sentence) },
        ExpectedOutput = brief.ExpectedOutput with { Sentence = Plain(brief.ExpectedOutput.Sentence) },
        Acceptance = brief.Acceptance with { Sentence = Plain(brief.Acceptance.Sentence) },
    };

    internal static IReadOnlyList<T> First<T>(IReadOnlyList<T> rows, int limit)
        => rows.Count <= limit ? rows : rows.Take(limit).ToArray();

    /// <summary>The newest rows of a list in chronological order.</summary>
    internal static IReadOnlyList<T> Last<T>(IReadOnlyList<T> rows, int limit)
        => rows.Count <= limit ? rows : rows.Skip(rows.Count - limit).ToArray();

    internal static TaskIntegrationVerification? Limit(TaskIntegrationVerification? proof, int limit)
        => proof is null || proof.GateNeutralCommits.Count <= limit ? proof
            : proof with { GateNeutralCommits = First(proof.GateNeutralCommits, limit) };

    /// <summary>All repositories of the delivery share one limit for their commits.</summary>
    internal static TaskIntegrationStatus? Limit(TaskIntegrationStatus? status, int limit)
    {
        if (status is null) return null;
        var left = limit;
        var repositories = new List<TaskRepositoryIntegrationStatus>(status.Repositories.Count);
        foreach (var repository in status.Repositories)
        {
            repositories.Add(repository.Commits.Count <= left ? repository
                : repository with { Commits = repository.Commits.Take(left).ToList() });
            left -= Math.Min(left, repository.Commits.Count);
        }
        return status with { Repositories = repositories, Verification = Limit(status.Verification, limit) };
    }
}
