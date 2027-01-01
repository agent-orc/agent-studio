using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Runtime.InteropServices;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using AgentStudio.Tests.Architecture;
using Microsoft.Extensions.Logging.Abstractions;
using Contract = AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixture names and ReceivedAtUtc are stored metadata, never compared with the clock.

/// <summary>
/// AGT-3467: after Deploy 32 every card whose settlement journal a 58a576eab
/// backend wrote was refused with "no content verdict (requirement-fit); only
/// no aspects ran". The journal hashed the full serialization of the report
/// record, AGT-3430 added <c>outputTail</c> to every command, and the current
/// record serialized the old entry with <c>"outputTail":null</c>, so the
/// report hash no longer matched and the journal read as repair.
/// </summary>
public sealed class RemoteReviewSettlementJournalFormatTests : IDisposable
{
    /// <summary>Written by the 58a576eab backend for a report from a 58a576eab review host.</summary>
    private const string ReleaseFixture = "format-1-58a576eab-review_5a8a576e0b3d4c1fa9e2d7c6b5a40397.json";
    private const string ReleaseAttempt = "review_5a8a576e0b3d4c1fa9e2d7c6b5a40397";

    /// <summary>Recorded from a production card (AGT-3279) on 20 October 2026.</summary>
    private const string RecordedFixture = "recorded-2026-10-20-review_ac90d6599ee9427880fbce7283f4ddc8.json";
    private const string RecordedAttempt = "review_ac90d6599ee9427880fbce7283f4ddc8";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "settlement-format-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Current_record_no_longer_serializes_the_report_a_58a576eab_backend_hashed()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        var stored = JsonNode.Parse(File.ReadAllText(RemoteReviewSettlementJournal.PathFor(folder, ReleaseAttempt)))!;
        var report = stored["report"]!.Deserialize<Contract.ReviewReportRequest>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        // The cause: the typed record carries a member the writing release did not know.
        Assert.DoesNotContain("outputTail", stored["report"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("\"outputTail\":null", JsonSerializer.Serialize(report,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), StringComparison.Ordinal);
        Assert.Equal(RemoteReviewSettlementJournal.LegacyVersion, stored["version"]!.GetValue<int>());
    }

    [Fact]
    public void Format_1_entry_written_by_58a576eab_reads_ready_with_its_requirement_fit_pass()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);

