using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Steering_case_with_stage_evidence_creates_one_linked_card_and_steers_it_through_the_ordinary_paths()
    {
        var head = new FixedSteeringRevision();
        var diffs = new FixedSteeringDiff();
        using var factory = BuildFactory(configureServices: services =>
        {
            services.RemoveAll<ISteeringProjectRevision>();
            services.AddSingleton<ISteeringProjectRevision>(head);
            services.RemoveAll<ISteeringDeliveryDiff>();
            services.AddSingleton<ISteeringDeliveryDiff>(diffs);
        });
        var (project, principal, owner) = await ActivateSteeringAsync(factory);
        var workspace = project.WorkspaceId;
        var cards = factory.Services.GetRequiredService<SteeringCaseCards>();
        var steeringLedger = factory.Services.GetRequiredService<SteeringCaseLedger>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var now = _clock.GetUtcNow();
        var green = new string('a', 40);

        // A case without stage receipts keeps its unknowns and opens nothing.
        await RecordFleetCaseAsync(factory, project, "r0", "alpha-card", now);
        var unmapped = Assert.Single((await cards.ReconcileAsync(workspace, default)).Decisions);
        Assert.Equal(("hold", SteeringCardReasons.IdentityIncomplete), (unmapped.Action, unmapped.Reason));
        Assert.Equal(["stage", "attempt", "revision", "peak-rss"], unmapped.Identity.Unknowns);

        Assert.True(PublishedGateEvidenceStore.Append(project.StorageLocation, new PublishedGateEvidence(
            project.Id, "develop", green, "pre-develop-build", "alpha-card", "Ok", "fixture", green, now.AddHours(-6))));
        RecordGateStage(factory, project, "run-1", GateStageOutcome.OomKilled, now.AddHours(-2), 9L << 30);
        RecordGateStage(factory, project, "run-2", GateStageOutcome.Passed, now.AddHours(-3), 4L << 30);
        RecordGateStage(factory, project, "run-3", GateStageOutcome.OomKilled, now.AddHours(-1), null);

        // A Reliability engineer report that cites a watcher case of this project joins the same condition.
        var watcherCase = factory.Services.GetRequiredService<AgentStudio.Watcher.WatcherCaseStore>().Save(_workspace,
            new AgentStudio.Watcher.WatcherCase
            {
                Id = "W-17", Fingerprint = "gate-oom-alpha", DetectorClass = "batch-red", Project = project.DisplayName,
                AffectedCards = ["alpha-card"], FirstSeenUtc = now.UtcDateTime.AddHours(-2), LastSeenUtc = now.UtcDateTime,
            });
        factory.Services.GetRequiredService<TeamMemberReportStore>().SaveCompleted(workspace, new TeamMemberReportRecordV1(
            "prp_reliability", SteeringEvidence.ReliabilityRole, SteeringEvidence.ReliabilityRole, "reliability-occurrence-1",
            "reliability-v1", "published", "completed", now.UtcDateTime, [], ["case:" + watcherCase.Id], [], 100, 1));

        var first = await cards.ReconcileAsync(workspace, default);
        var created = Assert.Single(first.Decisions, decision => decision.Action == "create");
        Assert.Equal(["fleet-operator-case", "reliability-report"], created.Sources.Select(source => source.Kind).Order());
        Assert.Contains(first.Coverage, row => row is { Source: "reliability-reports", Status: "retained-reports", RetainedCount: 1 });
        Assert.Equal(["run-1", "run-3"], created.Identity.Attempts);
        Assert.Equal(("frontend-build", green), (created.Identity.StageId, created.Identity.Revision));
        Assert.Equal(["peak-rss"], created.Identity.Unknowns);
        Assert.Contains(first.Coverage, row => row is { Source: "fleet-operator-cases", Status: "retained-cases" });
        var record = Assert.Single(steeringLedger.Read(workspace).Cases);
        Assert.Equal(SteeringCaseStates.Created, record.State);
        Assert.Equal((3, 2), (record.Baseline!.Attempts, record.Baseline.Failures)); // Restart recovery reuses it.
        var card = scanner.FindJob(record.CardId, project.StorageLocation)!;
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal(SteeringCaseCards.Source(record), card.CreationSource);
        Assert.StartsWith("persona:steering/session:steer-", card.CreatedBy);
        var brief = File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"));
        foreach (var section in new[] { "## Hypothesis", "## Allowed paths", "## Baseline", "## Canary", "## Stop criteria",
                     "## Revert target", green, SteeringScript, "run-1", record.Sources[0].Id })
            Assert.Contains(section, brief);

        // Replay and a restart between the intent and its confirmation create nothing new.
        Assert.Equal("coalesce", Assert.Single((await cards.ReconcileAsync(workspace, default)).Decisions,
            decision => decision.ConditionKey == record.ConditionKey).Action);
        steeringLedger.Put(record with { State = SteeringCaseStates.Creating });
        await cards.ReconcileAsync(workspace, default);
        Assert.Equal(SteeringCaseStates.Created, steeringLedger.Find(workspace, record.ConditionKey)!.State);
        Assert.Single(SteeringCards(scanner, project));

        // A human or ordinary caller cannot author a Steering card.
        Assert.Null(factory.Services.GetRequiredService<TaskMutationService>().CreateJob(new CreateTaskRequest
        {
            Project = project.Id, Title = "Forged", CreationSource = SteeringCaseCards.Source(record) + "x",
        }));

        // The authorized diff before review and integration, including deletions and renames.
        var scope = factory.Services.GetRequiredService<SteeringDeliveryScope>();
        const string repository = "/unused", baseSha = "refs/remotes/origin/develop";
        string Delivery(char fill, SteeringPathChange change)
        {
            var sha = new string(fill, 40);
            diffs.Changes[sha] = [change];
            return sha;
        }
        var declared = Delivery('1', new("M", SteeringDeclaration, null, 0, false));
        var renamed = Delivery('2', new("R100", "backend/project.yml", SteeringDeclaration, 0, false));
        var deleted = Delivery('3', new("D", "backend/Program.cs", null, 1, false));
        var script = Delivery('4', new("M", SteeringScript, null, 0, false));
        Assert.Equal(SteeringDiffOutcome.Admit, scope.Check(card, repository, baseSha, declared)!.Outcome);
        var outside = scope.Check(card, repository, baseSha, renamed)!;
        Assert.Equal(SteeringDiffOutcome.Refuse, outside.Outcome);
        Assert.Equal(["backend/project.yml"], outside.OutOfScope);
        Assert.Equal(SteeringDiffOutcome.Refuse, scope.Check(card, repository, baseSha, deleted)!.Outcome);
        Assert.Equal(SteeringDiffReasons.DiffUnavailable, scope.Check(card, repository, baseSha, new string('5', 40))!.Reason);
        Assert.Contains("script " + SteeringScript, scope.Check(card, repository, baseSha, script)!.IndirectEffects);
        Assert.NotNull(scope.RefuseBeforeReview(card, repository, baseSha, renamed));
        Assert.Null(scope.RefuseBeforeReview(card, repository, baseSha, script));
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath),
            entry => entry.Summary.Contains("script " + SteeringScript, StringComparison.Ordinal));
        var refusal = scope.RefuseIntegration(card.Id, card.FolderPath, card.WatchPath, repository, "develop", deleted)!;
        Assert.Equal(AcceptedIntegrationFailureCodes.SteeringScopeRefused, refusal.FailureCode);
        Assert.StartsWith(SteeringDeliveryScope.ParkPrefix, refusal.PostStepParkReason);
        Assert.Null(scope.RefuseIntegration(card.Id, card.FolderPath, card.WatchPath, repository, "develop", declared));
        Assert.True(AcceptanceRailFacts.IsHeld(card, new HashSet<string>()));

        // New evidence reaches the card once through the ordinary continuation path.
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetExecutionSettings(project.DisplayName, null, ExecutionLocations.ClassPrefix + "linux");
        Assert.True(factory.Services.GetRequiredService<AgentStudio.Runner.TaskRunnerService>()
            .EnsureRunner(scanner.GetWatchPaths().Single()));
        RecordGateStage(factory, project, "run-4", GateStageOutcome.OomKilled, now.AddMinutes(-30), 10L << 30);
        var steered = Assert.Single((await cards.ReconcileAsync(workspace, default)).Decisions,
            decision => decision.ConditionKey == record.ConditionKey);
        Assert.Equal(("steer", SteeringCardReasons.NewEvidence), (steered.Action, steered.Reason));
        var update = Assert.Single(steeringLedger.Find(workspace, record.ConditionKey)!.Updates);
        Assert.Equal(SteeringCaseStates.Applied, update.State);
        card = scanner.FindJob(record.CardId, project.StorageLocation)!;
        Assert.True(SteeringCaseCards.Delivered(card, update.OperationId));
        var intent = File.ReadAllText(Path.Combine(card.FolderPath, "pending-intent.json"));

        // A duplicate delivery after a restart settles the pending update without a second continuation.
        steeringLedger.Put(steeringLedger.Find(workspace, record.ConditionKey)! with { Updates = [update with { State = SteeringCaseStates.Pending }] });
        Assert.Equal("coalesce", Assert.Single((await cards.ReconcileAsync(workspace, default)).Decisions,
            decision => decision.ConditionKey == record.ConditionKey).Action);
        Assert.Equal(SteeringCaseStates.Applied, Assert.Single(steeringLedger.Find(workspace, record.ConditionKey)!.Updates).State);
        Assert.Equal(intent, File.ReadAllText(Path.Combine(card.FolderPath, "pending-intent.json")));

        // The Owner reads the linkage; a scoped viewer cannot.
        var view = await ReadOk(owner.GetAsync($"/api/workspaces/{workspace}/team-members/steering/cases"));
        Assert.Equal(record.CardId, view.GetProperty("cases")[0].GetProperty("cardId").GetString());

        // A revoked grant stops every effect, and the delivery boundary refuses the card's diff.
        // The weekly update allowance has renewed, so only the revocation can stop the update.
        _clock.Advance(TimeSpan.FromDays(8));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        security.RevokeStandingGrant(Assert.Single(security.ListStandingGrants(principal)).Id, new("Pilot revoked"),
            security.FindTeamMemberPrincipal(workspace, SteeringPolicy.Id)!.CreatedBy!);
        RecordGateStage(factory, project, "run-5", GateStageOutcome.OomKilled, now.AddMinutes(-10), 10L << 30);
        var revoked = await cards.ReconcileAsync(workspace, default);
        Assert.Empty(revoked.Decisions); // Revocation also ends scoped evidence reads.
        Assert.All(revoked.Coverage, row => Assert.Equal("not-admitted", row.Status));
        Assert.Single(steeringLedger.Find(workspace, record.ConditionKey)!.Updates);
        Assert.Single(SteeringCards(scanner, project));
        Assert.Equal(SteeringDiffReasons.AuthorityNotCurrent, scope.Check(card, repository, baseSha, declared)!.Reason);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected const string SteeringDeclaration = ".agent-studio/project.yml";
    private protected const string SteeringScript = ".agent-studio/build/canary.sh";

    private protected sealed class FixedSteeringRevision : ISteeringProjectRevision
    {
        public string? Value { get; set; } = new('c', 40);
        public string? Current(ProjectRecord project) => Value;
    }

    /// <summary>Deterministic delivery diffs keyed by result SHA; the Git reader has its own machine-bound proof.</summary>
    private protected sealed class FixedSteeringDiff : ISteeringDeliveryDiff
    {
        public Dictionary<string, IReadOnlyList<SteeringPathChange>> Changes { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<SteeringPathChange>? Read(string repositoryRoot, string baseRef, string resultSha, string? fetchRef)
            => Changes.GetValueOrDefault(resultSha);
    }

    private protected async Task<(ProjectRecord Project, string Principal, HttpClient Owner)> ActivateSteeringAsync(
        WebApplicationFactory<Program> factory)
    {
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var project = RegisterAlpha(factory);
        var path = $"/api/workspaces/{project.WorkspaceId}/team-members";
        const string repository = "git.example.test/team/builds";
        var configKey = $"Steering:Workspaces:{project.WorkspaceId}";
        using (var setup = await OwnerClientAsync(factory))
        {
            await ReadOk(setup.PutAsJsonAsync($"/api/projects/{project.Id}", new { repositoryUrl = $"https://{repository}.git" }));
            config[$"{configKey}:ProjectId"] = project.Id;
            config[$"{configKey}:Repository"] = repository;
            config[$"{configKey}:AllowedPaths:0"] = SteeringDeclaration;
            config[$"{configKey}:AllowedPaths:1"] = SteeringScript;
            factory.Services.GetRequiredService<ProjectSettingsService>().SetRepositoryVisibility(project.DisplayName, "private");
            var preview = (await setup.GetFromJsonAsync<SteeringActivationPreview>($"{path}/steering/activation-preview"))!;
            await ReadOk(setup.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(setup.PostAsJsonAsync($"{path}/steering/activate", new { steeringConfirmation = preview.Confirmation }));
        }
        _clock.Advance(TimeSpan.FromDays(1));
        var owner = await OwnerClientAsync(factory);
        var principal = factory.Services.GetRequiredService<AccessSecurityStore>()
            .FindTeamMemberPrincipal(project.WorkspaceId, SteeringPolicy.Id)!.Id;
        return (project, principal, owner);
    }

    private protected static async Task RecordFleetCaseAsync(WebApplicationFactory<Program> factory, ProjectRecord project,
        string revision, string subject, DateTimeOffset observed)
    {
        var body = JsonSerializer.SerializeToElement(new
        {
            idempotencyKey = "fleet-fact:" + revision,
            schemaVersion = 1,
            family = FleetOperatorPolicy.Gates,
            occurrence = "delivery-" + subject,
            subjectGeneration = revision,
            provenance = "prospective",
            snapshot = new
            {
                cutoffUtc = observed.UtcDateTime,
                facts = new
                {
                    source = "coding-capacity", revision, observedAtUtc = observed.UtcDateTime, state = "superseded",
                    subject, host = (string?)null, evidence = new { }, measured = true,
                },
                evidenceRefs = new[] { "fleet-fact:" + revision },
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await factory.Services.GetRequiredService<OperatorCoordinationStore>().ExecuteCaseAsync<OperatorCaseReceipt>(
            new(project.Id, "create", Body: body), project.WorkspaceId, "fleet-fixture", default);
    }

    private protected static void RecordGateStage(WebApplicationFactory<Program> factory, ProjectRecord project, string run,
        GateStageOutcome outcome, DateTimeOffset at, long? peakRss)
    {
        var revision = new string('a', 40);
        var stage = new GateStageEvidence(project.Id, revision, "frontend-build", "gate-1", "project", "repository",
            16L << 30, 16L << 30, null, null, 50, 60_000, peakRss, 600_000, 1_500_000, outcome);
        factory.Services.GetRequiredService<GateRunLedger>().Append(new GateRunLedgerRow(
            run, "build", project.DisplayName, ["alpha-card"], revision, null, at, null, null, at, at,
            outcome == GateStageOutcome.Passed ? "Ok" : "Failed", 60_000, 0,
            [new GateRunSpan("frontend-build", "build", "gate-1", at, at, 60_000, outcome.ToString()) { Stage = stage }],
            null, 0, null, null, null));
    }

    private protected static IReadOnlyList<TaskInfo> SteeringCards(TaskScannerService scanner, ProjectRecord project)
        => scanner.ScanWatchPathRaw(project.StorageLocation)
            .Where(task => SteeringCardPolicy.IsSteering(task.CreationSource)).ToArray();
}
