using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <summary>
/// The durable receipt side of a merge gate: one numbered evidence log per gate
/// run, and the exact-SHA reader that decides whether a recovery may reuse a
/// verdict instead of running the gate again.
///
/// <para>
/// Split out of <see cref="MergeIntoDevelopRunner"/> so that restart recovery
/// (<see cref="InterruptedIntegrationGateRecoveryService"/>) reads receipts
/// through exactly the same rule the runner writes and reuses them by: a
/// receipt applies only when its expected AND tested SHA are the very object
/// the branch would release. Anything else - a receipt for an earlier merge, a
/// half-written file from a killed process - is not a verdict.
/// </para>
///
/// <para>
/// AGT-2853: writing a receipt is also the point where the gate's flaky re-run
/// becomes visible, so <see cref="Record"/> keeps both halves of that evidence
/// together - the <c>flakyQuarantined</c> header line in the log, and the card
/// timeline event when a timeline is available.
/// </para>
/// </summary>
public static class IntegrationGateReceipts
{
    /// <summary>
    /// AGT-5603: the test counts of one gate log, summed over its sharded suites. Null when the log is not an
    /// executed run of the full suite that got through every selected suite, or when it carries no counts.
    /// </summary>
    internal static GateTestCountReceipt? ReadFullRunTestCounts(string path)
    {
        try
        {
            var body = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            var header = body.Split("\n--- ", 2)[0].Split('\n');
            string? Value(string key) => header.FirstOrDefault(line => line.StartsWith(key, StringComparison.Ordinal)) is { } line
                ? HeaderValue(line, key) : null;
            if (Value("verdictSource=") != nameof(GateVerdictSource.Executed)
                || !DateTimeOffset.TryParse(Value("recordedAtUtc="), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var recordedAt)
                || ReadBlock<TestSelectionAudit>(body, "test-selection.json") is not { FullSuiteRan: true }
                || ReadBlock<List<SuiteTestCounts>>(body, "test-shards.json") is not { Count: > 0 } suites)
                return null;
            return new(recordedAt.UtcDateTime, suites.Aggregate(GateTestCounts.None, (sum, suite) => sum.Add(suite.Tests)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SilentCatch.Note(ex, "IntegrationGateReceipts: an unreadable gate log has no test counts");
            return null;
        }
    }

    private sealed record SuiteTestCounts(GateTestCounts Tests);

    /// <summary>
    /// Reads the newest durable gate receipt for one exact subject. A receipt is
    /// applicable only when both the expected and tested SHAs match; malformed
    /// or partial crash debris is ignored and forces a fresh gate.
    /// </summary>
    public static BuildTestGateResult? ReadExact(
        string jobFolderPath,
        string prefix,
        string expectedSha)
        => ReadNewest(
            jobFolderPath,
            [prefix],
            testedSha => string.Equals(testedSha, expectedSha, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// AGT-3002: the newest receipt across <paramref name="prefixes"/> whose
    /// expected and tested SHA agree and whose tested SHA satisfies
    /// <paramref name="testedMatches"/> - typically "is, or has the same tree
    /// as, the exact integration-branch SHA". Callers must select the gate
    /// prefix for their target branch; a pre-develop receipt cannot prove a
    /// pre-main full-suite gate. Receipts are ordered by write time.
    /// </summary>
    public static BuildTestGateResult? ReadNewest(
        string jobFolderPath,
        IReadOnlyList<string> prefixes,
        Func<string, bool> testedMatches)
    {
        var dir = Path.Combine(jobFolderPath, "post-steps");
        if (!Directory.Exists(dir)) return null;

        // One prefix keeps its numbered order; several are interleaved by write time.
        var paths = prefixes
            .SelectMany(prefix => Directory.GetFiles(dir, $"{prefix}-*.log"))
            .OrderByDescending(path => prefixes.Count == 1 ? 0 : File.GetLastWriteTimeUtc(path).Ticks)
            .ThenByDescending(EvidenceIndex);
        foreach (var path in paths)
        {
            try
            {
                using var reader = new StreamReader(path);
                var verdictLine = reader.ReadLine();
                var shaLine = reader.ReadLine();
                var reasonLine = reader.ReadLine();
                if (verdictLine is null || shaLine is null || reasonLine is null) continue;

                var verdictValue = HeaderValue(verdictLine, "verdict=");
                var recordedExpected = HeaderValue(shaLine, "expectedSha=");
                var recordedTested = HeaderValue(shaLine, "testedSha=");
                if (!Enum.TryParse<BuildTestGateVerdict>(verdictValue, ignoreCase: true, out var verdict)
                    || !ReviewSubjectStore.IsValidResultSha(recordedTested)
                    || !string.Equals(recordedExpected, recordedTested, StringComparison.OrdinalIgnoreCase)
                    || !testedMatches(recordedTested!))
                {
                    continue;
                }

                var exitValue = HeaderValue(verdictLine, "exit=");
                int? exitCode = int.TryParse(exitValue, out var parsedExitCode)
                    ? parsedExitCode
                    : null;
                _ = long.TryParse(HeaderValue(verdictLine, "durationMs="), out var durationMs);
                var reason = reasonLine.StartsWith("reason=", StringComparison.Ordinal)
                    ? reasonLine["reason=".Length..]
                    : "Recovered durable gate verdict.";
                // Older receipts put testSelectionAuditDigest directly after reason.
                // Only the named provenance header may supply cache metadata.
                var nextLine = reader.ReadLine();
                var provenanceLine = nextLine?.StartsWith("verdictSource=", StringComparison.Ordinal) == true
                    ? nextLine
                    : string.Empty;
                var cached = HeaderValue(provenanceLine, "verdictSource=") == nameof(GateVerdictSource.CacheHit);
                var originalTime = DateTimeOffset.TryParse(
                    HeaderValue(provenanceLine, "originalCompletedAtUtc="), out var parsedTime)
                    ? parsedTime : (DateTimeOffset?)null;
                var encodedOriginPath = HeaderValue(provenanceLine, "originalEvidencePathB64=");
                var originPath = cached && !string.IsNullOrEmpty(encodedOriginPath)
                    ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encodedOriginPath))
                    : null;
                var body = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
                return new BuildTestGateResult(
                    verdict,
                    exitCode,
                    durationMs,
                    string.Empty,
                    reason,
                    false,
                    false)
                {
                    ExpectedSha = recordedExpected,
                    TestedSha = recordedTested == "n/a" ? null : recordedTested,
                    FailureKind = Enum.TryParse<BuildTestGateFailureKind>(HeaderValue(verdictLine, "failureKind="), out var kind)
                        ? kind : BuildTestGateFailureKind.None,
                    VerdictSource = cached ? GateVerdictSource.CacheHit : GateVerdictSource.Executed,
                    GateRunId = cached ? HeaderValue(provenanceLine, "originalRunId=") : null,
                    GateCompletedAtUtc = originalTime,
                    OriginEvidencePath = originPath,
                    GateProfileDigest = HeaderValue(provenanceLine, "profileDigest="),
                    PipelineDefinitionVersion = int.TryParse(
                        HeaderValue(provenanceLine, "pipelineDefinitionVersion="), out var definitionVersion)
                        ? definitionVersion : null,
                    ToolchainIdentity = HeaderValue(provenanceLine, "toolchainIdentity="),
                    TestSelection = ReadBlock<TestSelectionAudit>(body, "test-selection.json"),
                    BackendGuards = ReadBlock<IntegrationBackendGuardEvidence>(body, "backend-guards.json"),
                    IntegrationGateOwner = HeaderValue(provenanceLine, "integrationGateOwner="),
                };
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "IntegrationGateReceipts: corrupt gate evidence is ignored");
            }
        }

        return null;
    }

    /// <summary>
    /// AGT-4694: whether one card holds an executed (not cache-reused) gate
    /// receipt with a passing verdict written after <paramref name="since"/>.
    /// It is the durable proof that the lane's gate route ran a gate after a
    /// host fault. Unreadable receipts prove nothing.
    /// </summary>
    internal static bool PassedSince(string jobFolderPath, string prefix, DateTimeOffset since, string? host = null)
        => ReadPassedSince(jobFolderPath, prefix, since, host) is not null;

    internal static (DateTimeOffset PassedAt, string TestedSha)? ReadPassedSince(
        string jobFolderPath, string prefix, DateTimeOffset since, string? host = null)
    {
        var dir = Path.Combine(jobFolderPath, "post-steps");
        if (!Directory.Exists(dir)) return null;
        (DateTimeOffset PassedAt, string TestedSha)? latest = null;
        foreach (var path in Directory.GetFiles(dir, $"{prefix}-*.log"))
        {
            try
            {
                var passedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                if (passedAt <= since || passedAt <= latest?.PassedAt) continue;
                using var reader = new StreamReader(path);
                var verdictLine = reader.ReadLine();
                var shaLine = reader.ReadLine() ?? string.Empty;
                var testedSha = HeaderValue(shaLine, "testedSha=");
                _ = reader.ReadLine();
                var provenanceLine = reader.ReadLine() ?? string.Empty;
                if (verdictLine is null
                    || !Enum.TryParse<BuildTestGateVerdict>(HeaderValue(verdictLine, "verdict="), true, out var verdict)
                    || verdict is not (BuildTestGateVerdict.Ok or BuildTestGateVerdict.Warn)
                    || !ReviewSubjectStore.IsValidResultSha(testedSha)
                    || !string.Equals(HeaderValue(shaLine, "expectedSha="), testedSha, StringComparison.OrdinalIgnoreCase)
                    || HeaderValue(provenanceLine, "verdictSource=") != nameof(GateVerdictSource.Executed)
                    || host is not null && !ExecutedOnHost(HeaderValue(provenanceLine, "executor="), host))
                    continue;
                // Evidence may be copied or restored with a newer filesystem timestamp.
                // The original receipt time fences those historical passes as well.
                while (reader.ReadLine() is { } line && !line.StartsWith("--- ", StringComparison.Ordinal))
                {
                    if (!line.StartsWith("recordedAtUtc=", StringComparison.Ordinal)) continue;
                    if (DateTimeOffset.TryParse(HeaderValue(line, "recordedAtUtc="), out var recordedAt)
                        && recordedAt < passedAt)
                        passedAt = recordedAt;
                    break;
                }
                if (passedAt > since && (latest is null || passedAt > latest.Value.PassedAt))
                    latest = (passedAt, testedSha!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "IntegrationGateReceipts: an unreadable receipt proves no passed gate");
            }
        }
        return latest;
    }

    private static bool ExecutedOnHost(string? executor, string host)
        => executor?.StartsWith("sharded:", StringComparison.Ordinal) == true
            ? executor["sharded:".Length..].Split(',').Any(part =>
                string.Equals(ExecutorHost(part), host, StringComparison.OrdinalIgnoreCase))
            : string.Equals(ExecutorHost(executor), host, StringComparison.OrdinalIgnoreCase);

    private static string? ExecutorHost(string? executor)
    {
        if (executor is null) return null;
        var separator = executor.IndexOf('/');
        var transport = executor.IndexOf(':');
        if (transport < 0 || separator <= transport + 1
            || executor[..transport] is not ("ssh" or "gate" or "pull"))
            return null;
        return executor[(transport + 1)..separator];
    }

    /// <summary>Only the latest environment failure may offer a candidate for a fresh gate.</summary>
    internal static string? ReadEnvironmentCandidate(string jobFolderPath, string prefix)
    {
        var dir = Path.Combine(jobFolderPath, "post-steps");
        if (!Directory.Exists(dir)) return null;
        var path = Directory.GetFiles(dir, $"{prefix}-*.log").OrderByDescending(EvidenceIndex).FirstOrDefault();
        if (path is null) return null;
        try
        {
            using var reader = new StreamReader(path);
            var verdict = reader.ReadLine() ?? "";
            var shaLine = reader.ReadLine() ?? "";
            var sha = HeaderValue(shaLine, "expectedSha=");
            return HeaderValue(verdict, "failureKind=") == nameof(BuildTestGateFailureKind.Environment)
                   && HeaderValue(verdict, "verdict=") == nameof(BuildTestGateVerdict.Fail)
                   && ReviewSubjectStore.IsValidResultSha(sha)
                   && sha == HeaderValue(shaLine, "testedSha=") ? sha : null;
        }
        catch (IOException ex)
        {
            SilentCatch.Note(ex, "IntegrationGateReceipts: candidate receipt unavailable");
            return null;
        }
    }

    /// <summary>
    /// The failed declared stage recorded in one gate receipt's resource
    /// evidence, or null when the receipt is absent, unreadable, or its red
    /// step ran no declared stage.
    /// </summary>
    internal static FailedGateStage? ReadFailedStage(string jobFolderPath, string? evidenceRef)
    {
        if (string.IsNullOrWhiteSpace(evidenceRef)) return null;
        try
        {
            var path = Path.GetFullPath(Path.Combine(jobFolderPath, evidenceRef));
            var root = Path.GetFullPath(jobFolderPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path)) return null;
            var body = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            var entries = ReadBlock<List<ResourceEvidenceEntry>>(body, "resource-evidence.json");
            return FailedGateStage.From(entries?.Select(entry => new BuildTestGateProcessEvidence
            {
                Command = entry.Command ?? "",
                Phase = entry.Phase ?? "verification",
                Stage = entry.Stage,
            }));
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "IntegrationGateReceipts: unreadable stage evidence keeps the generic follow-up");
            return null;
        }
    }

    internal static bool LastProcessObservedFailedTests(string body)
    {
        try
        {
            var entries = ReadBlock<List<ResourceEvidenceEntry>>(
                body.Replace("\r\n", "\n", StringComparison.Ordinal), "resource-evidence.json");
            return entries?.LastOrDefault()?.FailedTestsObserved == true;
        }
        catch (System.Text.Json.JsonException)
        {
            // Legacy or incomplete evidence can still be classified from its output.
            return false;
        }
    }

    private sealed record ResourceEvidenceEntry(
        string? Command, string? Phase, GateStageEvidence? Stage, bool FailedTestsObserved = false);

    internal static T? ReadBlock<T>(string body, string name) where T : class
    {
        var marker = $"--- {name} ---\n";
        var start = body.IndexOf(marker, StringComparison.Ordinal);
        var output = body.IndexOf("--- last-300-lines ---\n", StringComparison.Ordinal);
        if (start < 0 || output >= 0 && start >= output) return null;
        start += marker.Length;
        var end = body.IndexOf("\n--- ", start, StringComparison.Ordinal);
        return System.Text.Json.JsonSerializer.Deserialize<T>(
            end < 0 ? body[start..] : body[start..end]);
    }

    internal static int EvidenceIndex(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var separator = name.LastIndexOf('-');
        return separator >= 0 && int.TryParse(name[(separator + 1)..], out var index)
            ? index
            : 0;
    }

    internal static string? HeaderValue(string line, string key)
    {
        var start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return null;
        start += key.Length;
        var end = line.IndexOf(' ', start);
        return end < 0 ? line[start..] : line[start..end];
    }

    internal static string SlowTestReport(BuildTestGateResult result)
    {
        var originalBudget = result.Processes.Select(p => p.OriginalBudgetMs).FirstOrDefault(value => value > 0);
        if (result.ViolatedBudget is null && (originalBudget == 0 || result.DurationMs < originalBudget * .8))
            return string.Empty;
        var slowest = result.Processes.SelectMany(p => p.SlowTests.Select(test => new
            {
                p.Command, test.Name, test.DurationMs, test.Source,
            }))
            .OrderByDescending(test => test.DurationMs).Take(10).ToArray();
        return "--- slowest-tests.json (top 10 completed tests/collections; partial on cutoff) ---\n"
               + System.Text.Json.JsonSerializer.Serialize(slowest,
                   new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n"
               + (slowest.Length == 0 ? "No completed test timings were reported before cutoff.\n" : "");
    }

    /// <summary>
    /// AGT-3232: the sharded suites of the gate run - shards, hosts, lanes,
    /// durations, test counts, failed tests and each re-run - as one JSON block.
    /// The per-class timings that feed the next plan stay out of the log.
    /// </summary>
    internal static string TestShardReport(BuildTestGateResult result)
    {
        if (result.TestShards.Count == 0) return string.Empty;
        var suites = result.TestShards.Select(suite => new
        {
            suite.SuiteId,
            suite.Command,
            suite.ShardCount,
            suite.CountSource,
            suite.Strategy,
            suite.PlanDigest,
            suite.Lanes,
            suite.Hosts,
            suite.WallMs,
            suite.SerialWallMs,
            suite.Tests,
            Shards = suite.Shards.Select(shard => new
            {
                Shard = shard.Index + 1,
                shard.Host,
                shard.Lane,
                shard.Classes,
                shard.EstimatedMs,
                shard.DurationMs,
                shard.ExitCode,
                shard.Outcome,
                shard.Detail,
                shard.Tests,
                shard.FailedTests,
                shard.Rerun,
            }),
        });
        return "--- test-shards.json ---\n"
               + System.Text.Json.JsonSerializer.Serialize(suites,
                   new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// The rung a receipt records (AGT-3070): exact on Remote Review reuse,
    /// none when no gate ran because its source was missing, otherwise full.
    /// </summary>
    internal static string GateRung(BuildTestGateResult result, IntegrationGateReuseDecision? reuse)
        => reuse?.Reused == true ? "exact"
            : result.FailureKind == BuildTestGateFailureKind.MissingSource ? "none" : "full";

    /// <summary>
    /// Writes one numbered gate-evidence log into the job's <c>post-steps</c>
    /// folder (<c>&lt;prefix&gt;-N.log</c>): verdict, exact expected / tested SHA,
    /// the flaky re-run audit, the test-selection audit, and the tail of the
    /// command output. Same shape for both merge gates, so the evidence reads
    /// identically whether main or develop was the target. When
    /// <paramref name="timeline"/> is supplied, quarantined flaky tests are also
    /// appended to the card timeline. <paramref name="reuse"/> is the
    /// integration gate's Remote Review reuse decision (AGT-2839); a gate that
    /// never evaluated one records that explicitly rather than staying silent.
    /// </summary>
    public static void Record(
        string jobFolderPath,
        string prefix,
        BuildTestGateResult result,
        TimelineLog? timeline = null,
        IntegrationGateReuseDecision? reuse = null,
        long? mergeLockWaitMs = null,
        TimeProvider? time = null, string? deliverySha = null,
        IReadOnlyList<string>? fallbackQuarantineUnproven = null)
    {
        DeliveryFailureEvidence.RecordGate(jobFolderPath, result);
        var dir = Path.Combine(jobFolderPath, "post-steps");
        Directory.CreateDirectory(dir);
        var index = Directory.GetFiles(dir, $"{prefix}-*.log").Length + 1;
        var selection = System.Text.Json.JsonSerializer.Serialize(
            result.TestSelection,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var dependencyCache = System.Text.Json.JsonSerializer.Serialize(
            result.DependencyCache,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var dependencyCacheDecision = System.Text.Json.JsonSerializer.Serialize(
            result.DependencyCacheDecision,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var budget = result.ViolatedBudget is null
            ? "budget=none"
            : $"budget={result.ViolatedBudget.Name} limitMs={result.ViolatedBudget.LimitMs} " +
              $"consumedMs={result.ViolatedBudget.ConsumedMs} phase={result.ViolatedBudget.Phase}";
        // AGT-2853: the flake list is evidence, not a footnote. It is written on
        // its own header line so an operator greps one gate log for it, and it is
        // appended to the card timeline so the same names accumulate across cards.
        var flaky =
            $"retryPerformed={result.RetryPerformed.ToString().ToLowerInvariant()} " +
            $"classification={result.FlakyClassification ?? "none"} " +
            $"flakyQuarantined={(result.FlakyQuarantinedFailures.Count == 0
                ? "none"
                : string.Join(", ", result.FlakyQuarantinedFailures))}";
        var preparationCacheRetry =
            $"preparationCacheRetryPerformed={result.PreparationCacheRetryPerformed.ToString().ToLowerInvariant()}";
        // The first three lines are the durable-recovery header parsed by
        // ReadExact; the reuse line is appended after it so a new field can
        // never shift that contract (AGT-2839).
        var reuseLine = reuse is null
            ? "reviewReuse=not-evaluated"
            : $"reviewReuse={reuse.Token} attempt={reuse.ReviewAttemptId ?? "none"} reason={reuse.Reason}";
        deliverySha ??= IntegrationGateJournal.Read(jobFolderPath)?.DeliverySha;
        var body =
            $"verdict={result.Verdict} exit={result.ExitCode?.ToString() ?? "n/a"} durationMs={result.DurationMs} failureKind={result.FailureKind}\n" +
            $"expectedSha={result.ExpectedSha ?? "n/a"} testedSha={result.TestedSha ?? "n/a"} deliverySha={deliverySha ?? "n/a"}\n" +
            $"reason={result.Reason}\n" +
            $"verdictSource={result.VerdictSource} originalRunId={result.GateRunId ?? "n/a"} originalCompletedAtUtc={result.GateCompletedAtUtc?.ToString("O") ?? "n/a"} originalEvidencePathB64={Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(result.OriginEvidencePath ?? ""))} profileDigest={result.GateProfileDigest ?? "n/a"} pipelineDefinitionVersion={result.PipelineDefinitionVersion?.ToString() ?? "n/a"} toolchainIdentity={result.ToolchainIdentity ?? "n/a"}" +
            (result.Executor is { } executor ? $" executor={executor}" : "") +
            (result.IntegrationGateOwner is { } owner ? $" integrationGateOwner={owner}" : "") + "\n" +
            $"testSelectionAuditDigest={result.TestSelectionAuditDigest ?? "n/a"}\n" +
            $"gateRung={GateRung(result, reuse)}\n" +
            $"testLevel={result.TestSelection?.Level ?? "unknown"}\n" +
            SuiteSelectionEvidence.Summary(result.TestSelection) + "\n" +
            $"recordedAtUtc={(time ?? TimeProvider.System).GetUtcNow():O}\n" +
            $"gateQueueWaitMs={result.GateQueueWaitMs} mergeLockWaitMs={mergeLockWaitMs?.ToString() ?? "unknown"} gateCollisionDetected={result.GateCollisionDetected.ToString().ToLowerInvariant()}\n" +
            reuseLine + "\n" +
            budget + "\n" +
            flaky + "\n" +
            preparationCacheRetry + "\n" +
            $"guardViolation={result.GuardViolation.ToString().ToLowerInvariant()} testQuarantined=" +
            (result.QuarantinedFailures.Count == 0
                ? "none"
                : string.Join(", ", result.QuarantinedFailures.Select(hit => $"{hit.Test}@{hit.Card}<={hit.ExpiresOn:yyyy-MM-dd}"))) +
            "\n" +
            // AGT-5392: quarantined tests without a clear area hold only their own
            // folder, so a delivery elsewhere passes without their proof.
            "fallbackQuarantineUnproven=" + (fallbackQuarantineUnproven is not { Count: > 0 }
                ? "none" : string.Join(", ", fallbackQuarantineUnproven)) + "\n" +
            $"gateAttempts={result.GateAttempts} stageTimingsIncomplete={result.StageTimingsIncomplete.ToString().ToLowerInvariant()}\n" +
            "gateRetryReasons=" + System.Text.Json.JsonSerializer.Serialize(result.GateRetryReasons) + "\n" +
            "--- stage-durations-ms.json ---\n" +
            System.Text.Json.JsonSerializer.Serialize(result.StageDurationsMs) + "\n" +
            "--- dependency-cache-decision.json ---\n" +
            dependencyCacheDecision + "\n" +
            "--- dependency-cache.json ---\n" +
            dependencyCache + "\n" +
            "--- test-selection.json ---\n" +
            selection + "\n" +
            (result.BackendGuards is { } guards
                ? "--- backend-guards.json ---\n" + System.Text.Json.JsonSerializer.Serialize(guards) + "\n"
                : "") +
            (result.ProjectDefinitionIssues.Count > 0
                ? "--- project-definition-issues.json ---\n" + System.Text.Json.JsonSerializer.Serialize(result.ProjectDefinitionIssues) + "\n"
                : "") +
            "--- resource-evidence.json ---\n" +
            System.Text.Json.JsonSerializer.Serialize(result.Processes.Select(process => new
            {
                process.Command, process.Phase, process.Stage, process.Resources, process.OriginalBudgetMs,
                process.BudgetExtension, process.ViolatedBudget, process.FailedTestsObserved,
                process.FailureMessages,
            }), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n" +
            SlowTestReport(result) +
            TestShardReport(result) +
            "--- last-300-lines ---\n" +
            result.Output;
        var path = Path.Combine(dir, $"{prefix}-{index}.log");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(body));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        if (timeline is not null)
        {
            if (result.VerdictSource == GateVerdictSource.CacheHit)
                timeline.Append(jobFolderPath, TimelineEventKinds.GateVerdictCacheHit,
                    TimelineActors.System,
                    $"Cached {prefix} {result.Verdict} for {result.TestedSha}; original run {result.GateCompletedAtUtc:O}",
                    details: new Dictionary<string, string>
                    {
                        ["testedSha"] = result.TestedSha ?? "",
                        ["profileDigest"] = result.GateProfileDigest ?? "",
                        ["originalRunId"] = result.GateRunId ?? "",
                        ["originalCompletedAtUtc"] = result.GateCompletedAtUtc?.ToString("O") ?? "",
                        ["originalEvidencePath"] = result.OriginEvidencePath ?? "",
                    });
            GateFlakyRerunReceipts.Record(
                timeline, jobFolderPath, prefix, result.TestedSha, result.FlakyQuarantinedFailures);
            if (result.PreparationCacheRetryPerformed)
            {
                timeline.Append(
                    jobFolderPath,
                    TimelineEventKinds.IntegrationGatePreparationCacheRetried,
                    TimelineActors.System,
                    $"{prefix}: preparation found a cache failure, quarantined affected entries when present, and retried the integration gate once.",
                    details: new Dictionary<string, string>
                    {
                        ["gate"] = prefix,
                        ["sha"] = result.TestedSha ?? "unknown",
                        ["outcome"] = result.Verdict.ToString(),
                    });
            }
        }
    }
}

/// <summary>The tests of one full gate run and when it was recorded.</summary>
internal sealed record GateTestCountReceipt(DateTime AtUtc, GateTestCounts Tests);
