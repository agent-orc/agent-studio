using AgentStudio.Projects;
using AgentStudio.Clients;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TestRuns;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Personas;

public sealed class InstallationQualitySources(IDevelopCoverageGit git, ProjectSettingsService settings,
    TaskIntegrationStatusService verification, PostMergeRunStore postMerge, BatchGateStore batch,
    HostTelemetryStore telemetry)
{
    internal QualityFacts Read(IReadOnlyList<ProjectRecord> projects, IReadOnlyList<TaskInfo> tasks,
        MeasurementPeriod period, CancellationToken ct)
    {
        var refs = new List<IntegrationRefFacts>();
        var failures = new List<QualityFailure>();
        var guards = new List<QualityGuard>();
        var gaps = new List<string>();
        foreach (var project in projects.Where(project => !project.Archived).OrderBy(project => project.Id))
        {
            ct.ThrowIfCancellationRequested();
            var branch = settings.Get(project.DisplayName).IntegrationBranch;
            branch = string.IsNullOrWhiteSpace(branch) ? "develop" : branch.Trim();
            string? sha = null;
            var evidence = new List<TipEvidence>();
            try
            {
                sha = ReviewObservationStore.ValidSha(git.Tip(project.DisplayName, branch));
                if (sha is null) gaps.Add($"integration-ref/{project.Id}/{branch}");
                var runs = postMerge.Read(project.Id).Runs;
                foreach (var run in runs)
                {
                    if (run.FinishedAtUtc is not { } end) continue;
                    var measurement = PostMergeCoveragePolicy.LastMeasurement(
                        new(project.Id, "", null, null, null, [run]));
                    if (measurement is not null)
                        evidence.Add(new($"post-merge/{project.Id}/{run.Id}", run.TipSha, end.UtcDateTime, run.Status));
                    if (!period.Contains(end.UtcDateTime)) continue;
                    foreach (var test in (run.TestVerdicts ?? []).Where(test => test.SuiteCategory == "guard"
                                 && test.Attempts.Any(attempt => attempt.Phase == PostMergeRunPhases.Initial
                                     && attempt.Result == PostMergeTestResults.Fail
                                     && InstallationQuality.SameSha(attempt.Sha, run.TipSha))))
                        guards.Add(new(test.Test, project.Id, run.TipSha,
                            run.Failure?.AttributedTaskId is { } affected ? [affected] : [],
                            [$"post-merge/{project.Id}/{run.Id}"]));
                }

                failures.AddRange(InstallationQuality.Diagnose(project.Id,
                    WithHostLoad(runs, period.CutoffUtc), period));
                foreach (var task in tasks.Where(task => WatchPathComparison.PathsEqual(task.WatchPath, project.StorageLocation)))
                {
                    var receipt = verification.ReadVerificationRecord(task.FolderPath);
                    if (receipt is { Sha: { } tested } && receipt.RecordedAtUtc != default &&
                        IntegrationVerificationProjection.SameBranch(receipt.IntegrationBranch, branch))
                    {
                        var state = receipt is { State: IntegrationVerificationStates.Verified, GateVerdict: "Ok" }
                            ? "green" : receipt.GateFailed ? "red" : null;
                        if (state is not null && receipt.RecordedAtUtc.UtcDateTime < period.CutoffUtc)
                            evidence.Add(new($"verification/{project.Id}/{task.Id}/{receipt.RecordedAtUtc:O}", tested,
                                receipt.RecordedAtUtc.UtcDateTime, state));
                    }

                    if (task.LastActivity >= period.StartUtc)
                        guards.AddRange(TaskGuards(project, task, period));
                }
                ReadBatch(project, branch, evidence);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                               or System.Text.Json.JsonException)
            {
                SilentCatch.Note(exception, "Installation Quality lead: source read failed");
                gaps.Add($"verification/{project.Id}/{branch}");
            }
            refs.Add(new(project.Id, branch, sha, evidence));
            if (!evidence.Any(row => InstallationQuality.SameSha(row.Sha, sha) && row.AtUtc < period.CutoffUtc))
                gaps.Add($"exact-tip-verification/{project.Id}/{branch}");
        }
        return new(refs, failures, guards.GroupBy(guard => (guard.Project, guard.Id, guard.Sha))
            .Select(group => group.First() with
            {
                AffectedChanges = group.SelectMany(row => row.AffectedChanges).Distinct().ToArray(),
                Evidence = group.SelectMany(row => row.Evidence).Distinct().ToArray(),
            }).ToArray(), gaps);
    }

    private PostMergeRunRecord[] WithHostLoad(IReadOnlyList<PostMergeRunRecord> runs, DateTime through)
    {
        var samples = new Dictionary<string, IReadOnlyList<HostTelemetrySample>>(StringComparer.Ordinal);
        return runs.Select(run =>
        {
            if (run is not { ExecutionHost: { Length: > 0 } host, FinishedAtUtc: { } end }
                || run.Envelope?.PeakLoadPerCore is not null || end.UtcDateTime < through.AddDays(-14)) return run;
            if (!samples.TryGetValue(host, out var points))
                samples[host] = points = telemetry.Query(host, "14d", through).Points;
            var maximum = points.Where(point => point.Timestamp >= run.StartedAtUtc.UtcDateTime
                    && point.Timestamp < end.UtcDateTime && point.CpuCores > 0)
                .Select(point => point.Load1 / point.CpuCores).Max();
            return maximum > PostMergeClaimProtocol.MaxLoadPerCore
                ? run with { StartLoadPerCore = maximum } : run;
        }).ToArray();
    }

    private void ReadBatch(ProjectRecord project, string branch, List<TipEvidence> evidence)
    {
        var manifests = batch.ListManifests().Where(row =>
            IntegrationVerificationProjection.SameBranch(row.Scope.IntegrationBranch, branch))
            .Select(row => row.BatchId).ToHashSet(StringComparer.Ordinal);
        foreach (var row in batch.ListExecutions(project.DisplayName).Where(row => row.BatchId is not null && row.BatchRunId is not null))
        {
            if (!manifests.Contains(row.BatchId!)) continue;
            var verdict = batch.ReadVerdict(row.BatchId!, row.BatchRunId!);
            if (verdict?.Outcome == "pass" && InstallationQuality.SameSha(verdict.TestedCandidateSha, row.TestedSha))
                evidence.Add(new($"batch/{project.Id}/{row.BatchRunId}", row.TestedSha, row.CompletedAtUtc.UtcDateTime, "green"));
            if (verdict?.Outcome == "fail" && InstallationQuality.SameSha(verdict.TestedCandidateSha, row.TestedSha)
                && batch.RunFailures(project.DisplayName, row.BatchId!, row.BatchRunId!).Count > 0)
                evidence.Add(new($"batch/{project.Id}/{row.BatchRunId}", row.TestedSha, row.CompletedAtUtc.UtcDateTime, "red"));
        }
    }

    private static IEnumerable<QualityGuard> TaskGuards(ProjectRecord project, TaskInfo task, MeasurementPeriod period)
    {
        var directory = Path.Combine(task.FolderPath, "post-steps");
        if (!Directory.Exists(directory)) yield break;
        foreach (var pattern in new[] { "pre-develop-build-gate", "pre-main-test-gate" })
        foreach (var path in Directory.EnumerateFiles(directory, $"{pattern}-*.log"))
        {
            if (!period.Contains(File.GetLastWriteTimeUtc(path))) continue;
            var gate = TaskScopedTestEvidenceReader.ReadGate(path, pattern, "Integration gate");
            if (gate?.GuardFailures is not { } guardIds) continue;
            foreach (var guard in guardIds)
                yield return new(guard, project.Id, gate.Commit,
                    [string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey],
                    [$"gate/{project.Id}/{task.Id}/{gate.Id}"]);
        }
    }
}
