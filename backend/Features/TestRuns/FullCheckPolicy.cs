using AgentStudio.Gates;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TestRuns;

internal sealed record FullCheckCapture(FullCheck Check, IReadOnlyList<FullCheckReport> Reports);
internal sealed record SuiteResults(string Suite, IReadOnlyList<FullCheckCase>? Cases);

/// <summary>Project an accepted receipt into observations. This policy has no verdict authority.</summary>
internal static class FullCheckPolicy
{
    internal static bool ValidReports(PostMergeRunRecord run)
        => run.Reports is null || run.Status is ("green" or "red" or "inconclusive")
            && run.Reports.Count <= run.Verdicts.Count
            && run.Reports.All(pair => !string.IsNullOrWhiteSpace(pair.Key)
                && run.Verdicts.Any(v => v.Command == pair.Key)
                && pair.Value is { Suite: { Length: <= 128 } suite } && !string.IsNullOrWhiteSpace(suite));

    internal static bool ValidPromotion(PromotionCheckRequest? check, DateTimeOffset finish)
        => check is null || check.RunId is { Length: > 0 and <= 80 }
            && check.RunId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && check.StartedAtUtc != default && check.StartedAtUtc <= finish
            && check.Stages is { Count: <= 256 }
            && check.Stages.All(stage => stage is { DurationMs: >= 0, Name.Length: <= 256 }
                && !string.IsNullOrWhiteSpace(stage.Name)
                && (stage.Suite is null ? stage.Report is null
                    : stage.Suite.Length <= 128 && !string.IsNullOrWhiteSpace(stage.Suite)));

    internal static bool Includes(PostMergeRunRecord run)
        => run.Status is "green" or "red" or "inconclusive"
            && (run.SuiteSelection is null || Deploy.FullCheckEvidence.IsFull(run));

    internal static bool Includes(BuildTestGateRequest request, BuildTestGateResult result)
        => request.IsFullCheckSource && result.VerdictSource != GateVerdictSource.CacheHit
            && (result.TestSelection?.Level ?? request.RequiredTestLevel) == TestExecutionLevels.Full;

    internal static FullCheckCapture PostMerge(PostMergeRunRecord run, IReadOnlyDictionary<string, FullCheckReport>? reports)
    {
        var stages = run.Verdicts.Select((v, index) => new CheckStage(
            v.SuiteId ?? FullCheckReport.SuiteFor(v.Command) ?? $"command-{index + 1}", v.DurationMs)).ToArray();
        var suites = new List<FullCheckReport>();
        foreach (var verdict in run.Verdicts)
        {
            var report = reports?.GetValueOrDefault(verdict.Command);
            var suite = FullCheckReport.SuiteFor(verdict.Command)
                ?? (verdict.SuiteId?.StartsWith("lint-", StringComparison.Ordinal) == false ? verdict.SuiteId : null);
            if (suite is not null) suites.Add(new(suite, report?.Payload));
        }
        foreach (var command in run.Commands.Except(run.Verdicts.Select(v => v.Command)))
        {
            if (FullCheckReport.SuiteFor(command) is { } suite && suites.All(item => item.Suite != suite))
                suites.Add(new(suite, null));
        }
        return new(new(run.Id, run.TipSha, "post-merge-" + run.Kind, run.StartedAtUtc,
            run.FinishedAtUtc ?? run.StartedAtUtc, run.Status != "inconclusive" && !run.Verdicts.Any(v => v.TimedOut)
                && run.Commands.All(command => run.Verdicts.Any(v => v.Command == command ||
                    v.SuiteId is { } id && run.SuiteSelection?.SuiteCommands.GetValueOrDefault(id) == command)),
            stages), suites);
    }

