using System.Globalization;
using System.Text.Json;
using AgentStudio.Gates;
using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5584: a regression incident stores why the tests of the causing card did not find the fault.</summary>
public sealed partial class PostMergeIncidentServiceTests
{
    private const string SuiteCommand = "dotnet test backend.Tests/Demo.csproj --filter \"Category!=MachineBound\"";
    private const string BoundaryTest = "Demo.Tests.BoundaryTests.Folders_hold";
    private const string GuardTest = "Demo.Tests.RegistrationTests.Snapshot_matches";
    private const string PlainTest = "Demo.Tests.BoardTests.Counts_lanes";

    [Theory]
    [InlineData(BoundaryTest, "backend.Tests/Architecture/BoundaryTests.cs", "Other", PostMergeMissedFaultReasons.NotSelectedRuleTest)]
    [InlineData(GuardTest, null, "Other", PostMergeMissedFaultReasons.NotSelectedRuleTest)]
    [InlineData(PlainTest, null, "Other", PostMergeMissedFaultReasons.NotSelected)]
    [InlineData(PlainTest + "(lanes: 3)", null, "BoardTests", PostMergeMissedFaultReasons.SelectedAndGreen)]
    public void A_regression_stores_one_reason_from_the_audit_of_the_last_local_review(string test, string? file,
        string selected, string reason)
    {
        var missed = MissedFaults();
        missed.WriteGate(1, "gate-old", Now.AddHours(-8), Audit("Unrelated"));
        missed.WriteGate(2, "gate-last", Now.AddHours(-5), Audit(selected));
        // A review after the red run belongs to the repair, not to the fault.
        missed.WriteGate(3, "gate-later", Now.AddHours(1), Audit("BoardTests"));

        Record(missed.Store, missed.Service, missed.Project, missed.Regression(test, file));

        var incident = Assert.Single(missed.Store.Read(missed.Project.Id).Incidents!);
        Assert.Equal(new PostMergeMissedFault(reason, test, missed.CardKey, "gate-last", null, "red", missed.Merge, Now),
            incident.MissedFault);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void The_commits_give_the_hours_to_the_red_run_and_the_traits_of_the_test()
    {
        string Commit(string repository, string message, DateTimeOffset at)
        {
            CheckoutFileFixture.Git(repository, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-q",
                "--allow-empty", "-m", message, "--date", at.ToString("O", CultureInfo.InvariantCulture));
            return CheckoutFileFixture.Git(repository, "rev-parse", "HEAD").Trim();
        }
        var missed = MissedFaults(repository =>
        {
            CheckoutFileFixture.Git(repository, "init", "-q");
            CheckoutFileFixture.Git(repository, "add", "backend.Tests");
            return (Commit(repository, "Integrate the card", Now.AddHours(-3.5)), Commit(repository, "A later merge", Now.AddHours(-1)));
        }, (scanner, configuration) => new GitService(NullLogger<GitService>.Instance, scanner, configuration));
        missed.WriteGate(1, "gate", Now.AddHours(-5), Audit("Other"));
        // Only the commit still holds the source with the trait.
        Directory.Delete(Path.Combine(missed.Project.StorageLocation, "backend.Tests"), recursive: true);

        Record(missed.Store, missed.Service, missed.Project, missed.Regression(GuardTest));

        var fault = Assert.Single(missed.Store.Read(missed.Project.Id).Incidents!).MissedFault!;
        Assert.Equal((PostMergeMissedFaultReasons.NotSelectedRuleTest, 3.5), (fault.Reason, fault.HoursToRed));
    }

    [Theory]
    [InlineData("BoardTests", ReviewTerminalOutcome.Pass, PostMergeMissedFaultReasons.SelectedAndGreen)]
    [InlineData("Other", ReviewTerminalOutcome.Pass, PostMergeMissedFaultReasons.NotSelected)]
    [InlineData("BoardTests", ReviewTerminalOutcome.ProductFailure, PostMergeMissedFaultReasons.Unknown)]
    public void The_sealed_plan_of_a_remote_review_is_its_selection_audit(string selected, ReviewTerminalOutcome outcome, string reason)
    {
        var missed = MissedFaults();
        var review = missed.Review(outcome, new ReviewPlanDto([new("verify-1", "build-tests", "sh",
            ["-lc", Filtered(selected)])], ["build-tests"]));

        Record(missed.Store, missed.Service, missed.Project, missed.Regression(PlainTest));

        var fault = Assert.Single(missed.Store.Read(missed.Project.Id).Incidents!).MissedFault!;
        Assert.Equal((reason, review), (fault.Reason, fault.ReviewId));
    }

    [Theory]
    [InlineData("no card")]
    [InlineData("no audit")]
    [InlineData("no attribution")]
    public void Without_card_audit_or_attribution_the_reason_is_unknown(string missing)
    {
        var missed = MissedFaults();
        missed.WriteGate(1, "gate", Now.AddHours(-5), missing == "no audit" ? null : Audit("Other"));
        var red = missed.Regression(PlainTest);
        if (missing == "no card") red = red with { Failure = red.Failure! with { AttributedTaskId = "DEMO-999" } };
        if (missing == "no attribution") red = red with { Failure = red.Failure! with { AttributedMerge = null, AttributedTaskId = null } };

        Record(missed.Store, missed.Service, missed.Project, red);

        var fault = Assert.Single(missed.Store.Read(missed.Project.Id).Incidents!).MissedFault!;
        Assert.Equal(PostMergeMissedFaultReasons.Unknown, fault.Reason);
        Assert.Equal(missing == "no audit" ? "gate" : null, fault.ReviewId);
    }

    [Theory]
    [InlineData("flaky")]
    [InlineData("environment")]
    [InlineData("lifted")]
    public void An_environment_fault_and_a_flaky_test_get_no_reason(string kind)
    {
        var missed = MissedFaults();
        missed.WriteGate(1, "gate", Now.AddHours(-5), Audit("Other"));
        var red = missed.Regression(PlainTest);
        var verdict = red.TestVerdicts!.Single();
        if (kind == "flaky")
            red = red with { TestVerdicts = [verdict with { Attempts = [new("initial", "fail", null, red.TipSha), new("repeat", "pass", 10, red.TipSha)] }] };
        if (kind == "environment") red = red with { HostEnvelopeUnavailable = true };
        // Only a base test stops develop, and only a stop can be lifted.
        if (kind == "lifted") red = red with { TestVerdicts = [verdict with { SuiteCategory = "base" }] };
        Record(missed.Store, missed.Service, missed.Project, red);
        if (kind == "lifted")
        {
            var figures = new AgentStudio.Improvements.ImprovementMissedFaultService(missed.Store, missed.Clock);
            Assert.Equal(1, figures.Read(missed.Project.Id).Total);
            Assert.NotNull(missed.Service.LiftEnvironmentStop(missed.Project, null, "owner", "host without memory").Lift);
            Assert.Equal(0, figures.Read(missed.Project.Id).Total);
            missed.Store.UpdateIncidents(missed.Project.Id, items => items.Select(item => item with { MissedFault = null }).ToArray());
        }

        missed.Service.RecordMissedFaults(missed.Project);

        Assert.All(missed.Store.Read(missed.Project.Id).Incidents ?? [], incident => Assert.Null(incident.MissedFault));
        Assert.Equal(kind switch { "flaky" => ["Flaky"], "lifted" => ["Regression"], _ => ["Environment"] },
            Quarantines(missed.Store).Read(missed.Project.Id).IncidentLog.Select(row => row.Class)
                .Where(name => name is "Flaky" or "Regression" || kind == "environment").Distinct());
    }

    [Fact]
    public void A_changed_attribution_computes_a_new_reason_and_keeps_the_old_one_in_the_audit_log()
    {
        var missed = MissedFaults();
        missed.WriteGate(1, "gate", Now.AddHours(-5), Audit("Other"));
        var red = missed.Regression(PlainTest);
        Record(missed.Store, missed.Service, missed.Project, red);
        Assert.Equal(PostMergeMissedFaultReasons.NotSelected, Fault().Reason);

        missed.Clock.Advance(TimeSpan.FromHours(1));
        Record(missed.Store, missed.Service, missed.Project, missed.Regression(PlainTest, merge: red.TipSha, card: null) with
            { Id = "red-2", StartedAtUtc = missed.Clock.GetUtcNow(), FinishedAtUtc = missed.Clock.GetUtcNow() });

        Assert.Equal((PostMergeMissedFaultReasons.Unknown, red.TipSha, null, "red"),
            (Fault().Reason, Fault().AttributedMerge, Fault().CardKey, Fault().RunId));
        var audit = Assert.Single(Quarantines(missed.Store).Read(missed.Project.Id).IncidentLog, row => row.Class == "MissedFault");
        Assert.Equal((PlainTest, "red", missed.Clock.GetUtcNow()), (audit.Test, audit.RunId, audit.AtUtc));
        Assert.Contains($"Old reason: not-selected (card {missed.CardKey}, merge {missed.Merge}, review gate). New reason: unknown.", audit.Reason);

        missed.Service.RecordMissedFaults(missed.Project);
        Assert.Single(Quarantines(missed.Store).Read(missed.Project.Id).IncidentLog, row => row.Class == "MissedFault");

        PostMergeMissedFault Fault() => Assert.Single(missed.Store.Read(missed.Project.Id).Incidents!).MissedFault!;
    }

    [Fact]
    public async Task The_first_start_gives_stored_incidents_a_reason_and_the_second_computes_nothing()
    {
        var missed = MissedFaults();
        Record(missed.Store, missed.Service, missed.Project, missed.Regression(PlainTest));
        // The state that an older version left: incidents without a reason, one of them out of the 60 days.
        missed.Store.UpdateIncidents(missed.Project.Id, items =>
        {
            var stored = Assert.Single(items) with { MissedFault = null };
            return [stored with { FirstRedAtUtc = Now.AddDays(-61), ResolvedAtUtc = Now.AddDays(-60) }, stored];
        });
        missed.WriteGate(1, "gate", Now.AddHours(-5), Audit("Other"));
        missed.Clock.Advance(TimeSpan.FromDays(1));

        await Start();

        var incidents = missed.Store.Read(missed.Project.Id).Incidents!;
        Assert.Null(incidents[0].MissedFault);
        Assert.Equal((PostMergeMissedFaultReasons.NotSelected, Now.AddDays(1)),
            (incidents[1].MissedFault!.Reason, incidents[1].MissedFault!.ComputedAtUtc));

        // A second start keeps the stored value, also when the evidence would now give another one.
        missed.Clock.Advance(TimeSpan.FromHours(1));
        missed.WriteGate(2, "gate-2", Now.AddHours(-4), Audit("BoardTests"));
        await Start();
        Assert.Equal(incidents[1].MissedFault, missed.Store.Read(missed.Project.Id).Incidents![1].MissedFault);

        Task Start() => new PostMergeGateScheduler(new NoGates(), missed.Store, new ProjectRegistry(missed.Configuration,
                NullLogger<ProjectRegistry>.Instance), new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance,
                missed.Configuration), missed.Clock, incidents: missed.NewService()).MaintainAsync(default);
    }

