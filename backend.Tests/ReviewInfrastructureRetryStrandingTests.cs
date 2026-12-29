extern alias Runner;

using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;

using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.Watcher;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3691 (AGT-3648 finding S6-F15): the review host restarted, the report
/// with ExecutorRestarted scheduled retry 1/3 for one minute later, and nine
/// seconds after the report the stranding watchdog escalated the card because
/// a terminal review with a scheduled retry did not count as an owner. At the
/// due time the scheduler found the card outside Auto Review and cleared the
/// retry without a word. No review ran again.
/// </summary>
public sealed partial class ReviewInfrastructureRetryStrandingTests : IDisposable
{
    private const string ProjectName = "agent-runner-01";
    private const string TaskKey = "AGT-STRANDED-RETRY";
    private const string RunnerId = "review-runner-restart";
    private const string Instance = "review-host:restart";
    private const string ResultSha = "589c462f589c462f589c462f589c462f589c462f";
    private const string RepositoryUrl = "https://example.invalid/agent-studio.git";

    private static readonly string[] ReviewExecutorCapabilities =
    [
        Contract.ReviewCapabilities.ReviewExecutor,
        Contract.ReviewCapabilities.BaselineComparison,
        Contract.ReviewCapabilities.DependencyPreparation,
        Contract.ReviewCapabilities.GitMaterialization,
        Contract.ReviewCapabilities.SemanticReview,
        Contract.ReviewCapabilities.LibraryStepV1,
        Contract.ReviewCapabilities.ToolStepDependencies,
        Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
        Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
    ];

    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "atp-stranded-retry-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;
    // The incident's report time. The report's lease check, the authority and
    // the watchdog all read this one clock.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 10, 1, 27, 17, TimeSpan.Zero));

    public ReviewInfrastructureRetryStrandingTests()
    {
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(1, false)]
    [InlineData(ReviewBaseChecks.ReaderVersion, true)]
    public async Task Incompatible_reader_holds_claim_and_due_retries_across_restart_until_compatible(
        int readerVersion, bool structuredSelectors)
    {
        const string retryTask = "AGT-PLAN-RETRY";
        const string changedTask = "AGT-CHANGED-DELIVERY";
        const string capability = "review-base:requiredclasses";
        foreach (var key in new[] { TaskKey, retryTask, changedTask })
            SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime, key);