    internal static FullCheckCapture Gate(GateRunLedgerRow row, BuildTestGateRequest request, BuildTestGateResult result)
    {
        var processes = result.Processes.Where(p => p.Phase != BuildTestGateRunner.FlakyRerunPhase).ToArray();
        var reports = new List<FullCheckReport>();
        var sharded = processes.Where(p => p.Phase == BuildTestGateRunner.TestShardPhase)
            .Select(p => FullCheckReport.SuiteFor(p.Command)).OfType<string>().ToHashSet();
        foreach (var process in processes)
        {
            if (process.CaseReport is { } report) reports.Add(report);
            else if (FullCheckReport.SuiteFor(process.Command) is { } suite)
            {
                if (!sharded.Contains(suite) || process.Phase == BuildTestGateRunner.TestShardPhase)
                    reports.Add(new(suite, null));
            }
            else if (process.CommandKind == VerifyCommandKind.Test) reports.Add(new(process.Stage?.StageId ?? process.Command, null));
        }
        foreach (var command in result.TestSelection?.SelectedCommands ?? [])
            if (FullCheckReport.SuiteFor(command) is { } suite && reports.All(item => item.Suite != suite))
                reports.Add(new(suite, null));
        var stages = result.StageDurationsMs.Count > 0
            ? result.StageDurationsMs.Select(pair => new CheckStage(pair.Key, pair.Value)).ToArray()
            : processes.Select(p => new CheckStage(p.Stage?.StageId ?? p.Phase,
                (long)(p.CompletedAtUtc - p.StartedAtUtc).TotalMilliseconds)).ToArray();
        var finished = !result.IsInfrastructureFailure && !processes.Any(p => p.TimedOut || p.Cancelled)
            && (result.TestSelection?.FullSuiteRan ?? result.Verdict == BuildTestGateVerdict.Ok);
        return new(new(row.RunId, result.TestedSha ?? request.ExpectedSha,
            request.GateId is "batch-gate" or "batch-base" ? request.GateId : "pre-deploy",
            result.GateStartedAtUtc ?? row.StartedAtUtc ?? row.RequestedAtUtc,
            result.GateCompletedAtUtc ?? row.FinishedAtUtc, finished, stages), reports);
    }

    internal static FullCheckCapture Promotion(ReleaseSuiteVerdict verdict, PromotionCheckRequest check)
    {
        var stages = check.Stages.Select(stage => new CheckStage(stage.Name, stage.DurationMs)).ToArray();
        var suites = check.Stages.Where(stage => stage.Suite is not null).Select(stage =>
            FullCheckReport.FromCompressedFile(stage.Suite!, stage.Report, stage.Suite == "frontend"));
        return new(new(check.RunId, verdict.CommitSha, "pre-deploy", check.StartedAtUtc,
            verdict.FinishedAtUtc, check.Finished, stages), suites.ToArray());
    }

    internal static (CheckSummary Summary, Dictionary<(string Suite, string Class, string Name), FullCheckCase> Cases)
        Summarize(FullCheck check, IEnumerable<SuiteResults> reports)
    {
        var cases = new Dictionary<(string Suite, string Class, string Name), FullCheckCase>();
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var suites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var report in reports)
        {
            suites.Add(report.Suite);
            if (report.Cases is not { } rows)
            {
                missing.Add(report.Suite);
                continue;
            }
            foreach (var item in rows)
            {
                var key = (report.Suite, item.ClassName, item.Name);
                // Preserve the first failure and never let a skipped shard erase an execution.
                if (cases.TryGetValue(key, out var prior) && (prior.Outcome == "failed" || item.Outcome == "skipped"))
                    continue;
                cases[key] = item;
            }
        }
        var groups = cases.ToLookup(pair => pair.Key.Suite, pair => pair.Value);
        var counts = suites.Order(StringComparer.Ordinal).Select(suite =>
        {
            var rows = groups[suite];
            return new CheckSuite(suite, missing.Contains(suite) ? "no result" : "reported",
                rows.Count(), rows.Count(row => row.Outcome == "passed"), rows.Count(row => row.Outcome == "failed"),
                rows.Count(row => row.Outcome == "skipped"));
        }).ToArray();
        return (new CheckSummary(check, counts, counts.Sum(suite => suite.Failed)), cases);
    }
}
