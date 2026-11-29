namespace AgentStudio.Personas;

public sealed record EfficiencyMode(string Mode, int Cards, int CoveredCards, decimal KnownUsd,
    int UnpricedReceipts, long ObservedTokens, int Attempts, int UncoveredAttempts,
    IReadOnlyDictionary<string, int> Causes, IReadOnlyList<string> UncoveredCards);
public sealed record EfficiencyRoute(string? Model, string? Effort, string? Reason, bool? AboveStandard,
    int Receipts, long Tokens, decimal KnownUsd, int UnpricedReceipts);
public sealed record EfficiencyReviews(int ObservedExecutions, int DeliveryChanges, int SameDelivery,
    int Unknown, decimal KnownChangedDeliveryUsd, int UnpricedChangedDelivery, IReadOnlyList<string> Evidence);
public sealed record EfficiencyPeriod(MeasurementPeriod Period, int ObservedCallRows, int ClassifiableCalls,
    int RepeatedWaitCalls, long ObservedTokens, decimal KnownUsd, int UnpricedReceipts,
    int AboveStandardReceipts, int KnownRouteReceipts, IReadOnlyList<EfficiencyMode> Modes,
    IReadOnlyList<EfficiencyRoute> Routes, EfficiencyReviews Reviews);

internal sealed record EfficiencyInvocation(string Id, DateTime At, bool? WaitOnly,
    string? Card = null, string? Operation = null, string? ObservedStep = null, string? EvidenceRevision = null);
internal sealed record EfficiencyUsage(string Id, DateTime At, string? Card, string? Attempt,
    long Tokens, decimal? Usd, string? Model, string? Effort, string? Reason);
internal sealed record EfficiencyAttempt(string Card, string Id, string? Cause);
internal sealed record EfficiencyCard(string Id, string Mode, DateTime DeliveredAt);
internal sealed record EfficiencyReview(string Id, string Card, string? Dimension, string? Round,
    string? Sha, DateTime At, decimal? Usd);