        string pending;
        string failed;
        string changed;
        var oldReader = new PlanReadLog();
        InitReviewRepository();
        using (var factory = BuildFactory(readerVersion, oldReader))
        {
            ConfigureReviewRepository(factory.Services);
            failed = await ReportExecutorRestartedAsync(factory, taskKey: retryTask);
            changed = await ReportExecutorRestartedAsync(factory, taskKey: changedTask);
            pending = SeedReviewAttempt(factory.Services);
            WriteReviewInventory(structuredSelectors: structuredSelectors);
            _time.Advance(TimeSpan.FromMinutes(1));

            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
            var polls = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PollReviewAsync(http)));
            Assert.All(polls, poll => Assert.Null(poll.Lease));
            Assert.Contains(polls, poll => poll.Reason == Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible);

            var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(scheduler.RunOnce))),
                created => Assert.Equal(0, created));
            Assert.False(scheduler.TickFailed);

            var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
            var heldClaim = authority.GetReview(pending)!;
            Assert.Equal(AttemptLifecycleState.Pending, heldClaim.State);
            Assert.Null(heldClaim.Lease);
            Assert.True(heldClaim.LastFence > 0);
            Assert.Equal(capability, heldClaim.PlanReaderHold!.RequiredCapability);
            Assert.Equal(3, oldReader.IncompatibleReads);
            Assert.True(authority.HasScheduledReviewInfrastructureRetry(failed));
            Assert.True(authority.HasScheduledReviewInfrastructureRetry(changed));
            var signal = Assert.Single(PlanReaderSignals(factory));
            Assert.Equal(capability, signal.Details!["requiredReaderCapability"]);
            Assert.Equal("Task Server", signal.Details["repairOwner"]);
            Assert.Equal(new[] { changedTask, retryTask, TaskKey }, signal.AffectedCards);
        }

        using (var restarted = BuildFactory(readerVersion, oldReader))
        {
            using var http = restarted.CreateClient();
            http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
            var authority = restarted.Services.GetRequiredService<AttemptAuthorityService>();
            var fence = authority.GetReview(pending)!.LastFence;
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PollReviewAsync(http))),
                poll => Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, poll.Reason));
            Assert.Equal(fence, authority.GetReview(pending)!.LastFence);
            Assert.Equal(0, restarted.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().RunOnce());
            Assert.Equal(3, oldReader.IncompatibleReads);
            Assert.Equal(3, Assert.Single(PlanReaderSignals(restarted)).BlockedCount);

            SeedCompletedRun(authority, changedTask, new string('e', 40), "-replacement");
            Assert.DoesNotContain(changedTask, Assert.Single(PlanReaderSignals(restarted)).AffectedCards);
        }

        var upgradedReader = new PlanReadLog();
        using var upgraded = BuildFactory(ReviewBaseChecks.ReaderVersion, upgradedReader);
        var upgradedAuthority = upgraded.Services.GetRequiredService<AttemptAuthorityService>();
        var upgradedScheduler = upgraded.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        if (structuredSelectors) WriteReviewInventory();
        var definitionPath = Path.Combine(_watchPath, Contract.ProjectPreparationPaths.Definition);
        var definition = File.ReadAllText(definitionPath);
        File.Delete(definitionPath);

        using var upgradedHttp = upgraded.CreateClient();
        upgradedHttp.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(upgradedHttp, RunnerId, Instance, "review-host");
        var heldFence = upgradedAuthority.GetReview(pending)!.LastFence;
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PollReviewAsync(upgradedHttp))), poll =>
        {
            Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, poll.Reason);
            Assert.Null(poll.Lease);
        });
        Assert.Equal(heldFence, upgradedAuthority.GetReview(pending)!.LastFence);
        Assert.Equal(0, upgradedScheduler.RunOnce());
        Assert.True(upgradedAuthority.HasScheduledReviewInfrastructureRetry(failed));
        Assert.Equal(2, Assert.Single(PlanReaderSignals(upgraded)).BlockedCount);
        File.WriteAllText(definitionPath, definition);

        var settings = upgraded.Services.GetRequiredService<ProjectSettingsService>();
        settings.SetTestingStrategy(ProjectName, TestingStrategies.Balanced);
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PollReviewAsync(upgradedHttp))), poll =>
        {
            Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, poll.Reason);
            Assert.Null(poll.Lease);
        });
        Assert.Equal(heldFence, upgradedAuthority.GetReview(pending)!.LastFence);
        Assert.Equal(0, upgradedScheduler.RunOnce());
        Assert.True(upgradedAuthority.HasScheduledReviewInfrastructureRetry(failed));

        settings.SetTestingStrategy(ProjectName, TestingStrategies.Fast);
        var inventoryPath = Path.Combine(_watchPath, ReviewBaseChecks.InventoryPath);
        var validInventory = File.ReadAllText(inventoryPath);
        File.WriteAllText(inventoryPath, validInventory.Replace("Example.ContractTests", "UnqualifiedTests",
            StringComparison.Ordinal));

        var invalidSelectorClaim = await PollReviewAsync(upgradedHttp);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, invalidSelectorClaim.Reason);
        Assert.Equal([capability], invalidSelectorClaim.MissingCapabilities);
        Assert.Equal(0, upgradedScheduler.RunOnce());
        Assert.False(upgradedScheduler.TickFailed);
        var rejectedClaim = upgradedAuthority.GetReview(pending)!;
        Assert.Equal(AttemptLifecycleState.Pending, rejectedClaim.State);
        Assert.Null(rejectedClaim.Lease);
        Assert.Null(rejectedClaim.Subject.Plan);
        Assert.Equal(ReviewBaseChecks.TryReadInventory(_watchPath)!.Revision, rejectedClaim.PlanReaderHold!.InputRevision);
        Assert.Equal(rejectedClaim.PlanReaderHold.InputRevision, upgradedAuthority.GetReview(failed)!.PlanReaderHold!.InputRevision);
        Assert.Equal(ReviewBaseChecks.ReaderVersion, rejectedClaim.PlanReaderHold.ReaderVersion);
        Assert.True(upgradedAuthority.HasScheduledReviewInfrastructureRetry(failed));
        Assert.Equal(2, upgradedReader.IncompatibleReads);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, (await PollReviewAsync(upgradedHttp)).Reason);
        Assert.Equal(rejectedClaim.LastFence, upgradedAuthority.GetReview(pending)!.LastFence);
        Assert.Equal(0, upgradedScheduler.RunOnce());
        Assert.Equal(2, upgradedReader.IncompatibleReads);
        File.WriteAllText(inventoryPath, validInventory);

        Assert.Equal(1, (await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(upgradedScheduler.RunOnce)))).Sum());
        Assert.False(upgradedAuthority.HasScheduledReviewInfrastructureRetry(failed));
        Assert.False(upgradedAuthority.HasScheduledReviewInfrastructureRetry(changed));
        var successor = upgradedAuthority.GetTaskProjection(retryTask).CurrentReviewAttempt!;
        Assert.Equal(failed, successor.SourceReviewAttemptId);
        Assert.Equal(ResultSha, successor.Subject.ExpectedResultSha);
        Assert.Single(successor.Subject.Plan!.Commands, step => step.RequiredTests is not null);
        Assert.Single(upgradedAuthority.GetTaskProjection(changedTask).ReviewAttempts);

        var claim = await PollReviewAsync(upgradedHttp);
        Assert.Equal(pending, claim.Attempt?.AttemptId);
        Assert.Single(claim.Subject!.Plan.Commands, step => step.RequiredTests is not null);
        Assert.Empty(PlanReaderSignals(upgraded));

        var purportedPass = ExecutorRestartedReport(claim) with
        {
            IdempotencyKey = "missing-required-evidence",
            Outcome = "Pass",
            FailureClassification = null,
            Summary = "All checks passed.",
            Verdicts = claim.Subject.Plan.RequiredAspects.Select(aspect =>
                new Contract.ReviewVerdictDto(aspect, "pass", "pass", "Passed.")).ToArray(),
        };
        using var rejected = await upgradedHttp.PostAsJsonAsync($"/api/v1/reviews/attempts/{pending}/report", purportedPass);
        rejected.EnsureSuccessStatusCode();
        var report = (await rejected.Content.ReadFromJsonAsync<Contract.ReviewReportDto>())!;
        Assert.Equal(Contract.ReviewRequiredTestPolicy.Incomplete, report.FailureClassification);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, upgradedAuthority.GetReview(pending)!.Outcome);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Resumed_plan_uses_the_snapshot_even_if_inventory_and_definition_are_replaced_and_restored()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        InitReviewRepository();
        var inventoryPath = Path.Combine(_watchPath, ReviewBaseChecks.InventoryPath);
        var definitionPath = Path.Combine(_watchPath, Contract.ProjectPreparationPaths.Definition);
        string? compatibleInventory = null;
        string? compatibleDefinition = null;
        var swapped = false;
        var restored = false;
        var readLog = new PlanReadLog(message =>
        {
            if (compatibleInventory is null || compatibleDefinition is null) return;
            if (message.StartsWith("remote-review-plan-per-card ", StringComparison.Ordinal))
            {
                File.WriteAllText(inventoryPath, compatibleInventory.Replace(
                    "Example.ContractTests", "Example.SubstitutedTests", StringComparison.Ordinal));
                File.WriteAllText(definitionPath, compatibleDefinition.Replace(
                    "--no-build", "--no-build --configuration Release", StringComparison.Ordinal));
                swapped = true;
            }
            if (message.StartsWith("remote-review-fixed-checks ", StringComparison.Ordinal))
            {
                File.WriteAllText(inventoryPath, compatibleInventory);
                File.WriteAllText(definitionPath, compatibleDefinition);
                restored = true;
            }
        });
        using var factory = BuildFactory(ReviewBaseChecks.ReaderVersion, readLog);
        ConfigureReviewRepository(factory.Services);
        var pending = SeedReviewAttempt(factory.Services);
        WriteReviewInventory(structuredSelectors: true);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
        Assert.Equal(Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible, (await PollReviewAsync(http)).Reason);

        WriteReviewInventory();
        compatibleInventory = File.ReadAllText(inventoryPath);
        compatibleDefinition = File.ReadAllText(definitionPath);
        var services = factory.Services;
        var held = services.GetRequiredService<AttemptAuthorityService>().GetReview(pending)!;
        Assert.NotNull(held.PlanReaderHold);
        var task = services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var settings = services.GetRequiredService<ProjectSettingsService>().Get(ProjectName);
        var plan = services.GetRequiredService<RemoteReviewPlanBuilder>().BuildForReviewAttempt(
            held, task, _watchPath, settings, "develop", ["Example.cs"]);
        Assert.True(swapped);
        Assert.True(restored);
        var required = Assert.Single(plan.Commands, command => command.RequiredTests is not null);
        Assert.Equal(["Example.ContractTests"], required.RequiredTests!.Classes);
        Assert.DoesNotContain("--configuration Release", required.Arguments[^1]);
        Assert.Contains("dotnet test Example.Tests.csproj --no-build", required.Arguments[^1]);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Additive_member_beside_required_classes_warns_and_claims_with_the_required_checks()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        var readLog = new PlanReadLog();
        InitReviewRepository();
        using var factory = BuildFactory(ReviewBaseChecks.ReaderVersion, readLog);
        ConfigureReviewRepository(factory.Services);
        var pending = SeedReviewAttempt(factory.Services);
        WriteReviewInventory(futureMember: true);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");

        var claim = await PollReviewAsync(http);
        Assert.Equal(pending, claim.Attempt?.AttemptId);
        Assert.Single(claim.Subject!.Plan.Commands, step => step.RequiredTests is not null);
        Assert.Equal(0, readLog.IncompatibleReads);
        Assert.Empty(PlanReaderSignals(factory));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Required_checks_hold_claim_and_due_retry_until_the_definition_resolves_them(
        bool previouslyHeld, bool fallbackDefinition)
    {
        const string retryTask = "AGT-SUITE-RETRY";
        foreach (var key in new[] { TaskKey, retryTask })
            SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime, key);
        var readLog = new PlanReadLog();
        InitReviewRepository();
        using var factory = BuildFactory(ReviewBaseChecks.ReaderVersion, readLog);
        ConfigureReviewRepository(factory.Services);
        var failed = await ReportExecutorRestartedAsync(factory, taskKey: retryTask);
        var pending = SeedReviewAttempt(factory.Services);
        WriteReviewInventory(structuredSelectors: previouslyHeld);
        var definitionPath = Path.Combine(_watchPath, Contract.ProjectPreparationPaths.Definition);
        var definition = File.ReadAllText(definitionPath);
        _time.Advance(TimeSpan.FromMinutes(1));

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        if (previouslyHeld)
        {
            Assert.Equal(["review-base:requiredclasses"], (await PollReviewAsync(http)).MissingCapabilities);
            Assert.Equal(0, scheduler.RunOnce());
            WriteReviewInventory();
        }

        if (fallbackDefinition)
            File.Delete(definitionPath);
        else
            File.WriteAllText(definitionPath, definition.Replace("id: backend-routine", "id: backend-renamed",
                StringComparison.Ordinal));
        Assert.Equal(!fallbackDefinition, Contract.ProjectDefinitionReader.ReadWorkspace(_watchPath).IsValid);
        var capability = fallbackDefinition ? "review-base:project-definition" : "review-base:suite";
        var incompatibleReads = previouslyHeld ? 4 : 2;
        var polls = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PollReviewAsync(http)));
        Assert.All(polls, poll => Assert.Null(poll.Lease));
        var held = Assert.Single(polls.Where(poll => poll.Reason == Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible)
            .DistinctBy(poll => string.Join(",", poll.MissingCapabilities ?? [])));
        Assert.Equal([capability], held.MissingCapabilities);

        Assert.Equal(0, scheduler.RunOnce());
        Assert.False(scheduler.TickFailed);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var reserved = authority.GetReview(pending)!;
        Assert.Equal(AttemptLifecycleState.Pending, reserved.State);
        Assert.Null(reserved.Lease);
        Assert.Equal(capability, reserved.PlanReaderHold!.RequiredCapability);
        Assert.Equal(ReviewBaseChecks.TryReadInventory(_watchPath)!.Revision, reserved.PlanReaderHold.InputRevision);
        Assert.Equal(reserved.PlanReaderHold.InputRevision, authority.GetReview(failed)!.PlanReaderHold!.InputRevision);
        Assert.True(authority.HasScheduledReviewInfrastructureRetry(failed));
        Assert.Equal(incompatibleReads, readLog.IncompatibleReads);

        // Unchanged facts: no further plan build on polls or due ticks.
        Assert.Equal(held.Reason, (await PollReviewAsync(http)).Reason);
        Assert.Equal(0, scheduler.RunOnce());
        Assert.False(scheduler.TickFailed);
        Assert.Equal(incompatibleReads, readLog.IncompatibleReads);
        Assert.Equal(reserved.LastFence, authority.GetReview(pending)!.LastFence);

        File.WriteAllText(definitionPath, definition);
        Assert.Equal(1, scheduler.RunOnce());
        Assert.False(authority.HasScheduledReviewInfrastructureRetry(failed));
        Assert.Single(authority.GetTaskProjection(retryTask).CurrentReviewAttempt!.Subject.Plan!.Commands,
            step => step.RequiredTests is not null);
        var claim = await PollReviewAsync(http);
        Assert.Equal(pending, claim.Attempt?.AttemptId);
        Assert.Single(claim.Subject!.Plan.Commands, step => step.RequiredTests is not null);
    }

    private IReadOnlyList<WatcherSignalObservation> PlanReaderSignals(WebApplicationFactory<Program> factory)
        => factory.Services.GetServices<IWatcherSignalProbe>().OfType<OperationalStallProbe>().Single()
            .Collect(_workspace, _time.GetUtcNow().UtcDateTime)
            .Where(signal => signal.Details?["stallKind"] == "review-plan-reader-incompatible").ToArray();

    private static async Task<Contract.ReviewClaimResponse> PollReviewAsync(HttpClient http)
    {
        using var response = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, Instance, 120));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
    }

    private void WriteReviewInventory(bool futureMember = false, bool structuredSelectors = false)
    {
        Directory.CreateDirectory(Path.Combine(_watchPath, ".agent-studio"));
        File.WriteAllText(Path.Combine(_watchPath, ".agent-studio/prepare"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(_watchPath, "Example.Tests.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(_watchPath, ".agent-studio/project.yml"), """
            schemaVersion: 1
            stack: [custom]
            commands:
              prepare: .agent-studio/prepare
              build: [echo build]
              test: [dotnet test Example.Tests.csproj --no-build]
            testSuites:
              - id: backend-routine
                category: routine
                expectedDurationSeconds: 1
                command: dotnet test Example.Tests.csproj --no-build
            capabilities: [linux]
            """);
        var inventory = """
            [{ "suite": "backend-routine", "paths": ["*"], "requiredClasses": ["Example.ContractTests"] }]
            """;
        if (futureMember) inventory = inventory.Replace(" }", ", \"futureProof\": true }", StringComparison.Ordinal);
        if (structuredSelectors)
            inventory = inventory.Replace("\"Example.ContractTests\"", """{ "class": "Example.ContractTests" }""",
                StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_watchPath, ReviewBaseChecks.InventoryPath), inventory);
        var definition = Contract.ProjectDefinitionReader.ReadWorkspace(_watchPath);
        Assert.True(definition.IsValid, string.Join(", ", definition.Issues));
    }

    private void InitReviewRepository()
    {
        using var git = Process.Start(new ProcessStartInfo("git", "init -q -b develop")
        {
            WorkingDirectory = _watchPath,
            UseShellExecute = false,
        })!;
        Assert.True(git.WaitForExit(10_000));
        Assert.Equal(0, git.ExitCode);
    }

    private void ConfigureReviewRepository(IServiceProvider services)
    {
        var projects = services.GetRequiredService<ProjectRegistry>();
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace();
        var project = projects.FindByIdOrDisplayName(ProjectName)
            ?? projects.EnsureProjectForStorage(_watchPath, ProjectName, workspace.Id);
        projects.SetRepositoryPath(project.Id, _watchPath);
        var settings = services.GetRequiredService<ProjectSettingsService>();
        settings.SetTestingStrategy(ProjectName, TestingStrategies.Fast);
        settings.SetCauseBreaker(ProjectName, enabled: false, attemptThreshold: 3, cardThreshold: 2, windowHours: 1);
    }

    private sealed class PlanReadLog(Action<string>? observe = null) : ILogger<RemoteReviewPlanBuilder>
    {
        private int _incompatibleReads;
        internal int IncompatibleReads => Volatile.Read(ref _incompatibleReads);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("remote-review-plan-reader-incompatible", StringComparison.Ordinal))
                Interlocked.Increment(ref _incompatibleReads);
            observe?.Invoke(message);
        }
    }

    [Fact]
    public async Task Watchdog_tick_inside_the_backoff_leaves_the_card_in_auto_review_and_the_retry_runs()
    {
        // Far beyond the default 30 minute threshold: every card that sat in
        // Auto Review that long when its review host restarted was escalated.
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        using var factory = BuildFactory();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var failed = await ReportExecutorRestartedAsync(factory);
        Assert.True(authority.HasScheduledReviewInfrastructureRetry(failed));

        // The watchdog ticks inside the one-minute backoff.
        _time.Advance(TimeSpan.FromSeconds(9));
        var watchdog = factory.Services.GetRequiredService<AutoReviewStrandingWatchdog>();
        Assert.Equal(0, await watchdog.RunOnceAsync());
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        Assert.True(authority.HasScheduledReviewInfrastructureRetry(failed));
        Assert.Empty(factory.Services.GetRequiredService<StallInterventionStore>().All());

        // At the due time the scheduler mints the successor review.
        _time.Advance(TimeSpan.FromMinutes(1));
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        Assert.Equal(1, scheduler.RunOnce());
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.NotEqual(failed, successor.AttemptId);
        Assert.Equal(failed, successor.SourceReviewAttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, successor.State);
        Assert.DoesNotContain(ReadTimeline(TaskStates.AutoReview),
            entry => entry.GetProperty("kind").GetString() == TimelineEventKinds.ReviewInfrastructureRetryDropped);
    }

    [Fact]
    public async Task Retry_claim_excludes_the_host_that_reported_the_checkout_failure()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var failed = await ReportExecutorRestartedAsync(factory, Contract.ReviewCheckoutReadPolicy.FailureClassification);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().RunOnce());
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.Equal(failed, successor.SourceReviewAttemptId);

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        const string sibling = "review-sibling";
        const string alternate = "review-alternate";
        async Task<Contract.ReviewClaimResponse> Claim(string runner, string host)
        {
            await RegisterReviewerAsync(http, runner, runner, host);
            var response = await http.PostAsJsonAsync($"/api/v1/runners/{runner}/review-claims",
                new Contract.ReviewClaimRequest(runner, runner));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        }

        var sameHost = await Claim(sibling, "review-host");
        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, sameHost.Reason);
        var retry = await Claim(alternate, "alternate-host");
        Assert.Equal(successor.AttemptId, retry.Attempt!.AttemptId);
        Assert.Equal("alternate-host", retry.Lease!.HostId);
    }

    [Fact]
    public async Task Checkout_retry_returns_to_the_failed_host_after_its_sandbox_probe_turns_green_and_not_before()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        const string sibling = "review-sibling";
        const string host = "review-host";
        var fallbackCapabilities = ReviewExecutorCapabilities.Concat(
            [Contract.CapabilityProtocol.CliExecution(CliTypes.Claude),
             Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude)]).ToArray();

        async Task<string> Register(string instance)
        {
            using var response = await http.PutAsJsonAsync($"/api/v1/runners/{sibling}",
                new Contract.RegisterRunnerRequest(sibling, host, instance, "1.0.0",
                    Contract.TaskServerProtocol.Current, fallbackCapabilities));
            response.EnsureSuccessStatusCode();
            var registered = (await response.Content.ReadFromJsonAsync<Contract.RunnerDto>())!;
            return Assert.IsType<string>(registered.CheckoutReadProbeToken);
        }

        Task<HttpResponseMessage> Advertise(string instance, string? probeToken, bool ready)
            => http.PutAsJsonAsync($"/api/v1/runners/{sibling}/capabilities",
                new Contract.CapabilityAdvertisementRequest(sibling, instance,
                    Contract.CapabilityProtocol.CurrentSchemaVersion,
                    _time.GetUtcNow().UtcDateTime.AddSeconds(-90), 300, ++_advertisementGeneration,
                    [
                        new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", ready ? "ready" : "unavailable",
                            Since: _time.GetUtcNow().UtcDateTime.AddSeconds(-90)),
                        new(Contract.CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", "ready"),
                        new(Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                        new(Contract.CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", "ready"),
                        new(Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
                        new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt6Sol),
                            "model-acceptance", "ready"),
                        new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol),
                            "model-acceptance", "ready"),
                        new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeSonnet5),
                            "model-acceptance", "ready"),
                    ])
                {
                    CheckoutReadProbeToken = probeToken,
                });

        async Task<Contract.ReviewClaimResponse> Claim(string instance)
        {
            using var response = await http.PostAsJsonAsync($"/api/v1/runners/{sibling}/review-claims",
                new Contract.ReviewClaimRequest(sibling, instance));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        }

        var oldToken = await Register(sibling);
        using (var response = await Advertise(sibling, oldToken, ready: true))
            response.EnsureSuccessStatusCode();
        _time.Advance(TimeSpan.FromSeconds(30));
        var failed = await ReportExecutorRestartedAsync(factory, Contract.ReviewCheckoutReadPolicy.FailureClassification,
            plan: Plan(CliTypes.Codex, requiresCheckoutReads: true));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().RunOnce());
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var successor = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.Equal(failed, successor.SourceReviewAttemptId);

        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, (await Claim(sibling)).Reason);
        Assert.Equal(oldToken, await Register(sibling));
        using (var response = await Advertise(sibling, oldToken, ready: true))
            response.EnsureSuccessStatusCode();
        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, (await Claim(sibling)).Reason);

        // A ready fallback and a legacy ready advertisement both lack ordered proof.
        using (var response = await Advertise(sibling, null, ready: false))
            response.EnsureSuccessStatusCode();
        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, (await Claim(sibling)).Reason);
        using (var response = await Advertise(sibling, null, ready: true))
            response.EnsureSuccessStatusCode();
        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, (await Claim(sibling)).Reason);
        Assert.Equal(AttemptLifecycleState.Pending, authority.GetReview(successor.AttemptId)!.State);

        // A live worker also reports a capability hold before submitting the settlement.
        var capabilityFailure = new Contract.CapabilityFailureRequest(sibling, sibling,
            Contract.ReviewCapabilities.CodexCheckoutRead, Contract.ReviewCheckoutReadPolicy.FailureClassification,
            "Sandbox read denied.", _time.GetUtcNow().UtcDateTime.AddSeconds(90), "checkout-read-failure");
        using (var response = await http.PostAsJsonAsync($"/api/v1/runners/{sibling}/capability-failures", capabilityFailure))
            response.EnsureSuccessStatusCode();
        using (var response = await Advertise(sibling, oldToken, ready: true))
            response.EnsureSuccessStatusCode();
        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, (await Claim(sibling)).Reason);

        _time.Advance(TimeSpan.FromSeconds(1));
        using (var response = await http.PutAsJsonAsync($"/api/v1/runners/{sibling}/checkout-read-probe",
            new Contract.CheckoutReadProbeRequest(sibling + ":stale")))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        using var renewed = await http.PutAsJsonAsync($"/api/v1/runners/{sibling}/checkout-read-probe",
            new Contract.CheckoutReadProbeRequest(sibling));
        renewed.EnsureSuccessStatusCode();
        var newToken = (await renewed.Content.ReadFromJsonAsync<Contract.CheckoutReadProbeResponse>())!.Token;
        Assert.NotEqual(oldToken, newToken);
        using (var response = await Advertise(sibling, oldToken, ready: true))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        using (var response = await Advertise(sibling, null, ready: false))
            response.EnsureSuccessStatusCode();
        Assert.Equal(Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired, (await Claim(sibling)).Reason);
        // The new probe's runner clock is still behind the failed settlement.
        using (var response = await Advertise(sibling, newToken, ready: true))
            response.EnsureSuccessStatusCode();
        using (var response = await http.PostAsJsonAsync($"/api/v1/runners/{sibling}/capability-failures", capabilityFailure))
            response.EnsureSuccessStatusCode();
        var after = await Claim(sibling);
        Assert.True(after.Status == "claimed", after.Message ?? after.Reason);
        Assert.Equal(successor.AttemptId, after.Attempt!.AttemptId);
        Assert.Equal(host, after.Lease!.HostId);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, 5, false)]
    [InlineData(10, null, true)]
    [InlineData(10, 5, true)]
    [InlineData(10, 10, true)]
    [InlineData(10, 11, false)]
    public void Checkout_retry_host_exclusion_requires_a_newer_proof(
        int? failedMinute, int? provenMinute, bool excluded)
    {
        var origin = new DateTime(2026, 11, 30, 15, 0, 0, DateTimeKind.Utc);
        Assert.Equal(excluded, ReviewCheckoutRetryPolicy.ExcludesHost(
            failedMinute is { } failed ? origin.AddMinutes(failed) : null,
            provenMinute is { } proven ? origin.AddMinutes(proven) : null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operator_replans_an_exhausted_test_report_park_for_the_same_delivery(bool edited)
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var originalPlan = Plan(CliTypes.Codex, requiresCheckoutReads: null);
        var failed = await ReportExecutorRestartedAsync(factory, "TestReportUnavailable", plan: originalPlan);
        var escalation = factory.Services.GetRequiredService<HumanReviewEscalation>();
        var moved = await escalation.EscalateAsync(TaskKey, _watchPath, ProjectName,
            ParkedBlockerCatalog.ReviewInfrastructureExhausted,
            "Remote Review exhausted its infrastructure retries (TestReportUnavailable).",
            expectedSourceState: TaskStates.AutoReview);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        if (edited)
        {
            Assert.True(TaskJsonFile.UpdateField(moved.NewFolderPath!, "title", "Edited after the park",
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
            factory.Services.GetRequiredService<TaskScannerService>().PublishCoreFromKnownFolder(moved.NewFolderPath!);
        }

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        using var response = await http.PostAsync($"/api/tasks/{TaskKey}/review/retry", null);
        if (edited)
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("card-changed-since-park", await response.Content.ReadAsStringAsync());
            return;
        }

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var projection = authority.GetTaskProjection(TaskKey);
        var retried = projection.CurrentReviewAttempt!;
        Assert.NotEqual(failed, retried.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, retried.State);
        Assert.Equal(ResultSha, retried.Subject.ExpectedResultSha);
        Assert.Equal(projection.CurrentRunAttempt!.AttemptId, retried.SourceRunAttemptId);
        Assert.NotNull(retried.Subject.Plan);
        Assert.NotEqual(authority.GetReview(failed)!.Subject.Plan!.Commands, retried.Subject.Plan.Commands);
    }

    [Theory]
    [InlineData(CliTypes.Codex, false)]
    [InlineData(CliTypes.Codex, true)]
    [InlineData(CliTypes.Claude, false)]
    public async Task Review_claim_routes_checkout_reads_or_scans_past_them_when_Codex_lacks_proof(
        string checkoutProvider, bool claudeReady)
    {
        const string nextTask = "AGT-MATERIAL-ONLY-REVIEW";
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime, nextTask);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

        var checkoutReading = SeedReviewAttempt(factory.Services, plan: Plan(checkoutProvider, requiresCheckoutReads: true));
        _time.Advance(TimeSpan.FromSeconds(1));
        var materialOnly = SeedReviewAttempt(factory.Services, nextTask, Plan(CliTypes.Codex, requiresCheckoutReads: null));
        var capabilities = ReviewExecutorCapabilities.Concat(
            [Contract.CapabilityProtocol.CliExecution(CliTypes.Claude),
             Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude)]).ToArray();
        (await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(RunnerId, "review-host", Instance, "1.0.0",
                Contract.TaskServerProtocol.Current, capabilities))).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync($"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(RunnerId, Instance,
                Contract.CapabilityProtocol.CurrentSchemaVersion, _time.GetUtcNow().UtcDateTime, 300, 1,
                [
                    new(Contract.CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", "ready"),
                    new(Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                    new(Contract.CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", "ready"),
                    new(Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
                    new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol),
                        "model-acceptance", "ready"),
                    new(Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeSonnet5),
                        "model-acceptance", claudeReady ? "ready" : "unknown"),
                ]))).EnsureSuccessStatusCode();

        using var reviewer = new Runner::AgentRunner.TaskServerClient(http, RunnerId, usesDurableTaskServer: true);
        Task<Contract.ReviewClaimResponse> ClaimAsync()
            => reviewer.ClaimReviewAsync(new Contract.ReviewClaimRequest(RunnerId, Instance), CancellationToken.None);

        if (claudeReady)
        {
            var routed = await ClaimAsync();
            Assert.True(routed.Status == "claimed", routed.Message ?? routed.Reason);
            Assert.Equal(checkoutReading, routed.Attempt!.AttemptId);
            var plan = routed.Subject!.Plan;
            Assert.Equal(CliTypes.Claude, Assert.Single(plan.Commands).CliType);
            Assert.DoesNotContain(Contract.ReviewCapabilities.CodexCheckoutRead,
                Contract.ReviewLibraryStepPolicy.ExecutionCapabilities(plan));
            Assert.True(Contract.ReviewLibraryStepPolicy.ValidPlan(plan, ResultSha));
        }

        var claim = await ClaimAsync();
        Assert.True(claim.Status == "claimed", claim.Message ?? claim.Reason);
        Assert.Equal(materialOnly, claim.Attempt!.AttemptId);
        Assert.Equal(CliTypes.Codex, Assert.Single(claim.Subject!.Plan.Commands).CliType);
        if (claudeReady) return;
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptLifecycleState.Pending, authority.GetReview(checkoutReading)!.State);

        var deferredFence = authority.GetReview(checkoutReading)!.LastFence;
        Assert.Equal("empty", (await ClaimAsync()).Status);
        Assert.Equal(deferredFence, authority.GetReview(checkoutReading)!.LastFence);
        _time.Advance(TimeSpan.FromMinutes(1));
        var empty = await ClaimAsync();
        Assert.Equal("empty", empty.Status);
        Assert.Equal(Contract.ReviewClaimEmptyReasons.HostModelUnavailable, empty.Reason);
        Assert.Contains(RunnerId, empty.Message);
        Assert.Contains(Contract.ReviewCapabilities.CodexCheckoutRead, empty.Message);
        Assert.Contains(Contract.ReviewCapabilities.CodexCheckoutRead, empty.MissingCapabilities!);
        Assert.Equal(checkoutReading, Assert.Single(empty.UnclaimableAttempts!).AttemptId);
        var refusal = Assert.Single(ReadTimeline(TaskStates.AutoReview), item =>
            item.GetProperty("kind").GetString() == TimelineEventKinds.ReviewClaimDeferred
            && item.GetProperty("runId").GetString() == checkoutReading);
        Assert.Contains(Contract.ReviewCapabilities.CodexCheckoutRead, refusal.GetProperty("summary").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Operator_can_retry_after_a_platform_scaffold_replacement(bool enginePark, bool edited)
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        using var factory = BuildFactory();
        var failed = await ReportExecutorRestartedAsync(factory);
        var path = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        const string original = TaskTransitionService.ResultScaffoldMarker + "\n# Status\n\n- Result: Delivery awaiting review.\n";
        File.WriteAllText(Path.Combine(path, "status.md"), original);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        if (enginePark)
        {
            var review = authority.GetReview(failed)!;
            var parked = await factory.Services.GetRequiredService<TaskTransitionService>().MoveAsync(
                TaskKey, TaskStates.Escalated, _watchPath, cause: "engine-decision",
                reason: "Review infrastructure requires a bounded retry or operator intervention.",
                authorityWrite: new AttemptWriteReference(failed, review.LastFence, review.AuthorityEpoch, "engine-review-park"),
                expectedSourceState: TaskStates.AutoReview, suppressProductExecution: true,
                transitionDetail: nameof(TransitionAction.Escalate));
            Assert.Equal(MoveJobStatus.Success, parked.Status);
            factory.Services.GetRequiredService<ResultVersionStore>().Replace(
                parked.NewFolderPath!, TaskTransitionService.ResultScaffoldMarker + "\n# Status\n\n- Result: Parked.\n",
                ResultProducer.Scaffold(), TaskStates.Escalated, actor: TimelineActors.System);
        }
        else
        {
            _time.Advance(TimeSpan.FromMinutes(7));
            Assert.Equal(1, await factory.Services.GetRequiredService<AutoReviewStrandingWatchdog>().RunOnceAsync());
        }
        Assert.Contains(ReadTimeline(TaskStates.Escalated), entry =>
            entry.GetProperty("kind").GetString() == TimelineEventKinds.ResultReplaced
            && entry.GetProperty("summary").GetString()!.StartsWith("Result replaced by scaffold", StringComparison.Ordinal));

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        if (edited)
        {
            var scanner = factory.Services.GetRequiredService<TaskScannerService>();
            var parkedFolder = Path.Combine(_watchPath, TaskStates.Escalated, TaskKey);
            Assert.True(TaskJsonFile.UpdateField(parkedFolder, "title", "Edited after the park",
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
            scanner.PublishCoreFromKnownFolder(parkedFolder);
        }
        var response = await http.PostAsync($"/api/tasks/{TaskKey}/review/retry", null);
        if (edited)
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("card-changed-since-park", await response.Content.ReadAsStringAsync());
            return;
        }

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var retried = authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.NotEqual(failed, retried.AttemptId);
        Assert.Equal(ResultSha, retried.Subject.ExpectedResultSha);
    }

    [Fact]
    public async Task Retry_that_no_tick_fires_within_the_threshold_no_longer_owns_the_card()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        using var factory = BuildFactory();
        var failed = await ReportExecutorRestartedAsync(factory);

        // The scheduler is down: the retry is overdue by more than the threshold.
        _time.Advance(TimeSpan.FromMinutes(32));
        var watchdog = factory.Services.GetRequiredService<AutoReviewStrandingWatchdog>();

        Assert.Equal(1, await watchdog.RunOnceAsync());
        Assert.Contains(factory.Services.GetRequiredService<StallInterventionStore>().All(),
            record => record.Action == AutoReviewStrandingAction.Escalate.ToString());
        Assert.True(factory.Services.GetRequiredService<AttemptAuthorityService>()
            .HasScheduledReviewInfrastructureRetry(failed));
    }

    /// <summary>
    /// AGT-3848 (AGT-3648 finding S6-F2): the retry came due and no scheduler
    /// tick started it. The card said "Automatic retry 1 of 2 at 11:37 PM" past
    /// 11:37, and with the default 30 minute threshold it would have kept that
    /// promise for more than 30 minutes. It now reads overdue, names the park
    /// time, and the watchdog parks it by that time.
    /// </summary>
    [Fact]
    public async Task Overdue_retry_reads_overdue_on_the_card_and_parks_by_the_named_time()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        using var factory = BuildFactory();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var failed = await ReportExecutorRestartedAsync(factory);
        var dueAt = _time.GetUtcNow().UtcDateTime - authority.ScheduledReviewInfrastructureRetryOverdue(failed)!.Value;
        var watchdog = factory.Services.GetRequiredService<AutoReviewStrandingWatchdog>();

        // The scheduler is disabled: no tick ever fires the retry. 67 seconds
        // past the due time, as in the playthrough.
        _time.Advance(dueAt - _time.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(67));
        var retry = LiveQueue(factory).Retry!;
        Assert.Equal(dueAt, retry.DueAt);
        var parkAt = retry.ParkAt!.Value;
        Assert.InRange(parkAt - dueAt, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(90));
        Assert.Contains($"overdue since {dueAt:yyyy-MM-dd HH:mm:ss}Z", LiveQueue(factory).Reason);
        Assert.Equal(0, await watchdog.RunOnceAsync());

        // Inside the overdue limit the card stays in Auto Review.
        _time.Advance(dueAt + TimeSpan.FromMinutes(5) - _time.GetUtcNow().UtcDateTime);
        Assert.Equal(0, await watchdog.RunOnceAsync());
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey)));

        // The next watchdog tick is before the named park time and parks the card.
        _time.Advance(AutoReviewStrandingWatchdog.Interval);
        Assert.True(_time.GetUtcNow().UtcDateTime <= parkAt);
        Assert.Equal(1, await watchdog.RunOnceAsync());
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, TaskKey)));
        var record = Assert.Single(factory.Services.GetRequiredService<StallInterventionStore>().All());
        Assert.Equal(AutoReviewStrandingAction.Escalate.ToString(), record.Action);
        Assert.Contains("minutes overdue", record.Done, StringComparison.Ordinal);
        Assert.DoesNotContain("retry limit reached", record.Done, StringComparison.Ordinal);
        Assert.Contains("retry 1 of 2", record.Done, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{dueAt:yyyy-MM-dd HH:mm:ss} UTC", record.Done, StringComparison.Ordinal);
        Assert.Contains("retry scheduler did not start it", record.Done, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("scheduled retry", record.Why, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no running step, review, scheduled retry", record.Why, StringComparison.OrdinalIgnoreCase);
        var parked = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.Contains("retry scheduler did not start it", parked.ParkedBlocker!.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("retry limit reached", parked.ParkedBlocker.Reason, StringComparison.OrdinalIgnoreCase);

        var undone = await watchdog.UndoParkAsync(record.Id, "operator");
        Assert.True(undone.Undone, undone.Message);
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await watchdog.RunOnceAsync());
        var restored = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, restored.State);
        Assert.Null(restored.ParkedBlocker);
        Assert.Single(factory.Services.GetRequiredService<StallInterventionStore>().All());
    }

    [Fact]
    public async Task Undo_of_an_overdue_retry_explains_recovery_and_does_not_repark_within_a_threshold()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        using var factory = BuildFactory();
        await ReportExecutorRestartedAsync(factory);
        _time.Advance(TimeSpan.FromMinutes(7));
        var watchdog = factory.Services.GetRequiredService<AutoReviewStrandingWatchdog>();
        var records = factory.Services.GetRequiredService<StallInterventionStore>();
        Assert.Equal(1, await watchdog.RunOnceAsync());
        var park = Assert.Single(records.All());
        Assert.Contains("Retry review", park.Undo);
        var threshold = AutoReviewStrandingWatchdog.Threshold(factory.Services.GetRequiredService<IConfiguration>());
        Assert.Contains($"after {threshold.TotalMinutes:0} minutes", park.Undo);
        Assert.True((await watchdog.UndoParkAsync(park.Id, "operator")).Undone);
        Assert.Equal(0, await watchdog.RunOnceAsync());
        _time.Advance(threshold);
        Assert.Equal(0, await watchdog.RunOnceAsync());
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey)));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await watchdog.RunOnceAsync());
        var repark = records.All().OrderBy(record => record.DecidedAtUtc).Last();
        Assert.Equal(park.OwnerLostAtUtc, repark.OwnerLostAtUtc);
        var ownerlessMinutes = (_time.GetUtcNow().UtcDateTime - park.OwnerLostAtUtc!.Value).TotalMinutes;
        Assert.Contains($"no active owner for {ownerlessMinutes:0} minutes",
            factory.Services.GetRequiredService<TaskScannerService>()
                .FindJob(TaskKey, _watchPath)!.ParkedBlocker!.Reason);
    }

    private TaskLiveQueue LiveQueue(WebApplicationFactory<Program> factory)
    {
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        return factory.Services.GetRequiredService<TaskLiveStatusProjection>().BuildLookup([card])[card.TaskKey].Queue!;
    }

    [Fact]
    public async Task Scheduler_names_the_lane_on_the_card_when_it_drops_a_retry()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var failed = await ReportExecutorRestartedAsync(factory);
        // The card leaves Auto Review inside the backoff, as the watchdog's
        // escalation did in the incident.
        var escalated = await factory.Services.GetRequiredService<HumanReviewEscalation>().EscalateAsync(
            TaskKey, _watchPath, ProjectName, HumanReviewEscalationCategories.Environmental,
            "Escalated inside the retry backoff.", expectedSourceState: TaskStates.AutoReview);
        Assert.Equal(MoveJobStatus.Success, escalated.Status);

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().RunOnce());

        Assert.False(authority.HasScheduledReviewInfrastructureRetry(failed));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, card.State);
        var dropped = Assert.Single(ReadTimelineAt(card.FolderPath),
            entry => entry.GetProperty("kind").GetString() == TimelineEventKinds.ReviewInfrastructureRetryDropped);
        var details = dropped.GetProperty("details");
        Assert.Equal(failed, details.GetProperty("attemptId").GetString());
        Assert.Equal("card-left-auto-review", details.GetProperty("reason").GetString());
        Assert.Equal(TaskStates.Escalated, details.GetProperty("lane").GetString());
        Assert.Contains($"1/{AttemptAuthorityService.ReviewInfrastructureRetryBudget} dropped",
            dropped.GetProperty("summary").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Future_repository_fields_survive_settings_replan_and_legacy_handout(bool settingsWrite)
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        ReviewRepositoryCompatibilityFixture.Write(_watchPath, "nextField");
        Directory.CreateDirectory(Path.Combine(_watchPath, ".git"));
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var projects = factory.Services.GetRequiredService<AgentStudio.Registry.ProjectRegistry>();
        projects.SetRepositoryPath(projects.FindByIdOrDisplayName(ProjectName)!.Id, _watchPath);
        var attempt = SeedReviewAttempt(factory.Services);
        if (settingsWrite)
        {
            await RegisterReviewerAsync(http, RunnerId, Instance, "review-host",
                new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt6Sol), "model-acceptance", "ready"));
            using var savedFinder = await http.PutAsJsonAsync($"/api/projects/{ProjectName}/pipeline-step",
                new SetPipelineStepRequest { StepId = "aspect-code-quality", CliType = CliTypes.Codex, Model = ModelIds.Gpt6Sol });
            Assert.True(savedFinder.IsSuccessStatusCode, await savedFinder.Content.ReadAsStringAsync());
            var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
            ReviewRepositoryCompatibilityFixture.AssertRead(authority.GetReview(attempt)!.Subject.Plan!, "nextField");

            using var saved = await http.PutAsJsonAsync($"/api/projects/{ProjectName}/pipeline-step",
                new SetPipelineStepRequest
                {
                    StepId = Contract.ReviewFindingVerificationPolicy.StepId, Enabled = true,
                    CliType = CliTypes.Codex, Model = ModelIds.Gpt6Sol,
                });
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            var plan = authority.GetReview(attempt)!.Subject.Plan!;
            ReviewRepositoryCompatibilityFixture.AssertRead(plan, "nextField");
            var finder = Assert.Single(plan.Commands, command => command.Aspect == "code-quality");
            Assert.Equal(ModelIds.Gpt6Sol, finder.Model);
            Assert.Equal(new Contract.ReviewFindingVerifierRoute(CliTypes.Codex, ModelIds.Gpt6Sol, "medium", true),
                finder.FindingVerifier);

            using var cleared = await http.PutAsJsonAsync($"/api/projects/{ProjectName}/pipeline-step",
                new SetPipelineStepRequest { StepId = Contract.ReviewFindingVerificationPolicy.StepId });
            Assert.True(cleared.IsSuccessStatusCode, await cleared.Content.ReadAsStringAsync());
            var reviewer = Assert.Single(authority.GetReview(attempt)!.Subject.Plan!.Commands,
                command => command.Aspect == "code-quality");
            Assert.Equal(ModelIds.Gpt6Sol, reviewer.Model);
            Assert.Null(reviewer.FindingVerifier);
        }
        else
        {
            await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
            var claimed = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
                new Contract.ReviewClaimRequest(RunnerId, Instance));
            claimed.EnsureSuccessStatusCode();
            var result = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
            Assert.Equal(attempt, result.Attempt?.AttemptId);
            ReviewRepositoryCompatibilityFixture.AssertRead(result.Subject!.Plan, "nextField");
        }
    }

    [Fact]
    public async Task Handout_plan_failure_releases_the_claim_immediately()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var attempt = SeedReviewAttempt(factory.Services);
        OversizeBrief();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
        var response = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, Instance));
        response.EnsureSuccessStatusCode();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var review = authority.GetReview(attempt)!;
        Assert.Equal(AttemptLifecycleState.Pending, review.State);
        Assert.Null(review.Lease);
        Assert.Contains("prompt.md", authority.DeferredPlanFailure(attempt)!.Reason);
        Assert.Contains("review-plan-unavailable", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// AGT-4655 (research AGT-4644: one attempt claimed 656 times in 51 minutes
    /// and never settled): after three identical hand-out failures the attempt
    /// is held with a typed cause. The fourth poll claims nothing and names the
    /// hold, and the scheduler parks the card with that cause.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Fourth_poll_reports_the_handout_hold_with_only_handout_failures_counted(int preparationFailures)
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var attempt = SeedReviewAttempt(factory.Services);
        OversizeBrief();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        for (var failure = 0; failure < preparationFailures; failure++)
        {
            var recorded = authority.RecordPlanFailure(attempt, "plan preparation failed")!;
            Assert.Equal(ReviewPlanFailure.PreparationStage, recorded.Stage);
            Assert.Equal(failure + 1, recorded.Count);
            _time.Advance(TimeSpan.FromMinutes(10));
        }

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");

        var responses = new List<Contract.ReviewClaimResponse>();
        for (var poll = 0; poll < 4; poll++)
        {
            using var response = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
                new Contract.ReviewClaimRequest(RunnerId, Instance));
            response.EnsureSuccessStatusCode();
            responses.Add((await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!);
            _time.Advance(TimeSpan.FromMinutes(10));
        }

        Assert.All(responses, item => Assert.NotEqual("claimed", item.Status));
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        var timeline = factory.Services.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath);
        Assert.Equal(3, timeline.Count(item => item.Kind == TimelineEventKinds.ReviewAttemptClaimed && item.RunId == attempt));
        var held = authority.PlanFailure(attempt)!;
        Assert.Null(held.RetryAtUtc);
        Assert.Equal(3, held.Count);
        Assert.Equal(ReviewPlanFailure.HandOutStage, held.Stage);
        Assert.Equal("review-plan-unavailable", responses[3].Reason);
        Assert.Contains("failed 3 times", responses[3].Message);
        Assert.Contains(ReviewPlanFailure.HandOutStage, responses[3].Message);
        Assert.Contains("prompt.md", responses[3].Message);
        Assert.Null(authority.GetReview(attempt)!.Lease);

        factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().RunOnce();
        var parked = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Contains(ReviewPlanFailure.HandOutStage, parked.ParkedBlocker!.Reason);
    }

    [Fact]
    public async Task Claim_polls_reuse_the_recorded_plan_failure_until_preparation_is_due()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var attempt = SeedReviewAttempt(factory.Services);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var logs = TaskPaths.LogsDir(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey));
        Directory.CreateDirectory(logs);
        var ledger = Path.Combine(logs, "review-plan-skew-allowance.json");
        File.WriteAllText(ledger, "{");

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
        async Task<Contract.ReviewClaimResponse> PollClaim()
        {
            using var response = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
                new Contract.ReviewClaimRequest(RunnerId, Instance));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        }

        var first = await PollClaim();
        Assert.Equal("review-plan-unavailable", first.Reason);
        var failure = authority.DeferredPlanFailure(attempt)!;
        Assert.Equal(_time.GetUtcNow().AddMinutes(1).UtcDateTime, failure.RetryAtUtc);
        Assert.Contains(failure.Reason, first.Message);

        // This produces a different read error, which must remain unobserved until the retry.
        File.WriteAllText(ledger, "null");
        var deferred = await PollClaim();
        Assert.Equal(first.Reason, deferred.Reason);
        Assert.Equal(first.Message, deferred.Message);
        Assert.Equal(failure, authority.PlanFailure(attempt));

        _time.Advance(TimeSpan.FromMinutes(1));
        var retried = await PollClaim();
        Assert.Equal("review-plan-unavailable", retried.Reason);
        Assert.Contains("Review plan skew allowance is unreadable.", retried.Message);
        Assert.Equal(_time.GetUtcNow().AddMinutes(3).UtcDateTime, authority.PlanFailure(attempt)?.RetryAtUtc);
        Assert.Null(authority.GetReview(attempt)!.Lease);
    }

    [Fact]
    public async Task Deterministic_successor_plan_failure_backs_off_then_parks_once()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var attempt = await ReportExecutorRestartedAsync(factory);
        OversizeBrief();
        var scheduler = factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        _time.Advance(TimeSpan.FromMinutes(1));
        foreach (var delay in new[] { 1, 3 })
        {
            Assert.Equal(0, scheduler.RunOnce());
            var scheduled = Assert.Single(authority.ScheduledReviewInfrastructureRetries());
            Assert.Equal(_time.GetUtcNow().AddMinutes(delay).UtcDateTime, scheduled.DueAtUtc);
            Assert.Contains("prompt.md", scheduled.Reason);
            Assert.Equal(0, scheduler.RunOnce());
            _time.Advance(TimeSpan.FromMinutes(delay));
        }
        Assert.Equal(0, scheduler.RunOnce());
        Assert.Equal(0, scheduler.RunOnce());
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Contains("prompt.md", card.ParkedBlocker!.Reason);
        Assert.False(authority.HasScheduledReviewInfrastructureRetry(attempt));
    }

    [Fact]
    public void Missing_review_plan_retries_survive_server_restart()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime.AddHours(-2));
        string run;
        using (var first = BuildFactory())
        {
            run = SeedReviewAttempt(first.Services, runOnly: true);
            OversizeBrief();
            Assert.Equal(0, first.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().RunOnce());
        }
        using var restart = BuildFactory();
        var authority = restart.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(_time.GetUtcNow().AddMinutes(1).UtcDateTime, authority.PlanFailure(run)?.RetryAtUtc);
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey, "prompt.md"), "Corrected brief.");
        var scheduler = restart.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>();
        Assert.Equal(0, scheduler.RunOnce());
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, scheduler.RunOnce());
        Assert.Equal(0, scheduler.RunOnce());
        Assert.Equal(run, authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!.SourceRunAttemptId);
    }

    [Fact]
    public void Successful_replan_between_exhaustion_and_parking_keeps_the_card_in_auto_review()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory();
        var attempt = SeedReviewAttempt(factory.Services);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var failure = authority.RecordPlanFailure(attempt, "invalid plan")!;
        while (failure.RetryAtUtc is { } due)
        {
            _time.SetUtcNow(due);
            failure = authority.RecordPlanFailure(attempt, "invalid plan")!;
        }
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.True(authority.ReplanPendingReview(attempt, new Contract.ReviewPlanDto([], [])).Accepted);
        factory.Services.GetRequiredService<ReviewInfrastructureRetryScheduler>().ParkPlanFailure(card, attempt, failure);
        var current = factory.Services.GetRequiredService<TaskScannerService>().FindJob(TaskKey, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, current.State);
        Assert.Null(current.ParkedBlocker);
        Assert.Equal("Result: pending.", File.ReadAllText(Path.Combine(current.FolderPath, "status.md")));
    }

    [Fact]
    public async Task Bound_reviewer_skips_foreign_plan_preparation_and_queue_diagnostics()
    {
        SeedTask(TaskStates.AutoReview, _time.GetUtcNow().UtcDateTime);
        using var factory = BuildFactory(networked: true);
        var plan = new Contract.ReviewPlanDto([], [], PrivateRepository: true);
        var attempt = SeedReviewAttempt(factory.Services, plan: plan);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey);
        Directory.CreateDirectory(TaskPaths.LogsDir(folder));
        File.WriteAllText(Path.Combine(TaskPaths.LogsDir(folder), "review-plan-skew-allowance.json"), "{");

        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new("restricted", RunnerScopes.Minimum, null, null, ["other-project"])).Code);
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        http.DefaultRequestHeaders.Authorization = new("Bearer", runner.Secret);
        await RegisterReviewerAsync(http, runner.Runner.Id, Instance, "review-host");
        var response = await http.PostAsJsonAsync($"/api/v1/runners/{runner.Runner.Id}/review-claims",
            new Contract.ReviewClaimRequest(runner.Runner.Id, Instance));
        response.EnsureSuccessStatusCode();
        var empty = (await response.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        Assert.Equal(Contract.ReviewClaimEmptyReasons.QueueEmpty, empty.Reason);
        Assert.DoesNotContain(attempt, await response.Content.ReadAsStringAsync());
        Assert.Null(factory.Services.GetRequiredService<AttemptAuthorityService>().PlanFailure(attempt));
    }

    private void OversizeBrief()
    {
        using var stream = File.OpenWrite(Path.Combine(_watchPath, TaskStates.AutoReview, TaskKey, "prompt.md"));
        stream.SetLength(RemoteReviewPlanBuilder.ReviewBrief.SourceBytes + 1);
    }

    /// <summary>Claims the seeded review and reports the review host's restart loss.</summary>
    private async Task<string> ReportExecutorRestartedAsync(WebApplicationFactory<Program> factory,
        string classification = "ExecutorRestarted", string taskKey = TaskKey, Contract.ReviewPlanDto? plan = null)
    {
        SeedReviewAttempt(factory.Services, taskKey, plan: plan);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        await RegisterReviewerAsync(http, RunnerId, Instance, "review-host");
        var claimed = await http.PostAsJsonAsync($"/api/v1/runners/{RunnerId}/review-claims",
            new Contract.ReviewClaimRequest(RunnerId, Instance, 120));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        Assert.True(claim.Status == "claimed", claim.Message ?? claim.Reason);

        var request = ExecutorRestartedReport(claim) with { FailureClassification = classification };
        if (classification == Contract.ReviewCheckoutReadPolicy.FailureClassification)
        {
            var command = claim.Subject!.Plan.Commands
                .FirstOrDefault(item => item.Aspect == "code-quality");
            request = request with
            {
                Summary = "The reviewer could not read the checkout on host 'review-host': bwrap: Operation not permitted",
                Commands = [new Contract.ReviewCommandEvidenceDto(
                    command?.StepId ?? "code-quality", "code-quality", command?.FileName ?? "codex",
                    command?.Arguments ?? [],
                    claim.Subject.ExpectedResultSha, request.Workspace.ActualHead, request.Workspace.TreeHash,
                    _time.GetUtcNow().UtcDateTime, _time.GetUtcNow().UtcDateTime, 127, null,
                    new string('a', 64), new string('b', 64),
                    ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, LibraryStep: command?.LibraryStep)],
            };
        }
        using var reported = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt!.AttemptId}/report", request);
        Assert.True(reported.IsSuccessStatusCode, await reported.Content.ReadAsStringAsync());
        var report = (await reported.Content.ReadFromJsonAsync<Contract.ReviewReportDto>())!;
        Assert.Equal(classification, report.FailureClassification);
        Assert.True(report.RetryScheduled, report.Summary);
        Assert.Equal(TaskStates.AutoReview, report.TaskState);
        return claim.Attempt.AttemptId;
    }

    private async Task RegisterReviewerAsync(HttpClient http, string runner, string instance, string host,
        params Contract.AdvertisedCapabilityDto[] additionalCapabilities)
    {
        (await http.PutAsJsonAsync($"/api/v1/runners/{runner}",
            new Contract.RegisterRunnerRequest(runner, host, instance, "1.0.0",
                Contract.TaskServerProtocol.Current, ReviewExecutorCapabilities))).EnsureSuccessStatusCode();
        (await http.PutAsJsonAsync($"/api/v1/runners/{runner}/capabilities", new Contract.CapabilityAdvertisementRequest(
            runner, instance, Contract.CapabilityProtocol.CurrentSchemaVersion,
            _time.GetUtcNow().UtcDateTime, 300, ++_advertisementGeneration,
            [new(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready"), .. additionalCapabilities])))
            .EnsureSuccessStatusCode();
    }

    private long _advertisementGeneration;

    private static Contract.ReviewReportRequest ExecutorRestartedReport(Contract.ReviewClaimResponse claim)
        => new(
            RunnerId,
            Instance,
            claim.Lease!.LeaseId,
            claim.Lease.Fence,
            "review-executor-restarted",
            "ReviewInfra",
            "ExecutorRestarted",
            "The review host restarted; no persisted review process identity. "
            + "Lost work extent: 0 of 0 review commands completed.",
            new Contract.ReviewWorkspaceProofDto(
                claim.Subject!.RepositoryId,
                claim.Subject.ExpectedResultSha,
                claim.Subject.ExpectedResultSha,
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                false,
                false,
                new string('c', 64),
                claim.Lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                RunnerId,
                Instance,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [],
            claim.Lease.AuthorityEpoch);

    private static Contract.ReviewPlanDto Plan(string provider, bool? requiresCheckoutReads) => Contract.ReviewLibraryStepPolicy.Seal(
        new Contract.ReviewPlanDto(
            [new("aspect-code-quality", "code-quality", provider, [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                CliType: provider,
                Model: provider == CliTypes.Codex ? ModelIds.Gpt62Sol : ModelIds.ClaudeSonnet5,
                ThinkingLevel: provider == CliTypes.Codex ? "medium" : "high",
                RequiresCheckoutReads: requiresCheckoutReads)],
            ["code-quality"], LibraryVersion: 1), ResultSha);

    private string SeedReviewAttempt(IServiceProvider services, string taskKey = TaskKey,
        Contract.ReviewPlanDto? plan = null, bool runOnly = false)
    {
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(RepositoryUrl)!;
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var run = SeedCompletedRun(authority, taskKey, ResultSha);
        if (runOnly) return run.AttemptId;
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, repositoryId, ResultSha, run.AttemptId, "requirements", "policy", [],
            "seed-review-attempt", RepositoryUrl: RepositoryUrl, Plan: plan));
        Assert.True(created.Accepted);
        return created.ReviewAttempt!.AttemptId;
    }

    private static RunAttemptDto SeedCompletedRun(AttemptAuthorityService authority, string taskKey,
        string resultSha, string keySuffix = "")
    {
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(RepositoryUrl)!;
        var run = authority.AcquireRun(taskKey, repositoryId, null, "coding-runner", "coding-host", 120,
            "seed-review-run" + keySuffix).RunAttempt!;
        Assert.True(authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch,
                "seed-review-completion" + keySuffix),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(
                repositoryId, run.AttemptId, "4136f00d4136f00d4136f00d4136f00d4136f00d", resultSha,
                "refs/heads/agent-studio/results/stranded-retry" + keySuffix, null, new string('a', 64),
                RepositoryUrl: RepositoryUrl),
        }).Accepted);
        return run;
    }

    private void SeedTask(string state, DateTime enteredLaneAt, string taskKey = TaskKey)
    {
        var folder = Path.Combine(_watchPath, state, taskKey);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = taskKey,
            ["key"] = taskKey,
            ["title"] = "Review host restarted",
            ["state"] = state,
            ["order"] = 1,
            ["agent"] = "claude",
            ["kind"] = TaskKinds.Task,
            ["enteredLaneAt"] = enteredLaneAt,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Build and verify.");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
    }

    private List<JsonElement> ReadTimeline(string state)
        => ReadTimelineAt(Path.Combine(_watchPath, state, TaskKey));

    private static List<JsonElement> ReadTimelineAt(string folder)
    {
        var path = Path.Combine(folder, "logs", "timeline.jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    private WebApplicationFactory<Program> BuildFactory(int? readerVersion = null, PlanReadLog? readLog = null,
        bool networked = false) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["Security:Profile"] = networked ? "networked" : "local",
                        ["AllowedHosts"] = networked ? "studio.test" : "*",
                        ["WatchPaths:0:Name"] = ProjectName,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                        ["Runner:ReviewInfrastructureRetry:Enabled"] = "false",
                    }));
                builder.ConfigureTestServices(services =>
                {
                    // The fixture drives the watchdog and the scheduler tick by
                    // tick; no periodic worker may act between two ticks.
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton<TimeProvider>(_time);
                    if (readerVersion is { } version && readLog is not null)
                    {
                        services.AddSingleton<ILogger<RemoteReviewPlanBuilder>>(readLog);
                        services.RemoveAll<RemoteReviewPlanBuilder>();
                        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<RemoteReviewPlanBuilder>(provider, version));
                    }
                    services.RemoveAll<AttemptAuthorityService>();
                    services.AddSingleton(provider => new AttemptAuthorityService(
                        provider.GetRequiredService<IConfiguration>(),
                        provider.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                        () => _time.GetUtcNow().UtcDateTime,
                        provider.GetRequiredService<IAtomicJsonFileWriter>()));
                });
            });
}