        var read = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Null(read.Reason);
        var content = Assert.Single(read.Entry!.Report.Verdicts, verdict => verdict.Aspect == "requirement-fit");
        Assert.Equal("pass", content.Status);
        Assert.NotNull(read.Entry.Delivery);
    }

    [Fact]
    public void Recorded_production_format_1_entry_reads_ready()
    {
        var folder = Seed(RecordedFixture, RecordedAttempt);

        var read = RemoteReviewSettlementJournal.Read(folder, RecordedAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Contains(read.Entry!.Report.Verdicts, verdict => verdict.Aspect == "requirement-fit");
    }

    [Fact]
    public void Format_1_entry_with_a_changed_verdict_is_still_refused()
    {
        var folder = Seed(RecordedFixture, RecordedAttempt);
        Edit(folder, RecordedAttempt, stored =>
        {
            var verdict = stored["report"]!["verdicts"]!.AsArray()
                .First(item => (string?)item!["aspect"] == "requirement-fit")!;
            Assert.Equal("concerns", (string?)verdict["status"]);
            verdict["status"] = "pass";
        });

        var read = RemoteReviewSettlementJournal.Read(folder, RecordedAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Repair, read.Status);
        Assert.Equal("corrupt-review-settlement-journal:report-sha256-mismatch", read.Reason);
        Assert.Null(read.Entry);
    }

    [Fact]
    public void Format_1_entry_with_a_changed_delivery_is_still_refused()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        Edit(folder, ReleaseAttempt, stored => stored["delivery"]!["shouldIntegrate"] = false);

        var read = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Repair, read.Status);
        Assert.Equal("corrupt-review-settlement-journal:delivery-sha256-mismatch", read.Reason);
    }

    [Fact]
    public void Truncated_journal_is_unreadable()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        var path = RemoteReviewSettlementJournal.PathFor(folder, ReleaseAttempt);
        File.WriteAllText(path, File.ReadAllText(path)[..2000]);

        var read = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Repair, read.Status);
        Assert.Equal("unreadable-review-settlement-journal", read.Reason);
    }

    [Fact]
    public void Rewritten_format_1_entry_is_upgraded_and_stays_ready()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        var legacy = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!;
        Assert.Null(legacy.Report.WorkerResources);
        var measured = legacy.Report with { WorkerResources = new(0.75, 3145728, "process-tree") };
        Assert.NotEqual(RemoteReviewSettlementJournal.Hash(legacy.Report), RemoteReviewSettlementJournal.Hash(measured));
        Assert.Null(RemoteReviewSettlementJournal.SubmittedReportHash(legacy));
        Assert.Equal(RemoteReviewSettlementJournal.Hash(legacy.Report), RemoteReviewSettlementJournal.ReportHash(legacy));

        RemoteReviewSettlementJournal.Write(folder, legacy with { EvidenceFailures = 1 });
        var read = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Equal(RemoteReviewSettlementJournal.CurrentVersion, read.Entry!.Version);
        Assert.Equal(RemoteReviewSettlementJournal.Hash(legacy.Report),
            RemoteReviewSettlementJournal.ReportHash(read.Entry));
        Assert.Null(read.Entry.SubmittedReportSha256);
        Assert.Equal(1, read.Entry.EvidenceFailures);
    }

    [Fact]
    public void Current_hash_is_stable_when_a_release_adds_members_at_their_default()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        RemoteReviewSettlementJournal.Write(folder, RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!);
        Edit(folder, ReleaseAttempt, stored =>
        {
            stored["report"]!["futureSummary"] = null;
            stored["report"]!["futureFlag"] = false;
            stored["report"]!["commands"]![0]!["futureCount"] = 0;
            stored["delivery"]!["futureDetail"] = null;
        });

        Assert.Equal(RemoteReviewSettlementReadStatus.Ready,
            RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Status);
    }

    [Fact]
    public void Current_entry_with_a_set_member_is_refused()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        RemoteReviewSettlementJournal.Write(folder, RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!);
        Edit(folder, ReleaseAttempt, stored => stored["report"]!["artifactsReduced"] = true);

        var read = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt);

        Assert.Equal(RemoteReviewSettlementReadStatus.Repair, read.Status);
        Assert.Equal("corrupt-review-settlement-journal:report-sha256-mismatch", read.Reason);
    }

    [Fact]
    public void Format_2_entry_still_verifies_after_format_3_is_current()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        RemoteReviewSettlementJournal.Write(folder, RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!);
        var compact = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!;
        Edit(folder, ReleaseAttempt, stored =>
        {
            stored["version"] = RemoteReviewSettlementJournal.CanonicalVersion;
            stored["reportSha256"] = RemoteReviewSettlementJournal.Hash(compact.Report);
            stored.Remove("acceptedReportSha256");
        });

        Assert.Equal(RemoteReviewSettlementReadStatus.Ready,
            RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Status);
        Edit(folder, ReleaseAttempt, stored => stored["report"]!["outcome"] = "ProductFailure");
        Assert.Equal(RemoteReviewSettlementReadStatus.Repair,
            RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Status);
    }

    [Fact]
    public void Unknown_format_is_refused()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        Edit(folder, ReleaseAttempt, stored => stored["version"] = 4);

        Assert.Equal("corrupt-review-settlement-journal:unsupported-format-4",
            RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Reason);
    }

    [Fact]
    public void Format_3_entry_with_duplicate_paths_from_before_compaction_keeps_its_hash()
    {
        const string attemptId = "review_old_format_3";
        var folder = Seed("format-3-before-path-compaction.json", attemptId);
        var read = RemoteReviewSettlementJournal.Read(folder, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Equal(new[] { "a.cs" }, read.Entry!.Report.Workspace.ChangedPaths);
        Assert.Equal(new[] { "a.cs" }, read.Entry.Report.Workspace.DeliveryChangedPaths);
        var acceptedHash = RemoteReviewSettlementJournal.ReportHash(read.Entry);
        RemoteReviewSettlementJournal.Write(folder, read.Entry);
        var rewritten = RemoteReviewSettlementJournal.Read(folder, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, rewritten.Status);
        Assert.Equal(acceptedHash, RemoteReviewSettlementJournal.ReportHash(rewritten.Entry!));
    }

    [Theory]
    [InlineData(51, 3673)]
    [InlineData(160, 128)]
    [InlineData(160, 0)]
    public void Large_path_lists_keep_the_product_failure_and_full_count(int pathLength, int retainedCount)
    {
        var (folder, entry) = UnacceptedEntry();
        var paths = Enumerable.Range(0, 3673)
            .Select(index => $"src/{index:D4}/" + new string('x', pathLength - 9)).ToArray();
        if (retainedCount == 0) paths[0] = new string('x', RemoteReviewSettlementJournal.MaximumFileBytes);
        var command = entry.Report.Commands[0] with { ExitCode = 1 };
        var verdicts = new Contract.ReviewVerdictDto[] { new("build-tests", "block", "Product", "Tests failed.") };
        var report = entry.Report with
        {
            Outcome = "ProductFailure",
            FailureClassification = "Product",
            Commands = [command],
            Verdicts = verdicts,
            Environment = entry.Report.Environment with
            {
                Toolchain = new Dictionary<string, string> { ["inventory"] = new string('x', 80 * 1024) },
            },
            Workspace = entry.Report.Workspace with { ChangedPaths = paths, DeliveryChangedPaths = paths },
        };
        entry = entry with { Report = report, Delivery = null, ReportSha256 = RemoteReviewSettlementJournal.Hash(report) };

        RemoteReviewSettlementJournal.Write(folder, entry);

        var path = RemoteReviewSettlementJournal.PathFor(folder, entry.AttemptId);
        Assert.InRange(new FileInfo(path).Length, 1, RemoteReviewSettlementJournal.MaximumFileBytes);
        var stored = JsonNode.Parse(File.ReadAllText(path))!["report"]!["workspace"]!;
        Assert.Null(stored["changedPaths"]);
        Assert.True(stored["changedPathsSameAsDelivery"]!.GetValue<bool>());
        var read = RemoteReviewSettlementJournal.Read(folder, entry.AttemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        var accepted = read.Entry!;
        Assert.Equal(entry.ReportSha256, RemoteReviewSettlementJournal.ReportHash(accepted));
        Assert.Equal("ProductFailure", accepted.Report.Outcome);
        Assert.Equal(verdicts, accepted.Report.Verdicts);
        Assert.Equal(1, Assert.Single(accepted.Report.Commands).ExitCode);
        var workspace = accepted.Report.Workspace;
        Assert.Equal(retainedCount < paths.Length, workspace.PathsShortened);
        Assert.Equal(3673, workspace.ReviewedPathCount);
        Assert.Equal(paths.Take(workspace.ReviewedPaths!.Count), workspace.ReviewedPaths);
        Assert.Equal(workspace.ChangedPaths, workspace.DeliveryChangedPaths);
        Assert.Equal(retainedCount, workspace.ReviewedPaths.Count);

        RemoteReviewSettlementJournal.Write(folder, accepted);
        var replay = RemoteReviewSettlementJournal.Read(folder, entry.AttemptId).Entry!;
        Assert.Equal(3673, replay.Report.Workspace.ReviewedPathCount);
        Assert.Equal(entry.ReportSha256, RemoteReviewSettlementJournal.ReportHash(replay));
    }

    [Fact]
    public void Oversize_fallback_summary_keeps_original_failure_and_failed_command_names()
    {
        var (_, entry) = UnacceptedEntry();
        var failed = entry.Report.Commands[0] with { StepId = "unit-tests", FileName = "dotnet", ExitCode = 1 };
        var passed = failed with { StepId = "successful-build", ExitCode = 0 };
        var report = entry.Report with
        {
            Outcome = "ProductFailure", FailureClassification = "TestsFailed", Commands = [failed, passed],
        };
        var fallback = V1ReviewPlaneEndpoints.OversizeReviewReport(report, NullLogger.Instance, entry.AttemptId);
        Assert.Equal("ReviewReportOversize", fallback.FailureClassification);
        Assert.Contains("ProductFailure", fallback.Summary);
        Assert.Contains("TestsFailed", fallback.Summary);
        Assert.Contains("unit-tests (dotnet)", fallback.Summary);
        Assert.DoesNotContain("successful-build", fallback.Summary);
    }

    [Fact]
    public void Large_artifacts_leave_a_bounded_journal_with_failed_step_tails()
    {
        var (task, _, attemptId) = SettledReview();
        var original = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry!;
        var bytes = Encoding.UTF8.GetBytes(new string('x', 2 * 1024 * 1024));
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var command = new Contract.ReviewCommandEvidenceDto(
            "verify", "build-tests", "dotnet", ["test"], "expected", "head", "tree",
            new DateTime(2026, 11, 3, 11, 3, 0, DateTimeKind.Utc),
            new DateTime(2026, 11, 3, 11, 4, 0, DateTimeKind.Utc),
            1, null, digest, digest);
        var report = original.Report with
        {
            Commands = [command],
            Artifacts = [new Contract.ReviewArtifactEvidenceDto("stdout", "text/plain", digest,
                bytes.Length, Convert.ToBase64String(bytes))],
        };
        RemoteReviewSettlementJournal.Write(task.FolderPath, original with
        {
            Report = report,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            AcceptedReportSha256 = null,
        });

        var path = RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId);
        Assert.InRange(new FileInfo(path).Length, 1, RemoteReviewSettlementJournal.MaximumFileBytes);
        var read = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Null(Assert.Single(read.Entry!.Report.Artifacts).ContentBase64);
        var tail = Assert.Single(read.Entry.Report.Commands).OutputTail!;
        Assert.InRange(Encoding.UTF8.GetByteCount(tail.Stdout) + Encoding.UTF8.GetByteCount(tail.Stderr),
            1, RemoteReviewSettlementJournal.MaximumStepTailBytes);
        Assert.True(tail.StdoutTruncated);
        Assert.True(tail.StderrTruncated);
        Assert.Equal(RemoteReviewSettlementJournal.Hash(report),
            RemoteReviewSettlementJournal.ReportHash(read.Entry));
        File.AppendAllText(path, new string(' ', RemoteReviewSettlementJournal.MaximumFileBytes));
        Assert.Equal("corrupt-review-settlement-journal:journal-size-limit",
            RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Reason);
    }

    [Theory]
    [InlineData("reportSha256")]
    [InlineData("deliverySha256")]
    [InlineData("reviewBudgetSha256")]
    [InlineData("continuationSha256")]
    [InlineData("acceptedReportSha256")]
    public void Current_entry_refuses_tampered_hash_fields(string field)
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        RemoteReviewSettlementJournal.Write(folder, RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!);
        Edit(folder, ReleaseAttempt, stored => stored[field] = new string('f', 64));
        Assert.Equal(RemoteReviewSettlementReadStatus.Repair,
            RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Status);
    }

    [Fact]
    public void Large_test_report_keeps_its_blocking_verdict_and_failure_identities()
    {
        var (task, _, attemptId) = SettledReview();
        var original = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry!;
        string[] failures = ["board restores filters", "card shows the selected run", "deck renders evidence"];
        var arguments = new[] { "run", "test:ci", "--" }.Concat(Enumerable.Range(0, 1300)
            .Select(index => $"--include=src/app/features/review/spec-{index}.spec.ts")).ToArray();
        var diagnosis = new Contract.DeliveryFailureDiagnosisResult(
            Contract.DeliveryFailureDiagnosis.Product, 1, [new string('d', 54_000)]);
        var message = new string('m', 9_000);
        var evidence = new string('v', 55_000);
        var artifacts = new[] { StreamArtifact("stdout", 1_350_000), StreamArtifact("stderr", 525_000) };
        var commands = new[] { "candidate", "clean-repeat", "baseline", "baseline-repeat" }.Select(role =>
            new Contract.ReviewCommandEvidenceDto(
                "verify-12", "build-tests", "npm", arguments, "expected", "head", "tree",
                DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1),
                role.StartsWith("baseline", StringComparison.Ordinal) ? 0 : 1,
                null, artifacts[0].Sha256, artifacts[1].Sha256, NewFailures: failures,
                WorkspaceRole: role, Diagnosis: diagnosis, BaselineExitCode: 0,
                FailureMessages: failures.ToDictionary(test => test, _ => message))).ToArray();
        var report = original.Report with
        {
            Outcome = "ProductFailure",
            Commands = commands,
            Artifacts = artifacts,
            Verdicts = [new("build-tests", "block", "ProductFailure", evidence, Diagnosis: diagnosis)],
        };
        var hash = RemoteReviewSettlementJournal.Hash(report);

        RemoteReviewSettlementJournal.Write(task.FolderPath, original with
        {
            Report = report,
            ReportSha256 = hash,
            AcceptedReportSha256 = null,
        });

        var path = RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId);
        Assert.InRange(new FileInfo(path).Length, 1, RemoteReviewSettlementJournal.MaximumFileBytes);
        var read = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        var stored = read.Entry!.Report;
        Assert.Equal(hash, RemoteReviewSettlementJournal.ReportHash(read.Entry));
        Assert.Equal("ProductFailure", stored.Outcome);
        var verdict = Assert.Single(stored.Verdicts);
        Assert.Equal("block", verdict.Status);
        Assert.Equal("ProductFailure", verdict.Classification);
        Assert.Contains("55000", verdict.Summary);
        Assert.True(verdict.Summary.Length < evidence.Length);
        Assert.Contains("54000", verdict.Diagnosis!.Evidence[^1]);
        Assert.Equal(artifacts.Select(item => item.Sha256), stored.Artifacts.Select(item => item.Sha256));
        Assert.All(stored.Artifacts, item => Assert.Null(item.ContentBase64));
        Assert.Equal(commands.Length, stored.Commands.Count);
        foreach (var (before, after) in commands.Zip(stored.Commands))
        {
            Assert.Equal(before.ExitCode, after.ExitCode);
            Assert.Equal(before.BaselineExitCode, after.BaselineExitCode);
            Assert.Equal(before.StdoutSha256, after.StdoutSha256);
            Assert.Equal(failures, after.NewFailures);
            Assert.Equal(failures, after.FailureMessages!.Keys);
            Assert.All(after.FailureMessages.Values, value =>
            {
                Assert.Contains("9000", value);
                Assert.True(value.Length < message.Length);
            });
            Assert.Equal(diagnosis.Classification, after.Diagnosis!.Classification);
            Assert.Contains("54000", after.Diagnosis.Evidence[^1]);
            Assert.Equal("run", after.Arguments[0]);
            Assert.Contains(string.Join(' ', arguments).Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                after.Arguments[^1]);
            Assert.True(after.Arguments.Count < before.Arguments.Count);
        }

        static Contract.ReviewArtifactEvidenceDto StreamArtifact(string name, int size)
        {
            var bytes = Encoding.UTF8.GetBytes(new string(name[3], size));
            return new(name, "text/plain", Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(bytes)), size, Convert.ToBase64String(bytes));
        }
    }

    [Fact]
    public void Large_nested_command_tails_leave_a_bounded_journal_with_proof_and_truncation_flags()
    {
        var (task, _, attemptId) = SettledReview();
        var original = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry!;
        var sha = original.Report.Workspace.ActualHead;
        var command = new Contract.ReviewCommandEvidenceDto(
            "verify", "build-tests", "dotnet", ["test"], sha, sha, "tree",
            DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1), 1, null, "stdout", "stderr");
        var nested = command with
        {
            ExitCode = 1,
            OutputTail = new(string.Concat(Enumerable.Repeat("🧪", 150_000)) + "last line", "", false, false),
        };
        var verdict = Assert.Single(original.Report.Verdicts) with
        {
            NonBlockingReview = new("review-model", "concerns", "SecondaryReview", "Secondary review.",
                null, null, nested),
        };
        var report = original.Report with
        {
            Commands = [command with { AssertionEvidence = [new("Example.Test", "filter", "fingerprint",
                "repeat-fingerprint", nested, null, null)] }],
            Verdicts = [verdict],
        };
        var hash = RemoteReviewSettlementJournal.Hash(report);

        RemoteReviewSettlementJournal.Write(task.FolderPath, original with
        {
            Report = report,
            ReportSha256 = hash,
            AcceptedReportSha256 = null,
        });

        var path = RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId);
        Assert.InRange(new FileInfo(path).Length, 1, RemoteReviewSettlementJournal.MaximumFileBytes);
        var read = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, read.Status);
        Assert.Equal(hash, RemoteReviewSettlementJournal.ReportHash(read.Entry!));
        var stored = read.Entry!.Report;
        var assertion = Assert.Single(Assert.Single(stored.Commands).AssertionEvidence);
        Assert.Equal("Example.Test", assertion.Test);
        Assert.Equal("repeat-fingerprint", assertion.RepeatFingerprint);
        Assert.Equal(report.Outcome, stored.Outcome);
        foreach (var bounded in new[] { assertion.Repeat!, Assert.Single(stored.Verdicts).NonBlockingReview!.Command! })
        {
            Assert.Equal(nested.ExitCode, bounded.ExitCode);
            Assert.Equal(nested.StdoutSha256, bounded.StdoutSha256);
            var tail = Assert.IsType<Contract.ReviewCommandOutputTailDto>(bounded.OutputTail);
            Assert.True(tail.StdoutTruncated);
            Assert.EndsWith("last line", tail.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("�", tail.Stdout, StringComparison.Ordinal);
            Assert.InRange(Encoding.UTF8.GetByteCount(tail.Stdout), 1,
                RemoteReviewSettlementJournal.MaximumStepTailBytes / 2);
        }
    }

    [Fact]
    public void Unbounded_metadata_is_refused_without_replacing_a_valid_journal()
    {
        var (task, _, attemptId) = SettledReview();
        var path = RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId);
        var before = File.ReadAllText(path);
        var entry = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry!;
        var report = entry.Report with { Summary = new string('a', RemoteReviewSettlementJournal.MaximumFileBytes) };

        Assert.Throws<RemoteReviewSettlementSizeException>(() => RemoteReviewSettlementJournal.Write(task.FolderPath,
            entry with { Report = report, AcceptedReportSha256 = RemoteReviewSettlementJournal.Hash(report) }));
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void Completion_names_a_settlement_that_needs_repair()
    {
        var (task, authority, attemptId) = SettledReview();
        var path = RemoteReviewSettlementJournal.PathFor(task.FolderPath, attemptId);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "\"status\": \"pass\"", "\"status\": \"block\"", StringComparison.Ordinal));

        var facts = CompletionContentEvidence.Read(task, authority);
        var decision = CompletionContentPolicy.Decide(facts);

        Assert.Null(facts.ContentStatus);
        Assert.Equal(CompletionSettlementProblem.JournalRepair, facts.Settlement!.Kind);
        Assert.Equal(attemptId, facts.Settlement.ReviewAttemptId);
        Assert.False(decision.Accepted);
        Assert.Contains($"the settlement of review {attemptId} needs repair "
            + "(corrupt-review-settlement-journal:report-sha256-mismatch)", decision.Message);
        Assert.DoesNotContain("only no aspects ran", decision.Message);
    }

    [Fact]
    public void Completion_names_a_missing_settlement()
    {
        var (task, authority, attemptId) = SettledReview();
        RemoteReviewSettlementJournal.Release(task.FolderPath, attemptId);

        var facts = CompletionContentEvidence.Read(task, authority);

        Assert.Equal(CompletionSettlementProblem.JournalMissing, facts.Settlement!.Kind);
        Assert.Contains($"the settlement of review {attemptId} is missing",
            CompletionContentPolicy.Decide(facts).Message);
    }

    [Fact]
    public void Completion_reads_the_content_verdict_of_a_ready_settlement()
    {
        var (task, authority, _) = SettledReview();

        var facts = CompletionContentEvidence.Read(task, authority);

        Assert.Equal("pass", facts.ContentStatus);
        Assert.Null(facts.Settlement);
    }

    [Fact]
    public void Repair_diagnostic_is_written_once_per_card_and_review()
    {
        var folder = Path.Combine(_root, "diagnostic");
        Directory.CreateDirectory(folder);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);

        Assert.True(RemoteReviewSettlementDiagnostics.RecordRepairOnce(timeline, folder, ReleaseAttempt,
            "corrupt-review-settlement-journal:report-sha256-mismatch"));
        Assert.False(RemoteReviewSettlementDiagnostics.RecordRepairOnce(timeline, folder, ReleaseAttempt,
            "corrupt-review-settlement-journal:report-sha256-mismatch"));
        Assert.True(RemoteReviewSettlementDiagnostics.RecordRepairOnce(timeline, folder, RecordedAttempt, null));

        var entries = timeline.ReadAll(folder)
            .Where(entry => entry.Kind == TimelineEventKinds.ReviewSettlementRepairRequired).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("corrupt-review-settlement-journal:report-sha256-mismatch", entries[0].Details!["reason"]);
        Assert.Equal(ReleaseAttempt, entries[0].Details!["reviewAttemptId"]);
    }

    [Fact]
    public void Original_review_range_belongs_to_the_current_subject_and_source_run()
    {
        var reviewedBase = new string('b', 40);
        var tip = new string('c', 40);
        var (task, authority, attemptId) = SettledReview(reviewedBase, tip);
        var projection = authority.GetTaskProjection(task.TaskKey);
        var original = projection.CurrentReviewAttempt!;
        var run = projection.CurrentRunAttempt!;
        var handoff = run.ResultEnvelope!;
        var subject = new Contract.ReviewSubjectDto(original.Subject.SubjectId, task.Id, run.AttemptId,
            run.RepositoryId, null, handoff.ResultSha, handoff.ImmutableRemoteRef, null, null, null,
            original.Subject.ReviewPolicyHash, new([], [], IntegrationRef: "main"), original.CreatedAt);
        Assert.Equal(new Contract.ReviewDeliveryRange(reviewedBase, attemptId, tip),
            V1ReviewPlaneEndpoints.ReviewedDeliveryRange(subject, task, projection));

        var otherTarget = subject with { Plan = subject.Plan with { IntegrationRef = "other" } };
        Assert.Equal(new Contract.ReviewDeliveryRange(handoff.BaseSha),
            V1ReviewPlaneEndpoints.ReviewedDeliveryRange(otherTarget, task, projection));
        Assert.Null(V1ReviewPlaneEndpoints.ReviewedDeliveryRange(
            subject with { SubjectId = "superseded" }, task, projection));
        Assert.True(authority.AcquireRun(task.TaskKey, run.RepositoryId, null, "coder", "host", 60, "next").Accepted);
        Assert.Null(V1ReviewPlaneEndpoints.ReviewedDeliveryRange(subject, task, authority.GetTaskProjection(task.TaskKey)));
    }

    private (TaskInfo Task, AttemptAuthorityService Authority, string AttemptId) SettledReview(
        string? reviewedBase = null, string? tip = null)
    {
        const string taskKey = "AGT-3467-FIXTURE";
        const string sha = "0123456789abcdef0123456789abcdef01234567";
        var folder = Path.Combine(_root, "card");
        Directory.CreateDirectory(folder);
        var brief = BriefVersionStore.ReadOrCreate(folder);
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var run = authority.AcquireRun(taskKey, "PROJ-FIXTURE", null, "fixture-runner", "fixture-host", 60,
            "claim-run", briefVersion: brief).RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-run"),
            Outcome = "done",
            ResultSha = sha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope("PROJ-FIXTURE", run.AttemptId,
                "fedcba9876543210fedcba9876543210fedcba98", sha, "refs/heads/agt-3467-fixture", null,
                new string('a', 64)),
        }).Accepted);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-FIXTURE", sha, run.AttemptId, brief, AttemptAuthorityService.Hash("policy"), [],
            "create-review", ResultRef: "refs/heads/agt-3467-fixture"));
        Assert.True(created.Accepted, created.Message);
        var review = authority.ClaimReview(created.AttemptId, "fixture-reviewer", "fixture-host", 60,
            "claim-review").ReviewAttempt!;
        var report = new Contract.ReviewReportRequest(
            "fixture-reviewer", "fixture-instance", review.Lease!.LeaseId, review.LastFence,
            "settle-review", "Pass", null, "Content fits the brief.",
            new Contract.ReviewWorkspaceProofDto("PROJ-FIXTURE", sha, sha, "fixture-tree", false, false,
                "fixture-workspace", "fixture-namespace", "main", reviewedBase, tip),
            new Contract.ReviewEnvironmentDto("fixture-host", "fixture-reviewer", "fixture-instance",
                "fixture-os", "fixture-arch", "fixture-runtime",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], [new Contract.ReviewVerdictDto("requirement-fit", "pass", "Product",
                "The fixture delivery answers its brief.")],
            AuthorityEpoch: review.AuthorityEpoch, BriefSha256: brief);
        RemoteReviewSettlementJournal.Write(folder, new RemoteReviewSettlementEntry
        {
            AttemptId = review.AttemptId,
            TaskKey = taskKey,
            IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Report = report,
            ReceivedAtUtc = new DateTime(2026, 11, 3, 11, 4, 0, DateTimeKind.Utc),
        });
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence, review.AuthorityEpoch,
                report.IdempotencyKey), sha, ReviewTerminalOutcome.Pass));
        Assert.True(settled.Accepted, settled.Message);
        return (new TaskInfo { Id = taskKey, TaskKey = taskKey, Key = taskKey, FolderPath = folder },
            authority, review.AttemptId);
    }

    [Fact]
    public void Settled_review_is_evidence_pending_until_its_grade_report_is_written()
    {
        // AGT-3845: the settlement moves the card into Human Review before the
        // evidence projection writes the grade report. The card says so, and
        // clients read it again instead of keeping a detail without the grade.
        var folder = Seed(RecordedFixture, RecordedAttempt);
        var entry = RemoteReviewSettlementJournal.Read(folder, RecordedAttempt).Entry!;
        RemoteReviewSettlementJournal.Write(folder, entry with { EvidenceComplete = false, RepairReason = null });

        Assert.True(TaskDetailResources.ReviewEvidencePending(folder, RecordedAttempt));
        Assert.False(TaskDetailResources.ReviewEvidencePending(folder, null));
        Assert.False(TaskDetailResources.ReviewEvidencePending(folder, "review_other"));

        File.WriteAllText(Path.Combine(folder, RemoteReviewReportEvidence.EvidenceFileName(RecordedAttempt)), "report");
        Assert.False(TaskDetailResources.ReviewEvidencePending(folder, RecordedAttempt));

        File.Delete(Path.Combine(folder, RemoteReviewReportEvidence.EvidenceFileName(RecordedAttempt)));
        RemoteReviewSettlementJournal.Write(folder, entry with { EvidenceComplete = true });
        Assert.False(TaskDetailResources.ReviewEvidencePending(folder, RecordedAttempt));
    }

    [Fact]
    public void PrepareAndSettle_WriterFailure_NeverCallsAuthority()
    {
        var (folder, entry) = UnacceptedEntry();
        var settled = false;
        var writer = new SettlementWriter((_, _) => throw new IOException("injected writer failure"));

        Assert.Throws<IOException>(() => RemoteReviewSettlementJournal.PrepareAndSettle(folder, entry,
            () => null, () => { settled = true; return new(AttemptWriteStatus.Accepted, entry.AttemptId); }, writer));

        Assert.False(settled);
        Assert.Equal(RemoteReviewSettlementReadStatus.Missing,
            RemoteReviewSettlementJournal.Read(folder, entry.AttemptId).Status);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("fsync")]
    public void PrepareAndSettle_DirectoryFailure_RequiresDurabilityAgainOnReplay(string operation)
    {
        if (OperatingSystem.IsWindows()) return;
        var (folder, entry) = UnacceptedEntry();
        var settled = false;
        AttemptWriteResult Settle()
        {
            settled = true;
            return new(AttemptWriteStatus.Accepted, entry.AttemptId);
        }
        var flushAttempts = 0;
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(
            _ => { flushAttempts++; return operation == "open" ? NativeFailure(13) : 42; },
            _ => NativeFailure(5), _ => { }))
        {
            Assert.Throws<DirectoryDurabilityException>(() => RemoteReviewSettlementJournal.PrepareAndSettle(
                folder, entry, () => null, Settle));
            Assert.False(settled);
            // Visibility is insufficient: the same process and a restarted one
            // can read the renamed journal after the failed durability operation.
            Assert.Equal(RemoteReviewSettlementReadStatus.Ready,
                RemoteReviewSettlementJournal.Read(folder, entry.AttemptId).Status);
            Assert.Throws<DirectoryDurabilityException>(() => RemoteReviewSettlementJournal.PrepareAndSettle(
                folder, entry, () => null, Settle));
            Assert.False(settled);
            Assert.Equal(2, flushAttempts);
        }

        var events = new List<string>();
        var writer = new SettlementWriter((path, content) =>
        {
            new AtomicJsonFileWriter().Write(path, content);
            events.Add("durable-journal");
        });
        Assert.True(RemoteReviewSettlementJournal.PrepareAndSettle(folder, entry, () => null, () =>
        {
            events.Add("authority-commit");
            Assert.Equal(entry.ReportSha256,
                RemoteReviewSettlementJournal.ReportHash(RemoteReviewSettlementJournal.Read(folder, entry.AttemptId).Entry!));
            return Settle();
        }, writer).Accepted);
        Assert.Equal(["durable-journal", "authority-commit"], events);
    }

    [Theory]
    [InlineData("before-authority")]
    [InlineData("after-authority")]
    [InlineData("after-evidence")]
    [InlineData("IntegrationPending")]
    [InlineData("IntegrationSettled")]
    [InlineData("LaneSettled")]
    public void PrepareAndSettle_ReplaysEveryHandoffInterruptionWithoutChangingWireFormat(string point)
    {
        var (folder, entry) = UnacceptedEntry();
        string? accepted = null;
        Assert.Throws<IOException>(() => RemoteReviewSettlementJournal.PrepareAndSettle(folder, entry,
            () => accepted, () =>
            {
                if (point == "before-authority") throw new IOException("authority not committed");
                accepted = entry.IdempotencyKey;
                if (point == "after-evidence")
                {
                    var stored = RemoteReviewSettlementJournal.Read(folder, entry.AttemptId).Entry!;
                    RemoteReviewSettlementJournal.Write(folder, stored with { EvidenceComplete = true });
                }
                if (Enum.TryParse<RemoteDeliverySettlementStage>(point, out var stage))
                {
                    RemoteDeliverySettlementStore.Write(folder, entry.Delivery! with { Stage = stage });
                }
                throw new IOException("handoff interrupted");
            }));
        var path = RemoteReviewSettlementJournal.PathFor(folder, entry.AttemptId);
        var before = File.ReadAllBytes(path);
        var writes = 0;
        var writer = new SettlementWriter((target, content) =>
        {
            writes++;
            new AtomicJsonFileWriter().Write(target, content);
        });
        var replay = RemoteReviewSettlementJournal.PrepareAndSettle(folder, entry, () => accepted, () =>
        {
            var duplicate = accepted is not null;
            accepted = entry.IdempotencyKey;
            return new(duplicate ? AttemptWriteStatus.Duplicate : AttemptWriteStatus.Accepted, entry.AttemptId);
        }, writer);

        Assert.Equal(point == "before-authority" ? AttemptWriteStatus.Accepted : AttemptWriteStatus.Duplicate, replay.Status);
        Assert.Equal(point == "before-authority" ? 1 : 0, writes);
        Assert.Equal(before, File.ReadAllBytes(path));
        var ready = RemoteReviewSettlementJournal.Read(folder, entry.AttemptId);
        Assert.Equal(RemoteReviewSettlementReadStatus.Ready, ready.Status);
        Assert.Equal(RemoteReviewSettlementJournal.CurrentVersion, ready.Entry!.Version);
        Assert.Equal(point == "after-evidence", ready.Entry.EvidenceComplete);
        // Rewriting a current entry retains all wire members and their digests.
        RemoteReviewSettlementJournal.Write(folder, ready.Entry);
        Assert.Equal(before, File.ReadAllBytes(path));
        if (Enum.TryParse<RemoteDeliverySettlementStage>(point, out var expectedStage))
            Assert.Equal(expectedStage, RemoteDeliverySettlementStore.Read(folder)!.Stage);
    }

    [Theory]
    [InlineData("subject", "open")]
    [InlineData("subject", "fsync")]
    [InlineData("review", "open")]
    [InlineData("review", "fsync")]
    [InlineData("delivery", "open")]
    [InlineData("delivery", "fsync")]
    [InlineData("integration", "open")]
    [InlineData("integration", "fsync")]
    public void HandoffSidecars_RequireDirectoryDurabilityAndPreserveWireFormat(string kind, string operation)
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(_root, kind);
        Directory.CreateDirectory(TaskPaths.LogsDir(folder));
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        string path;
        string expected;
        Action write;
        switch (kind)
        {
            case "subject":
                var subject = new ReviewSubjectRecord
                {
                    TaskKey = "AGT-1", RunAttemptId = "run-1", AttemptChainId = "chain-1", ResultSha = new string('a', 40),
                };
                path = ReviewSubjectStore.PathFor(folder);
                expected = JsonSerializer.Serialize(subject, json);
                write = () => ReviewSubjectStore.Write(folder, subject);
                break;
            case "review":
                var review = new ReviewVerificationRecord { TaskKey = "AGT-1", AttemptId = "review-1" };
                path = ReviewVerificationStore.PathFor(folder);
                expected = JsonSerializer.Serialize(review, json);
                write = () => ReviewVerificationStore.Write(folder, review);
                break;
            case "delivery":
                var delivery = new RemoteDeliverySettlementRecord { TaskKey = "AGT-1", ReviewAttemptId = "review-1" };
                path = RemoteDeliverySettlementStore.PathFor(folder);
                expected = JsonSerializer.Serialize(delivery, json);
                write = () => RemoteDeliverySettlementStore.Write(folder, delivery);
                break;
            default:
                var integration = new IntegrationVerificationRecord { State = IntegrationVerificationStates.Verified };
                path = IntegrationVerificationStore.PathFor(folder);
                expected = JsonSerializer.Serialize(integration, json);
                write = () => IntegrationVerificationStore.Write(folder, integration);
                break;
        }
        var generation = IntegrationVerificationStore.ChangesSince(long.MaxValue).Generation;
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(
            _ => operation == "open" ? NativeFailure(13) : 42, _ => NativeFailure(5), _ => { }))
        {
            Assert.Throws<DirectoryDurabilityException>(write);
            if (kind == "delivery")
                Assert.Throws<DirectoryDurabilityException>(() => RemoteDeliverySettlementStore.Advance(
                    folder, RemoteDeliverySettlementStage.IntegrationPending));
        }
        Assert.Equal(expected, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        Assert.DoesNotContain(IntegrationVerificationStore.ChangesSince(generation).Changes,
            item => item.Folder == folder);
        write();
        Assert.Equal(expected, File.ReadAllText(path));
    }

    /// <summary>AGT-5503: the replay identity is the report as received.</summary>
    [Fact]
    public void Replay_compares_the_received_report_and_falls_back_for_entries_without_its_hash()
    {
        var (folder, entry) = UnacceptedEntry();
        string received = new('1', 64), normalized = new('2', 64), other = new('3', 64);
        RemoteReviewSettlementJournal.Write(folder, entry with
        {
            ReceivedReportSha256 = received,
            SubmittedReportSha256 = normalized,
        });
        var current = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!;

        Assert.True(RemoteReviewSettlementJournal.MatchesSubmission(current, received, other));
        Assert.False(RemoteReviewSettlementJournal.MatchesSubmission(current, other, normalized));
        // Written before the field existed: the stored normalized hash decides.
        var older = current with { ReceivedReportSha256 = null };
        Assert.True(RemoteReviewSettlementJournal.MatchesSubmission(older, other, normalized));
        Assert.False(RemoteReviewSettlementJournal.MatchesSubmission(older, received, other));
        Assert.Null(RemoteReviewSettlementJournal.MatchesSubmission(
            older with { SubmittedReportSha256 = null }, received, normalized));

        Edit(folder, ReleaseAttempt, stored => stored["receivedReportSha256"] = "short");
        Assert.Equal("corrupt-review-settlement-journal:received-report-sha256-malformed",
            RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Reason);
    }

    [Fact]
    public void Racing_replay_with_another_received_report_is_a_conflict()
    {
        var (folder, entry) = UnacceptedEntry();
        entry = entry with { ReceivedReportSha256 = new string('1', 64) };
        RemoteReviewSettlementJournal.Write(folder, entry);
        var settled = 0;
        AttemptWriteResult Replay(string? receivedHash) => RemoteReviewSettlementJournal.PrepareAndSettle(
            folder, entry with { ReceivedReportSha256 = receivedHash }, () => entry.IdempotencyKey, () =>
            {
                settled++;
                return new AttemptWriteResult(AttemptWriteStatus.Duplicate, ReleaseAttempt);
            });

        Assert.True(RemoteReviewSettlementJournal.IsIdempotencyConflict(Replay(new string('2', 64))));
        Assert.Equal(0, settled);
        Assert.Equal(AttemptWriteStatus.Duplicate, Replay(entry.ReceivedReportSha256).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, Replay(null).Status);
        Assert.Equal(2, settled);
    }

    private (string Folder, RemoteReviewSettlementEntry Entry) UnacceptedEntry()
    {
        var folder = Seed(ReleaseFixture, ReleaseAttempt);
        var entry = RemoteReviewSettlementJournal.Read(folder, ReleaseAttempt).Entry!;
        RemoteReviewSettlementJournal.Release(folder, ReleaseAttempt);
        return (folder, entry with
        {
            Version = RemoteReviewSettlementJournal.CurrentVersion,
            AcceptedReportSha256 = null,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(entry.Report),
            EvidenceComplete = false,
        });
    }

    private static int NativeFailure(int errno)
    {
        Marshal.SetLastPInvokeError(errno);
        return -1;
    }

    private sealed class SettlementWriter(Action<string, string> write) : IAtomicJsonFileWriter
    {
        public void Write(string path, string content) => write(path, content);
    }

    private string Seed(string fixture, string attemptId)
    {
        var folder = Path.Combine(_root, attemptId);
        var path = RemoteReviewSettlementJournal.PathFor(folder, attemptId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(CSharpSourceScanner.RepoRoot(), "backend.Tests", "Fixtures", "review-settlement", fixture), path);
        return folder;
    }

    private static void Edit(string folder, string attemptId, Action<JsonObject> edit)
    {
        var path = RemoteReviewSettlementJournal.PathFor(folder, attemptId);
        var stored = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(stored);
        File.WriteAllText(path, stored.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