internal sealed class InstallationSpend(
    IReadOnlyList<EfficiencyInvocation> calls, IReadOnlyList<EfficiencyUsage> usage,
    IReadOnlyList<EfficiencyAttempt> attempts, IReadOnlyList<EfficiencyCard> cards,
    IReadOnlyList<EfficiencyReview> reviews, bool usageComplete, bool callsComplete,
    IReadOnlyDictionary<MeasurementPeriod, (int All, int Work)>? imported = null)
{
    internal IReadOnlyList<string> Modes { get; } = TaskModes.All;

    internal MeasurementInput Waits(MeasurementPeriod period)
    {
        var classified = Calls(period);
        var rate = classified.Known == 0 ? (decimal?)null : 100m * classified.Repeats / classified.Known;
        var bound = classified.All == 0 || !callsComplete ? (decimal?)null : 100m * classified.Repeats / classified.All;
        return new(rate, classified.Repeats, classified.All, classified.Known, callsComplete, bound,
            classified.All == 0 ? [] : ["model-call-ledger"]);
    }

    private (int All, int Known, int Repeats) Calls(MeasurementPeriod period)
    {
        var prior = new Dictionary<(string, string, string, string), DateTime>();
        var historical = imported?.GetValueOrDefault(period) ?? default;
        int all = historical.All, known = historical.Work, repeats = 0;
        foreach (var group in calls.GroupBy(call => call.Id).OrderBy(group => group.Min(row => row.At))
                     .ThenBy(group => group.Key, StringComparer.Ordinal))
        {
            var call = group.OrderBy(row => row.At).First();
            if (call.At >= period.CutoffUtc) break;
            var inside = period.Contains(call.At);
            if (inside) all++;
            if (group.Any(row => row != call) || call.WaitOnly is null) continue;
            if (call.WaitOnly == false)
            {
                if (inside) known++;
                continue;
            }
            if (call.Card is null || call.Operation is null || call.ObservedStep is null
                || call.EvidenceRevision is null) continue;
            // An earlier call with the same clock timestamp does not prove ordering.
            var key = (call.Card, call.Operation, call.ObservedStep, call.EvidenceRevision);
            var repeated = prior.TryGetValue(key, out var first) && first < call.At;
            prior.TryAdd(key, call.At);
            if (!inside) continue;
            known++;
            if (repeated) repeats++;
        }
        return (all, known, repeats);
    }

    internal MeasurementInput Tokens(string mode, MeasurementPeriod period)
    {
        var (delivered, perCard, rounds) = Cohort(period, mode);
        var covered = delivered.Where(card => Covered(card.Id, perCard, rounds)).ToArray();
        var measured = covered.Select(card => perCard[card.Id].Sum(row => row.Tokens)).ToArray();
        return new(InstallationMeasurements.Median(measured), measured.Length == 0 ? null : measured.Sum(),
            delivered.Length, measured.Length, usageComplete, null, covered.Take(30).Select(card => card.Id).ToArray());
    }

    internal EfficiencyPeriod Summarize(MeasurementPeriod period)
    {
        var rows = DistinctUsage().Where(row => period.Contains(row.At)).ToArray();
        var classified = Calls(period);
        var routes = rows.GroupBy(row => (row.Model, row.Effort, row.Reason))
            .Select(group => new EfficiencyRoute(group.Key.Model, group.Key.Effort, group.Key.Reason,
                AboveStandard(group.Key.Model, group.Key.Effort), group.Count(), group.Sum(row => row.Tokens),
                group.Sum(row => row.Usd ?? 0), group.Count(row => row.Usd is null))).ToArray();
        var modes = Modes.Select(mode => Mode(period, mode)).Where(mode => mode.Cards > 0).ToArray();
        return new(period, classified.All, classified.Known, classified.Repeats, rows.Sum(row => row.Tokens),
            rows.Sum(row => row.Usd ?? 0), rows.Count(row => row.Usd is null),
            routes.Where(row => row.AboveStandard == true).Sum(row => row.Receipts),
            routes.Where(row => row.AboveStandard.HasValue).Sum(row => row.Receipts), modes, routes, Reviews(period));
    }

    private EfficiencyReviews Reviews(MeasurementPeriod period)
    {
        var unique = reviews.DistinctBy(row => row.Id).ToArray();
        var evidence = new List<string>();
        int observed = 0, changed = 0, same = 0, unpriced = 0;
        decimal price = 0;
        foreach (var row in unique.Where(row => period.Contains(row.At)))
        {
            observed++;
            if (row.Dimension is null || row.Round is null || row.Sha is null) continue;
            var earlier = unique.Where(old => old.Card == row.Card && old.Dimension == row.Dimension
                && old.Round != row.Round && old.At < row.At).ToArray();
            if (earlier.Length == 0) continue;
            var latest = earlier.Where(old => old.At == earlier.Max(item => item.At)).ToArray();
            if (latest.Length != 1 || latest[0].Sha is null || latest[0].Round is null) continue;
            if (latest[0].Sha == row.Sha) { same++; continue; }
            changed++;
            evidence.Add(row.Id);
            evidence.Add(latest[0].Id);
            if (row.Usd is { } known) price += known;
            else unpriced++;
        }
        return new(observed, changed, same, observed - changed - same, price, unpriced,
            evidence.Distinct().Take(50).ToArray());
    }

    private EfficiencyMode Mode(MeasurementPeriod period, string mode)
    {
        var (delivered, perCard, rounds) = Cohort(period, mode);
        var rows = perCard.SelectMany(group => group).ToArray();
        var missing = delivered.Where(card => !Covered(card.Id, perCard, rounds)).ToArray();
        var causes = rounds.GroupBy(row => row.Cause ?? "unknown").ToDictionary(group => group.Key, group => group.Count());
        var observedAttempts = rows.Where(row => row.Attempt is not null).Select(row => (row.Card, row.Attempt)).ToHashSet();
        var uncovered = rounds.Count(row => !observedAttempts.Contains((row.Card, row.Id)));
        return new(mode, delivered.Length, delivered.Length - missing.Length, rows.Sum(row => row.Usd ?? 0),
            rows.Count(row => row.Usd is null), rows.Sum(row => row.Tokens), rounds.Length, uncovered,
            causes, missing.Take(100).Select(card => card.Id).ToArray());
    }

    private (EfficiencyCard[] Cards, ILookup<string, EfficiencyUsage> Usage, EfficiencyAttempt[] Attempts)
        Cohort(MeasurementPeriod period, string mode)
    {
        var delivered = cards.Where(card => card.Mode == mode && period.Contains(card.DeliveredAt))
            .DistinctBy(card => card.Id).ToArray();
        var ids = delivered.Select(card => card.Id).ToHashSet();
        var rows = DistinctUsage().Where(row => row.Card is not null && ids.Contains(row.Card)
            && row.At < period.CutoffUtc).ToLookup(row => row.Card!);
        var rounds = attempts.Where(row => ids.Contains(row.Card)).GroupBy(row => (row.Card, row.Id))
            .Select(group =>
            {
                var causes = group.Select(row => row.Cause).OfType<string>().Distinct().Take(2).ToArray();
                return new EfficiencyAttempt(group.Key.Card, group.Key.Id, causes.Length == 1 ? causes[0] : null);
            }).ToArray();
        return (delivered, rows, rounds);
    }

    private static bool Covered(string card, ILookup<string, EfficiencyUsage> usage, EfficiencyAttempt[] rounds)
    {
        var observed = usage[card].Select(row => row.Attempt).ToHashSet();
        var expected = rounds.Where(round => round.Card == card).Select(round => round.Id).ToArray();
        return expected.Length > 0 && expected.All(observed.Contains)
            && !observed.Contains(null);
    }

    private IEnumerable<EfficiencyUsage> DistinctUsage() => usage.DistinctBy(row => row.Id);

    private static bool? AboveStandard(string? model, string? effort) => (model, effort) switch
    {
        ("gpt-6.2-astra", _) => true,
        (InstallationMeasurements.StandardModel, "high" or "xhigh" or "max" or "ultra") => true,
        (InstallationMeasurements.StandardModel, "none" or "minimal" or "low" or "medium") => false,
        _ => null,
    };
}