    private static string Filtered(string type)
        => $"dotnet test backend.Tests/Demo.csproj --filter \"(Category!=MachineBound)&(FullyQualifiedName~{type})\"";

    private static TestSelectionAudit Audit(string type)
        => new() { SelectedCommands = ["dotnet build backend/Demo.csproj", Filtered(type)], SelectedTestClasses = [type] };

    /// <summary>
    /// A project with test sources, one integrated card and the real incident service. Only a test that
    /// passes <paramref name="commit"/> and <paramref name="git"/> starts Git.
    /// </summary>
    private MissedFaultFixture MissedFaults(Func<string, (string Merge, string Tip)>? commit = null,
        Func<TaskScannerService, IConfiguration, GitService>? git = null)
    {
        var (project, clock, scanner, mutations, states, store, _) = Setup();
        var repository = project.StorageLocation;
        Write("backend.Tests/Architecture/BoundaryTests.cs", "BoundaryTests", "Folders_hold", "");
        Write("backend.Tests/RegistrationTests.cs", "RegistrationTests", "Snapshot_matches", "[Trait(\"Category\", \"Guard\")] ");
        Write("backend.Tests/BoardTests.cs", "BoardTests", "Counts_lanes", "");
        var (merge, tip) = commit?.Invoke(repository) ?? (new string('c', 40), Tip);
        var card = scanner.FindJob(mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
            { Project = project.Id, Title = "Causing card", TargetState = TaskStates.Completed })!, project.StorageLocation)!;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build();
        var attempts = new AttemptAuthorityService(configuration, NullLogger<AttemptAuthorityService>.Instance,
            () => Now.AddHours(-5).UtcDateTime);
        PostMergeIncidentService NewService() => new(store, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance, git: git?.Invoke(scanner, configuration),
            attempts: attempts);
        return new(project, clock, store, NewService, configuration, attempts, TaskIdentity.AuthorityKey(card), card.FolderPath, merge, tip);

        void Write(string path, string type, string method, string trait)
        {
            var full = Path.Combine(repository, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, $"namespace Demo.Tests;\n{trait}public class {type} {{ [Fact] public void {method}() {{ }} }}\n");
        }
    }

    private sealed record MissedFaultFixture(ProjectRecord Project, Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock,
        PostMergeRunStore Store, Func<PostMergeIncidentService> NewService, IConfiguration Configuration,
        AttemptAuthorityService Attempts, string CardKey, string CardFolder, string Merge, string Tip)
    {
        public PostMergeIncidentService Service { get; } = NewService();

        /// <summary>The bisection confirmed <paramref name="merge"/>: its parent passed twice, it failed twice.</summary>
        public PostMergeRunRecord Regression(string test, string? file = null, string? merge = null, string? card = "")
        {
            var parent = new string('b', 40);
            merge ??= Merge;
            return Red() with
            {
                TipSha = Tip,
                SuiteSelection = new(["backend-routine"], [], [])
                    { SuiteCommands = new Dictionary<string, string> { ["backend-routine"] = SuiteCommand } },
                Failure = new("fingerprint", [test], "failure", [], [merge], merge, false, false,
                    AttributedTaskId: card == "" ? CardKey : card)
                {
                    Attribution = new(parent, ["pass", "pass"],
                        [new(merge, ["fail", "fail"], "fail") { ParentResults = ["pass", "pass"] }], "regression"),
                },
                TestVerdicts = [new(test, "backend-routine", "routine",
                    [new("initial", "fail", null, Tip), new("repeat", "fail", 10, Tip),
                        new("control", "pass", 1, parent), new("control", "pass", 1, parent)], "regression")
                    { TestFile = file, CoveringFolders = ["backend/Features/Pipeline"] }],
            };
        }

        /// <summary>The receipt that a local auto review writes to the card folder.</summary>
        public void WriteGate(int index, string id, DateTimeOffset completed, TestSelectionAudit? audit)
        {
            var steps = Path.Combine(CardFolder, "post-steps");
            Directory.CreateDirectory(steps);
            File.WriteAllText(Path.Combine(steps, $"build-test-gate-{index}.log"),
                "verdict=Ok exit=0 signal=n/a durationMs=10\n"
                + "gateId=gate failureKind=None failureFingerprint=n/a\n"
                + $"gateRunId={id} startedAtUtc=n/a completedAtUtc={completed:O} verdictSource=Executed\n"
                + "--- test-selection.json ---\n"
                + JsonSerializer.Serialize(audit, new JsonSerializerOptions { WriteIndented = true }) + "\n"
                + "--- process-evidence.json ---\n[]\n--- last-300-lines ---\n");
        }

        public string Review(ReviewTerminalOutcome outcome, ReviewPlanDto plan)
        {
            var run = Attempts.AcquireRun(CardKey, Project.Id, null, "runner", "host", 60, "run").RunAttempt!;
            Attempts.SettleRun(new SettleRunAttemptRequest
            {
                Write = new(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete"), Outcome = "done", ResultSha = Merge,
            });
            var review = Attempts.CreateReviewAttempt(new(CardKey, Project.Id, Merge, run.AttemptId, "req", "policy", [],
                "review", Plan: plan)).ReviewAttempt!;
            var claimed = Attempts.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim").ReviewAttempt!;
            Assert.Equal(AttemptWriteStatus.Accepted, Attempts.SettleReview(new(new(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle"), Merge, outcome, outcome == ReviewTerminalOutcome.Pass ? null : "TestFailure")).Status);
            return review.AttemptId;
        }
    }

    private sealed class NoGates : IBatchGateSubjectAuthority
    {
        public string Name => "none";
        public Task<GateStatus> CreateAsync(CreateGateSubjectRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<GateStatus?> GetAsync(string subjectId, CancellationToken ct) => Task.FromResult<GateStatus?>(null);
        public Task CancelAsync(string subjectId, CancellationToken ct) => Task.CompletedTask;
        public Task<GateBundleLocator> UploadBundleAsync(string repositoryId, string path, string sha256, long sizeBytes,
            TimeSpan budget, CancellationToken ct) => throw new NotSupportedException();
    }
}
