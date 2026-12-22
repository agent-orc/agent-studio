using AgentStudio.DecisionRecords;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Bus;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.Host;
using AgentStudio.Magazine;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The team member routes under <c>/api/workspaces/{id}/team-members</c> in the
/// networked profile (team member team PT-1): activation without a step-up answers
/// <c>403 step-up-required</c>; after <c>POST /api/auth/step-up</c> it records
/// the descriptor revision, digest and shadow state; pause and deactivation
/// need no step-up; every change is in the IAM audit. The base class holds the
/// shared host, Owner session and workspace fixtures; the tests live in four
/// derived TeamMemberEndpoints*Tests classes that run side by side (AGT-5343).
/// </summary>
public abstract partial class TeamMemberEndpointsTests : IDisposable
{
    private protected const string Password = "correct horse battery staple!";
    private protected readonly string _workspace = Path.Combine(Path.GetTempPath(), "team-member-endpoints-" + Guid.NewGuid().ToString("N"));
    private protected readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero));
    private protected string _ownerTotpSecret = string.Empty;
}

/// <summary>Scheduled occurrences, host claims, fleet recovery and activation (AGT-5343 split).</summary>
public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Scheduled_report_keeps_its_quota_wait_and_publishes_one_metered_completion(
        bool interruptReport, bool interruptProjectBus)
    {
        const string teamMemberId = "cost-controller";
        const string title = "Workspace quota had room again";
        const string finding = "The raised workspace limit restored report admission.";
        const string laterTitle = "Workspace quota tightened again";
        const string laterFinding = "The workspace reopened the quota investigation.";
        const long usedTokens = 150;
        const int originalFloor = 65;
        const int laterFloor = 95;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        TeamMemberLeaseCompletion completion;
        string workspaceId;
        string projectName;
        string path;
        string stubId;
        string? publishedId = null;
        DateTime due;
        string source;
        int originalImportance;
        using (var factory = BuildFactory())
        {
            var services = factory.Services;
            workspaceId = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
            var project = RegisterAlpha(factory);
            projectName = project.DisplayName;
            path = $"/api/workspaces/{workspaceId}/team-members";
            using (var owner = await OwnerClientAsync(factory))
            {
                await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
                await ReadOk(owner.PostAsJsonAsync($"{path}/{teamMemberId}/activate", new { }));
            }
            due = _clock.GetUtcNow().UtcDateTime.Date.AddDays(8).AddHours(6).AddMinutes(45);
            _clock.SetUtcNow(due.AddMinutes(-3));
            using var renewedOwner = await OwnerClientAsync(factory);
            await ReadOk(renewedOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(renewedOwner.PostAsJsonAsync($"{path}/renew-grants", new { }));

            var activation = services.GetRequiredService<TeamMemberActivationStore>().List(workspaceId).TeamMembers
                .Single(entry => entry.Id == teamMemberId).Activation!;
            Assert.Equal(TeamMemberStates.Active, activation.State);
            var security = services.GetRequiredService<AccessSecurityStore>();
            var runner = security.EnrollRunner(security.CreateEnrollment(
                new RunnerEnrollmentRequest("team-member-report-runner", [RunnerScopes.Claim, RunnerScopes.Completion], null, null)).Code);
            var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
            var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
            var quota = services.GetRequiredService<WorkspaceQuotaService>();
            _clock.SetUtcNow(due);
            const string instanceId = "report-instance";
            var runnerId = runner.Runner.Id;
            var clients = services.GetRequiredService<ClientIdentityStore>();
            clients.EnsureEnrolledRunner(runnerId, "team-member-report-runner");
            clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
            var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
            registry.Register(runnerId, new RegisterRunnerRequest("team-member-report-runner", "report-host", instanceId,
                "test", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
            registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
                runnerId, instanceId, CapabilityProtocol.CurrentSchemaVersion, due, 180, 1,
                [
                    new(CapabilityProtocol.CliExecution("claude"), "cli-execution", Version: "2.1.293"),
                    new(CapabilityProtocol.ModelAcceptance("claude", ClaudeCliRelease.Haiku55),
                        "model-acceptance", "ready", CredentialGeneration: "login-1",
                        CredentialObservedAt: due, ProbeSequence: 1),
                ]));
            services.GetRequiredService<ModelSelectionPolicyStore>().SetConsumer(SelectionConsumers.TeamMember,
                new ConsumerModelPolicy(Category: "Light"));
            services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
                CliTypes.Claude, new string('a', 64), "report-host", due, "2.1.293", "Max",
                [new HostQuotaWindowDto("Weekly", 10, due.AddDays(1), null)], null));
            await services.GetRequiredService<AgentMessageBusStore>().AppendAsync(_workspace, new AgentMessage
            {
                Id = Guid.CreateVersion7().ToString("N"), CreatedAt = due.AddMinutes(-5),
                ParticipantId = "agent:codex", Role = "evidence", Kind = "token-usage",
                Project = projectName, Tokens = new AgentMessageTokens(Input: 80_000, Output: 0, Model: "claude-sonnet-4-5"),
            });
            quota.SetLimits(workspaceId, null, new QuotaLimits(100_000, null, null));

            var unreadAt = due.AddMinutes(-1);
            var events = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.TeamMemberId] = [new(unreadAt, "quota.warning", "quota-event-test", Project: projectName)],
            };

            TeamMemberOccurrenceReceipt Sweep(string quotaStatus)
            {
                var snapshot = quota.Snapshot(workspaceId);
                Assert.Equal(quotaStatus, snapshot.Status);
                return Assert.Single(scheduling.Sweep(workspaceId, _clock.GetUtcNow().UtcDateTime,
                    snapshot.Limits?.ModelTokensPerWeek, [activation], events, _ =>
                        new TeamMemberAdmissionFacts(snapshot.Status, snapshot.MeterComplete,
                            [runner.Runner.Id], security.HasLiveTeamMemberGrant(workspaceId, teamMemberId))));
            }

            var wait = Sweep(WorkspaceQuotaPolicy.Warning);
            Assert.Equal((TeamMemberOccurrenceStates.Waiting, "workspace-quota-warning", due),
                (wait.State, wait.Reason, wait.WindowEndUtc));
            await occurrences.PublishRefusalsAsync([wait], due, default);
            var stub = Assert.Single(await ReadReportsAsync(renewedOwner, path));
            stubId = stub.Id;
            Assert.Equal(("stub", "workspace-quota-warning", 0L, 0),
                (stub.State, stub.Reason, stub.TokensUsed, stub.SessionsUsed));
            await ReadOk(renewedOwner.PostAsJsonAsync($"{path}/reports/{stubId}/rating", new { rating = "not-useful" }));

            const string rejection = "The quota calendar already covers this proposal.";
            var proposal = services.GetRequiredService<TeamMemberItemStore>().Upsert(workspaceId,
                teamMemberId, teamMemberId, "earlier-run", new(TeamMemberItemKinds.Proposal, "Add a quota calendar",
                    "Publish a second quota calendar.", projectName, [], 2, 2, .5, "quota-calendar"), 0, due);
            await ReadOk(renewedOwner.PostAsJsonAsync($"{path}/items/{proposal.Id}/decision",
                new TeamMemberItemDecision("rejected", rejection)));
            var decision = Assert.Single((await renewedOwner.GetFromJsonAsync<TeamMemberDecisionV1[]>(
                $"{path}/instances/{activation.InstanceId}/decisions"))!);
            Assert.Equal((proposal.Id, "rejected", rejection),
                (decision.Id, decision.OwnerDecision!.Outcome, decision.OwnerDecision.Reason));
            Assert.False(string.IsNullOrWhiteSpace(decision.OwnerDecision.Actor));
            var shared = Assert.Single(services.GetRequiredService<StudioDecisionStore>()
                .List("team-member", activation.InstanceId!));
            Assert.Equal((decision.DecisionId, "rejected"), (shared.Id, shared.Choice));
            Assert.Equal(decision.DecisionId, services.GetRequiredService<TeamMemberItemStore>()
                .Find(workspaceId, proposal.Id)!.DecisionId);

            _clock.Advance(TimeSpan.FromMinutes(1));
            quota.SetLimits(workspaceId, null, new QuotaLimits(1_000_000, null, null));
            var admitted = Sweep(WorkspaceQuotaPolicy.Ok);
            Assert.Equal((wait.Key, TeamMemberOccurrenceStates.Admitted), (admitted.Key, admitted.State));
            var lease = await occurrences.ClaimAsync(new TeamMemberLeaseClaimRequest(runnerId, instanceId),
                _clock.GetUtcNow().UtcDateTime, default);
            Assert.NotNull(lease);
            Assert.Equal(wait.Key, lease.Key);
            Assert.Contains("\"unreadEvents\":[{", lease.Prompt);
            Assert.Contains("\"type\":\"quota.warning\",\"ref\":\"quota-event-test\"", lease.Prompt);
            Assert.Contains($"\"decisions\":[{{\"id\":\"{proposal.Id}\"", lease.Prompt);
            Assert.Contains($"\"state\":\"rejected\",\"reason\":\"{rejection}\"", lease.Prompt);
            source = $"quota:workspace:{quota.Snapshot(workspaceId).WeekStartUtc:yyyyMMdd}";
            Assert.Contains(source, lease.Prompt);
            // Card authors receive the card-writing guide once, ahead of the grounds JSON (AGT-4726).
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(lease.Prompt, "### Writing a card"));
            Assert.Contains("\"summary\":null", lease.Prompt);
            var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.Finding, title, finding, projectName,
                [new TeamMemberEvidenceV1(source, true)], 5, 5, .7, "workspace-quota-recovered");
            completion = new TeamMemberLeaseCompletion(runner.Runner.Id, workspaceId, lease.Key, lease.ClaimToken,
                true, JsonSerializer.Serialize(CostResponse([draft], source) with { NextWakeAt = due.AddMinutes(10) }, json),
                100, 30, lease.Model, CacheReadTokens: 15, CacheWriteTokens: 5, UsageMetered: true);
            _clock.Advance(TimeSpan.FromMinutes(1));
            var now = _clock.GetUtcNow().UtcDateTime;
            var itemStore = services.GetRequiredService<TeamMemberItemStore>();
            // The occurrence inherits a floor that is higher than its own evidence floor.
            itemStore.Upsert(workspaceId, teamMemberId, lease.RoleId, "prior-occurrence",
                draft with { Title = "Earlier quota finding" }, originalFloor, now.AddSeconds(-1));
            if (interruptReport)
            {
                var file = Path.Combine(_workspace, ".metadata", "team-member-reports", workspaceId + ".json");
                File.Move(file, file + ".saved");
                Directory.CreateDirectory(file);
                try
                {
                    await Assert.ThrowsAnyAsync<IOException>(() => occurrences.CompleteAsync(completion, now, default));
                    Assert.Single(await ReadReportsAsync(renewedOwner, path));
                }
                finally
                {
                    Directory.Delete(file);
                    File.Move(file + ".saved", file);
                }
            }
            else if (interruptProjectBus)
            {
                var directory = AgentMessageBusPaths.ProjectDir(_workspace, projectName);
                Directory.Move(directory, directory + ".saved");
                File.WriteAllText(directory, "Block appending to the project bus.");
                try
                {
                    await Assert.ThrowsAnyAsync<IOException>(() => occurrences.CompleteAsync(completion, now, default));
                }
                finally
                {
                    File.Delete(directory);
                    Directory.Move(directory + ".saved", directory);
                }
                var busBeforeRestart = services.GetRequiredService<AgentMessageBusStore>();
                Assert.Empty(busBeforeRestart.Query(_workspace, projectName, new AgentMessageQuery(CorrelationId: lease.Key)));
                Assert.Single(await ReadReportsAsync(renewedOwner, path));
            }
            else
            {
                Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now, default));
                publishedId = Assert.Single(await ReadReportsAsync(renewedOwner, path), r => r.State == "published").Id;
            }

            var original = Assert.Single(itemStore.List(workspaceId), i => i.Title == title);
            Assert.Equal(originalFloor, original.Floor);
            originalImportance = original.Importance;
            if (interruptReport || interruptProjectBus)
            {
                var updated = itemStore.Upsert(workspaceId, teamMemberId, lease.RoleId, "later-occurrence",
                    draft with { Title = laterTitle, Body = laterFinding, Impact = 4,
                        Evidence = [new TeamMemberEvidenceV1("later-source", true)] }, laterFloor, now.AddMinutes(1),
                    replaySafe: true);
                Assert.Equal(original.Id, updated.Id);
                Assert.NotEqual(originalImportance, updated.Importance);
            }
        }

        using var restarted = BuildFactory(bootstrapOwner: false);
        var restartedServices = restarted.Services;
        var restartedOccurrences = restartedServices.GetRequiredService<TeamMemberOccurrenceService>();
        await restartedOccurrences.ResumeReportPublicationsAsync(default);
        var replay = completion with { InputTokens = 9_999 };
        Assert.All(await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            restartedOccurrences.CompleteAsync(replay, _clock.GetUtcNow().UtcDateTime, default))),
            outcome => Assert.Equal((true, null), outcome));

        using var reader = await OwnerClientAsync(restarted);
        var wake = (await ReadOk(reader.GetAsync($"{path}/{teamMemberId}/sheet"))).GetProperty("nextWake");
        Assert.Equal(("self-set", due.AddMinutes(32)),
            (wake.GetProperty("cause").GetString(), wake.GetProperty("atUtc").GetDateTime()));
        var reports = await ReadReportsAsync(reader, path);
        Assert.Equal(2, reports.Length);
        var prior = Assert.Single(reports, r => r.State == "stub");
        Assert.Equal((stubId, due, "workspace-quota-warning", 0L),
            (prior.Id, prior.PublishedAtUtc, prior.Reason, prior.TokensUsed));
        var published = Assert.Single(reports, r => r.State == "published");
        if (publishedId is not null) Assert.Equal(publishedId, published.Id);
        Assert.NotEqual(stubId, published.Id);
        Assert.Equal((completion.Key, "completed", usedTokens, 1),
            (published.OccurrenceKey, published.Reason, published.TokensUsed, published.SessionsUsed));
        var reportItem = Assert.Single(published.OpenItems);
        Assert.Equal((title, finding, originalImportance), (reportItem.Title, reportItem.Body, reportItem.Importance));
        Assert.Contains(source, published.SourcesRead);
        var memoryId = TeamMemberActivationStore.InstanceKey(workspaceId, teamMemberId);
        var runLog = (await reader.GetFromJsonAsync<TeamMemberLogPageV1>($"{path}/instances/{memoryId}/log"))!;
        Assert.Equal(["run-end", "run-start"], runLog.Entries.Select(row => row.Event.Kind));
        Assert.Contains(published.Id, runLog.Entries[0].Event.OutputIds);
        Assert.Contains(source, runLog.Entries[1].Event.SourceIds);
        Assert.Equal(100, runLog.Entries[0].Event.InputTokens);
        Assert.Empty(published.SourcesMissing);
        await ReadOk(reader.PostAsJsonAsync($"{path}/reports/{published.Id}/rating", new { rating = "useful" }));
        var ratings = (await reader.GetFromJsonAsync<TeamMemberReportRatingV1[]>($"{path}/reports/ratings"))!;
        Assert.Equal(2, ratings.Length);
        Assert.Contains(ratings, r => r.ReportId == stubId && r.Rating == "not-useful");
        Assert.Contains(ratings, r => r.ReportId == published.Id && r.Rating == "useful");

        var schedulingAfter = restartedServices.GetRequiredService<TeamMemberSchedulingService>();
        var receipt = Assert.Single(schedulingAfter.Receipts(workspaceId));
        Assert.Equal(("workspace-quota-warning", due),
            (Assert.Single(receipt.NoCalls).Reason, receipt.NoCalls[0].AtUtc));
        Assert.Equal((TeamMemberOccurrenceStates.Completed, projectName, teamMemberId, usedTokens, 15L, 5L),
            (receipt.State, receipt.Project, receipt.TeamMemberId, receipt.Tokens, receipt.CacheReadTokens, receipt.CacheWriteTokens));
        Assert.Empty(schedulingAfter.PendingReports(workspaceId));
        var usage = Assert.Single(restartedServices.GetRequiredService<ProjectTokenLedger>()
            .LoadFreshSnapshot(projectName, Path.Combine(_workspace, "projects", "alpha")).Entries,
            entry => entry.JobId == completion.Key);
        Assert.Equal("persona:" + teamMemberId, usage.ParticipantId);
        Assert.Equal((100, 30, 15, 5), (usage.TokenUsage!.InputTokens, usage.TokenUsage.OutputTokens,
            usage.TokenUsage.CacheReadTokens, usage.TokenUsage.CacheCreationTokens));
        var sheet = (await reader.GetFromJsonAsync<TeamMemberSheetV1>($"{path}/{teamMemberId}/sheet"))!;
        var lifetime = Assert.Single(sheet.Windows, window => window.Window == "lifetime");
        Assert.Equal((0, 1, usedTokens), (lifetime.Punctuality.Numerator,
            lifetime.Punctuality.Denominator, lifetime.Tokens));
        Assert.Equal((1, 1), (sheet.Value!.Useful, sheet.Value.NotUseful));

        var bus = restartedServices.GetRequiredService<AgentMessageBusStore>();
        var query = new AgentMessageQuery(CorrelationId: completion.Key);
        var messages = bus.Query(_workspace, null, query);
        Assert.Single(messages, m => m.Summary == "Team member stub report");
        Assert.Single(messages, m => m.Summary == "Team member occurrence completed");
        var advisory = Assert.Single(messages, m => m.Summary == "Team member published report");
        Assert.Equal(receipt.SessionId, advisory.CliSessionId);
        Assert.Equal(published.Id, advisory.Payload!.Value.GetProperty("id").GetString());
        Assert.Equal(usedTokens, advisory.Payload.Value.GetProperty("tokensUsed").GetInt64());
        var observation = Assert.Single(bus.Query(_workspace, projectName, query));
        Assert.Equal(("observation", title, receipt.SessionId), (observation.Kind, observation.Summary, observation.CliSessionId));
        var observedItem = observation.Payload!.Value.Deserialize<TeamMemberItemV1>(json)!;
        Assert.Equal((reportItem.ItemId, title, finding, originalImportance, originalFloor),
            (observedItem.Id, observedItem.Title, observedItem.Body, observedItem.Importance, observedItem.Floor));
        Assert.Equal(new TeamMemberEvidenceV1(source, true), Assert.Single(observedItem.Evidence));
        Assert.Equal(new[] { "prior-occurrence", completion.Key }, observedItem.History.Select(change => change.OccurrenceKey));

        var items = restartedServices.GetRequiredService<TeamMemberItemStore>().List(workspaceId);
        var current = Assert.Single(items, i => i.Id == reportItem.ItemId);
        Assert.Single(current.History, change => change.OccurrenceKey == completion.Key);
        if (interruptReport || interruptProjectBus)
        {
            Assert.Equal((laterTitle, laterFinding), (current.Title, current.Body));
            Assert.Equal("later-occurrence", current.History[^1].OccurrenceKey);
            Assert.Equal(laterFloor, current.Floor);
        }
        var issueDate = DateOnly.FromDateTime(due).AddDays(6);
        var issue = WeeklyIssueComposer.Compose(workspaceId, issueDate, false,
            items, reports, [new IssueTeamMember(teamMemberId, "Cost controller", teamMemberId)], null,
            TimeZoneInfo.Utc, [receipt]);
        Assert.Equal("1 team members reported · 2 items", issue.CoverageLine);
        Assert.Equal(2, issue.StrapTotal);
        Assert.Contains(issue.Colophon, line => line.Contains("workspace-quota-warning", StringComparison.Ordinal));
        Assert.Equal(usedTokens, issue.Trends.Sum(week => week.TokensUsed));
    }

    [Fact]
    public async Task Idle_runner_teamMember_claim_returns_no_content()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("team-member-idle-runner", [RunnerScopes.Claim], null, null)).Code);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);

        using var response = await client.PostAsJsonAsync("/api/runner/team-members/claim",
            new { runnerId = runner.Runner.Id });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_claims_due_cost_and_manual_teamMembers_before_the_waiting_card(bool busy)
    {
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 10, 6, 40, 0, TimeSpan.Zero));
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        foreach (var role in new[] { "cost-controller", "budget-steward" })
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/{role}/activate", new { }));
        }
        Assert.Equal(MoveJobStatus.Success, services.GetRequiredService<TaskStateMachine>()
            .MoveJob("alpha-card", TaskStates.Ready, project.StorageLocation).Status);
        var scanner = services.GetRequiredService<TaskScannerService>();
        Assert.Contains(scanner.GetResidentIdentityFacts(), card => card.Id == "alpha-card" && card.State == TaskStates.Ready);

        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 10, 6, 46, 0, TimeSpan.Zero));
        var now = _clock.GetUtcNow().UtcDateTime;
        var security = services.GetRequiredService<AccessSecurityStore>();
        const string host = "busy-host";
        var clients = services.GetRequiredService<ClientIdentityStore>();
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();

        (HttpClient Client, string RunnerId, string InstanceId) RegisterRunner(string name, bool hasCapacity)
        {
            var runner = security.EnrollRunner(security.CreateEnrollment(
                new RunnerEnrollmentRequest(name, [RunnerScopes.Claim], null, null)).Code);
            var runnerId = runner.Runner.Id;
            var instanceId = name + "-instance";
            clients.EnsureEnrolledRunner(runnerId, name);
            clients.RecordRunnerActivity(runnerId, activeSlots: hasCapacity ? 0 : 1,
                availableSlots: hasCapacity ? 1 : 0, claimed: false);
            registry.Register(runnerId, new RegisterRunnerRequest(name, host, instanceId,
                "test", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
            registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
                runnerId, instanceId, CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
                [
                    new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
                    new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", Version: CodexCliRelease.Gpt62MinimumVersion),
                    new(CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth"),
                    new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, CodexCliRelease.Gpt62Sol), "model-acceptance", "ready",
                        CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                ]));
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
            return (client, runnerId, instanceId);
        }

        var (client, runnerId, instanceId) = RegisterRunner("team-member-runner", !busy);
        using var firstRunner = client;
        var (alternateClient, alternateId, alternateInstance) = RegisterRunner("alternate-runner", false);
        using var secondRunner = alternateClient;
        services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
            CliTypes.Codex, new string('b', 64), host, now, CodexCliRelease.Gpt62MinimumVersion, "Max",
            [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));
        var cardRoute = services.GetRequiredService<IModelSelectionService>().Select(new(new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding,
            Project = project.DisplayName,
            Pins = new(CliTypes.Codex, CodexCliRelease.Gpt62Sol, "low"),
        }, "coding-test", HostAccepts: (cli, model) => registry.AcceptsModel(runnerId, instanceId, cli, model),
            Preview: true)).Result;
        Assert.True(cardRoute.ShouldLaunch, cardRoute.Reason);
        Assert.Equal(CodexCliRelease.Gpt62Sol, cardRoute.Route.Model);

        var sweeps = services.GetRequiredService<TeamMemberSweepCoordinator>();
        Assert.True(sweeps.RequestRun(workspace, "budget-steward", now));
        var waiting = await sweeps.SweepAsync(now, [], default);
        var cost = Assert.Single(waiting, receipt => receipt.RoleId == "cost-controller");
        var manual = Assert.Single(waiting, receipt => receipt.RoleId == "budget-steward");
        Assert.Contains(TeamMemberSchedulingService.ManualRunTrigger, manual.TriggerKinds);
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "runner-slot-unavailable"), (manual.State, manual.Reason));
        Assert.Equal(busy ? (TeamMemberOccurrenceStates.Waiting, "runner-slot-unavailable") :
            (TeamMemberOccurrenceStates.Admitted, null), (cost.State, cost.Reason));

        static Task<HttpResponseMessage> OfferSlot(HttpClient client, string runnerId, string instanceId, bool slotAvailable = true)
            => client.PostAsJsonAsync("/api/runner/team-members/claim",
                new { runnerId, instanceId, routedProviderSupported = true, slotAvailable });
        if (busy)
        {
            using var legacy = await OfferSlot(firstRunner, runnerId, instanceId, slotAvailable: false);
            Assert.Equal(HttpStatusCode.NoContent, legacy.StatusCode);
        }

        var first = await ReadOk(OfferSlot(firstRunner, runnerId, instanceId));
        Assert.Equal(cost.Key, first.GetProperty("key").GetString());
        Assert.Equal(CodexCliRelease.Gpt62Sol, first.GetProperty("model").GetString());
        Assert.Equal("low", first.GetProperty("thinking").GetString());
        using (var secondWhileClaimed = await OfferSlot(secondRunner, alternateId, alternateInstance))
            Assert.Equal(HttpStatusCode.NoContent, secondWhileClaimed.StatusCode);

        _clock.Advance(TimeSpan.FromSeconds(30));
        var completion = new TeamMemberLeaseCompletion(runnerId, workspace, cost.Key,
            first.GetProperty("claimToken").GetString()!, true,
            JsonSerializer.Serialize(CostResponse([], "quota:workspace"), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            100, 25, CodexCliRelease.Gpt62Sol);
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, _clock.GetUtcNow().UtcDateTime, default));
        var profile = await ReadOk(owner.GetAsync(
            $"/api/workspaces/{workspace}/team-members/instances/{cost.InstanceId}/profile"));
        Assert.Equal(1, profile.GetProperty("runs").GetInt32());
        Assert.Equal(0, profile.GetProperty("decisions").GetProperty("count").GetInt32());
        var context = profile.GetProperty("lastContext");
        Assert.Contains(context.GetProperty("sources").EnumerateArray(), source =>
            source.GetProperty("ref").GetString()!.StartsWith("quota:", StringComparison.Ordinal) &&
            source.GetProperty("tokenCount").GetInt64() > 0);
        Assert.Equal("low", profile.GetProperty("models")[0].GetProperty("thinkingLevel").GetString());
        var second = await ReadOk(OfferSlot(secondRunner, alternateId, alternateInstance));
        Assert.Equal(manual.Key, second.GetProperty("key").GetString());
        Assert.Equal(TaskStates.Ready, scanner.FindJob("alpha-card", project.StorageLocation)!.State);
    }

    private static TeamMemberOccurrenceResponseV1 CostResponse(IReadOnlyList<TeamMemberItemDraftV1> items, string source) =>
        new(items)
        {
            Status = "good", StatusReason = "The quota allows more work.",
            Figures = [new("Model tokens", 80_000, "tokens", source), new("Weekly limit", 1_000_000, "tokens", source),
                new("Remaining tokens", 920_000, "tokens", source)],
        };

    [Fact]
    public async Task Ten_deferred_attempts_update_one_unavailable_item_and_publish_it_once()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var workspace = RegisterAlpha(factory).WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/cost-controller/activate", new { }));
        var activation = services.GetRequiredService<TeamMemberActivationStore>().Instances(workspace).Single();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var start = _clock.GetUtcNow().UtcDateTime;
        var triggers = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
        {
            [activation.TeamMemberId] = [new(start, TeamMemberSchedulingService.ManualRunTrigger, "run-now:stub")],
        };
        var items = services.GetRequiredService<TeamMemberItemStore>();
        string? itemId = null;
        string? key = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var now = start.AddMinutes(attempt);
            var receipt = Assert.Single(scheduling.Sweep(workspace, now, null, [activation], triggers,
                _ => new(WorkspaceQuotaPolicy.Ok, true, [], GrantLive: true, ModelReady: attempt < 8)));
            await occurrences.PublishRefusalsAsync([receipt], now, default);
            var item = Assert.Single(items.List(workspace));
            itemId ??= item.Id;
            key ??= receipt.Key;
            Assert.Equal(itemId, item.Id);
            Assert.Equal(now, item.UpdatedAtUtc);
        }
        var reopened = new TeamMemberItemStore(Path.Combine(_workspace, ".metadata", "team-member-items"));
        var latest = Assert.Single(reopened.List(workspace));
        Assert.Equal("Team member report unavailable", latest.Title);
        Assert.Contains("model-route-wait", latest.Body);
        Assert.Equal(start.AddMinutes(9), latest.UpdatedAtUtc);
        var messages = services.GetRequiredService<AgentMessageBusStore>().Query(_workspace, null,
            new AgentMessageQuery(CorrelationId: key), default);
        Assert.Single(messages, message => message.Summary == latest.Title);

        var oldCopy = latest with
        {
            Id = "pit_older_copy",
            Body = "No model call was made: ready-card-waiting.",
            UpdatedAtUtc = start,
        };
        File.WriteAllText(Path.Combine(_workspace, ".metadata", "team-member-items", workspace + ".json"),
            JsonSerializer.Serialize(new[] { oldCopy, latest }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var restarted = BuildFactory(bootstrapOwner: false);
        using var reader = await OwnerClientAsync(restarted);
        var path = $"/api/workspaces/{workspace}/team-members/items";
        var feed = await ReadOk(reader.GetAsync(path));
        Assert.Equal(latest.Id, Assert.Single(feed.EnumerateArray()).GetProperty("id").GetString());
        var oldLink = await ReadOk(reader.GetAsync($"{path}/{oldCopy.Id}"));
        Assert.Equal(oldCopy.Body, oldLink.GetProperty("body").GetString());
    }

    [Fact]
    public async Task TeamMember_override_reaches_codex_when_claude_is_capped()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("team-member-runner", [RunnerScopes.Claim], null, null)).Code);
        var runnerId = runner.Runner.Id;
        const string instanceId = "codex-instance";
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var teamMemberPath = $"/api/workspaces/{workspace}/team-members/operations-warden";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{teamMemberPath}/activate", new { }));
        var edit = new { attributes = new { modelCategory = "Frontier" } };
        using (var unconfirmed = await owner.PutAsJsonAsync($"{teamMemberPath}/attributes", edit))
            Assert.Equal(HttpStatusCode.Forbidden, unconfirmed.StatusCode);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var activation = await ReadOk(owner.PutAsJsonAsync($"{teamMemberPath}/attributes", edit));
        Assert.Equal("Frontier", activation.GetProperty("settings").GetProperty("attributes")
            .GetProperty("modelCategory").GetString());

        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runnerId, "team-member-runner");
        clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("team-member-runner", "host-a", instanceId, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        var now = _clock.GetUtcNow().UtcDateTime;
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
            runnerId, instanceId, CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
            [
                new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
                new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution"),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, "gpt-6-sol"), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, "gpt-5.6-terra"), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                new(CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", Version: "2.1.293"),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Claude, "claude-sonnet-5-5"), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
            ]));
        foreach (var (cli, used, account) in new[] { (CliTypes.Claude, 100, 'a'), (CliTypes.Codex, 10, 'b') })
            services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
                cli, new string(account, 64), "host-a", now, "2.1.293", "Max",
                [new HostQuotaWindowDto("Weekly", used, now.AddDays(1), null)], null));

        using var routing = JsonDocument.Parse(await owner.GetStringAsync("/api/model-selection"));
        var modelRoute = Assert.Single(routing.RootElement.GetProperty("routes").EnumerateArray(),
            row => row.GetProperty("consumer").GetString() == SelectionConsumers.TeamMember);
        Assert.Equal("gpt-5.6-terra", modelRoute.GetProperty("effective").GetProperty("model").GetString());
        Assert.Equal("Balanced", modelRoute.GetProperty("teamMemberRouting").GetProperty("category").GetString());
        Assert.Contains("Newest eligible release", modelRoute.GetProperty("reason").GetString());

        var sweeps = services.GetRequiredService<TeamMemberSweepCoordinator>();
        Assert.True(sweeps.RequestRun(workspace, "operations-warden", now));
        var admitted = Assert.Single(await sweeps.SweepAsync(now, [], default), row =>
            row.TeamMemberId == "operations-warden" && row.TriggerRefs.Any(trigger => trigger.StartsWith("run-now:")));
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, admitted.State);
        using var runnerClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        runnerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
        using (var legacy = await runnerClient.PostAsJsonAsync("/api/runner/team-members/claim", new { runnerId, instanceId }))
            Assert.Equal(HttpStatusCode.NoContent, legacy.StatusCode);
        var lease = await ReadOk(runnerClient.PostAsJsonAsync("/api/runner/team-members/claim",
            new { runnerId, instanceId, routedProviderSupported = true }));
        Assert.Equal("codex", lease.GetProperty("cliType").GetString());
        Assert.Equal("gpt-6-sol", lease.GetProperty("model").GetString());
        var receipt = Assert.Single(services.GetRequiredService<TeamMemberSchedulingService>().Receipts(workspace),
            row => row.Key == admitted.Key);
        Assert.Equal(("codex", "gpt-6-sol", "high"), (receipt.CliType, receipt.Model, receipt.ThinkingLevel));
        Assert.Equal("Frontier", receipt.ModelRouting?.Category);
        Assert.NotNull(receipt.ModelRouting?.PricePerMillion);
    }

    [Theory]
    [InlineData("/api/runner/team-members/claim", "teamMemberId", false)]
    [InlineData("/api/runner/personas/claim", "personaId", true)]
    public async Task TeamMember_admission_and_claim_require_current_acceptance_of_the_configured_model(string claimPath, string memberIdField, bool deprecated)
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("team-member-runner", [RunnerScopes.Claim], null, null)).Code);
        var runnerId = runner.Runner.Id;
        const string instanceId = "instance-a";
        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runnerId, "team-member-runner");
        clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("team-member-runner", "host-a", instanceId, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var teamMember = $"/api/workspaces/{workspace}/team-members/operations-warden";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{teamMember}/activate", new { }));
        services.GetRequiredService<ModelSelectionPolicyStore>().SetConsumer(SelectionConsumers.TeamMember,
            new ConsumerModelPolicy(Category: "Light"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
        var sweeps = services.GetRequiredService<TeamMemberSweepCoordinator>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
            CliTypes.Claude, new string('a', 64), "host-a", now, "2.1.293", "Max",
            [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));

        void Advertise(string version, string acceptance, long generation) =>
            registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
                runnerId, instanceId, CapabilityProtocol.CurrentSchemaVersion, now, 180, generation,
                [
                    new(CapabilityProtocol.CliExecution("claude"), "cli-execution", Version: version),
                    new(CapabilityProtocol.ModelAcceptance("claude", ClaudeCliRelease.Haiku55),
                        "model-acceptance", acceptance, CredentialGeneration: "login-1",
                        CredentialObservedAt: now, ProbeSequence: generation),
                ]));

        Advertise("2.1.292", "ready", 1);
        Assert.True(sweeps.RequestRun(workspace, "operations-warden", now));
        var waiting = Assert.Single(await sweeps.SweepAsync(now, [], default), row =>
            row.TeamMemberId == "operations-warden" && row.TriggerRefs.Any(trigger => trigger.StartsWith("run-now:")));
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "model-route-wait"), (waiting.State, waiting.Reason));
        Assert.Null(waiting.HostId);

        Advertise("2.1.293", "ready", 2);
        var admitted = Assert.Single(await sweeps.SweepAsync(now, [], default), row => row.Key == waiting.Key);
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, runnerId), (admitted.State, admitted.HostId));

        Advertise("2.1.293", "unavailable", 3);
        using (var refused = await client.PostAsJsonAsync(claimPath, new { runnerId, instanceId }))
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        Assert.Equal(TeamMemberOccurrenceStates.Admitted,
            Assert.Single(scheduling.Receipts(workspace), row => row.Key == admitted.Key).State);

        Advertise("2.1.293", "ready", 4);
        using (var stale = await client.PostAsJsonAsync(claimPath,
                   new { runnerId, instanceId = "stale-instance" }))
            Assert.Equal(HttpStatusCode.NoContent, stale.StatusCode);
        using var claimed = await client.PostAsJsonAsync(claimPath, new { runnerId, instanceId });
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
        Assert.Equal(deprecated, claimed.Headers.Contains("Deprecation"));
        var lease = await claimed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("operations-warden", lease.GetProperty(memberIdField).GetString());
        Assert.Equal(admitted.Key, lease.GetProperty("key").GetString());
        Assert.Equal(ClaudeCliRelease.Haiku55, lease.GetProperty("model").GetString());
        Assert.Equal("high", lease.GetProperty("thinking").GetString());
    }

    [Fact]
    public async Task Fleet_completion_survives_a_report_write_failure_and_restart_without_duplicate_items()
    {
        using var factory = BuildFactory();
        var (workspace, activation, now) = await ActivateFleetAsync(factory);
        var (occurrences, scheduling, reports, items, reportPath) = FleetStores(factory, workspace);
        var admitted = ScheduleFleet(scheduling, workspace, activation, now);
        var grounds = new TeamMemberGroundsV1(1, admitted.Key, activation.TeamMemberId, FleetOperatorPolicy.RoleId,
            workspace, activation.DescriptorRevision, activation.DescriptorDigest,
            [new("case:current", "operator-case", "alpha", 100, "Unverified delivery.", true)
                { Area = FleetOperatorPolicy.Acceptance }], admitted.TriggerRefs)
        { ActivationRevision = activation.ActivationRevision };
        var json = JsonSerializer.Serialize(grounds, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var claim = scheduling.Claim(workspace, admitted.Key, "runner", now, digest, "model")!;
        var groundsDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
        Directory.CreateDirectory(groundsDir);
        File.WriteAllText(Path.Combine(groundsDir, claim.ClaimToken + ".json"), json);
        var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.ReportLine, "Verify delivery", "An outcome receipt is missing.",
            "alpha", [new("case:current", true)], 1, 1, 0.9, "one", Area: FleetOperatorPolicy.Acceptance);
        var response = JsonSerializer.Serialize(new TeamMemberOccurrenceResponseV1([draft]), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var completion = new TeamMemberLeaseCompletion("runner", workspace, claim.Key, claim.ClaimToken!,
            true, response, 100, 20, "model", CacheReadTokens: 10, CacheWriteTokens: 5, UsageMetered: true);
        Directory.CreateDirectory(reportPath);

        await Assert.ThrowsAsync<IOException>(() => occurrences.CompleteAsync(completion, now.AddSeconds(1), default));
        Assert.Empty(reports.List(workspace));
        var publishedItem = Assert.Single(items.List(workspace));
        var staged = Assert.Single(scheduling.Receipts(workspace));
        Assert.Equal((TeamMemberOccurrenceStates.Claimed, 135L), (staged.State, staged.BudgetTokens));
        Directory.Delete(reportPath);

        var (restarted, ledger, reopenedReports, reopenedItems, _) = FleetStores(factory, workspace);
        Assert.Empty(ledger.Sweep(workspace, now.AddMinutes(6), null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => throw new InvalidOperationException()));
        await restarted.PublishRefusalsAsync([], now.AddMinutes(6), default);
        Assert.Equal(TeamMemberOccurrenceStates.Completed, Assert.Single(ledger.Receipts(workspace)).State);
        var report = Assert.Single(reopenedReports.List(workspace));
        Assert.Equal(("completed", 135L), (report.Reason, report.TokensUsed));
        Assert.Equal(["case:current"], report.SourcesRead);
        Assert.Equal(publishedItem.Id, Assert.Single(reopenedItems.List(workspace)).Id);
        Assert.Equal((true, null), await restarted.CompleteAsync(completion, now.AddMinutes(7), default));
        Assert.Equal(report.Id, Assert.Single(reopenedReports.List(workspace)).Id);

        // Reproduce the legacy on-disk state with a completed receipt but no durable report.
        File.Delete(reportPath);
        var (legacy, _, _, _, _) = FleetStores(factory, workspace);
        Assert.Equal((false, "stale-team-member-lease"), await legacy.CompleteAsync(completion, now.AddMinutes(7), default));
    }

    [Fact]
    public async Task Fleet_refusal_rebuilds_its_stub_after_restart_without_a_new_admission_decision()
    {
        using var factory = BuildFactory();
        var (workspace, activation, now) = await ActivateFleetAsync(factory);
        var (occurrences, scheduling, reports, _, reportPath) = FleetStores(factory, workspace);
        var refused = ScheduleFleet(scheduling, workspace, activation, now, meterComplete: false);
        Directory.CreateDirectory(reportPath);

        await Assert.ThrowsAsync<IOException>(() => occurrences.PublishRefusalsAsync([refused], now, default));
        Assert.Empty(reports.List(workspace));
        Directory.Delete(reportPath);

        var (restarted, ledger, reopenedReports, _, _) = FleetStores(factory, workspace);
        var next = now.AddMinutes(1);
        Assert.Equal("workspace-meter-unavailable", Assert.Single(ledger.Receipts(workspace)).Reason);
        await restarted.PublishRefusalsAsync([], next, default);
        await restarted.PublishRefusalsAsync([], next.AddMinutes(1), default);
        var report = Assert.Single(reopenedReports.List(workspace));
        Assert.Equal((refused.Key, "stub", "workspace-meter-unavailable"), (report.OccurrenceKey, report.State, report.Reason));
        Assert.Contains("case:current", report.SourcesMissing);
    }

    private async Task<(string Workspace, TeamMemberActivationV1 Activation, DateTime Now)> ActivateFleetAsync(
        WebApplicationFactory<Program> factory)
    {
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var project = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "alpha"), "alpha", workspace, _clock);
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/fleet-operator/activate",
            new { scope = new { projects = new[] { project.Id }, areas = new[] { FleetOperatorPolicy.Acceptance } } }));
        var activation = factory.Services.GetRequiredService<TeamMemberActivationStore>().List(workspace).TeamMembers
            .Single(teamMember => teamMember.Id == FleetOperatorPolicy.RoleId).Activation!;
        return (workspace, activation, _clock.GetUtcNow().UtcDateTime);
    }

    private (TeamMemberOccurrenceService Occurrences, TeamMemberSchedulingService Scheduling, TeamMemberReportStore Reports,
        TeamMemberItemStore Items, string ReportPath) FleetStores(WebApplicationFactory<Program> factory, string workspace)
    {
        var directory = Path.Combine(_workspace, ".metadata");
        var reportDir = Path.Combine(directory, "team-member-reports");
        var scheduling = new TeamMemberSchedulingService(Path.Combine(directory, "team-member-scheduling"));
        var reports = new TeamMemberReportStore(reportDir);
        var items = new TeamMemberItemStore(Path.Combine(directory, "team-member-items"));
        var occurrences = ActivatorUtilities.CreateInstance<TeamMemberOccurrenceService>(factory.Services, scheduling, reports, items);
        return (occurrences, scheduling, reports, items, Path.Combine(reportDir, workspace + ".json"));
    }

    private static TeamMemberOccurrenceReceipt ScheduleFleet(TeamMemberSchedulingService scheduling, string workspace,
        TeamMemberActivationV1 activation, DateTime now, bool meterComplete = true)
        => Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.TeamMemberId] = [new(now, FleetOperatorPolicy.DiagnosisTrigger, "case:current"),
                    new(now, TeamMemberSchedulingService.ManualRunTrigger, "manual:fixture")],
            }, _ => new(WorkspaceQuotaPolicy.Ok, meterComplete, ["runner"], true)));

    [Fact]
    public async Task Activation_needs_a_step_up_and_pause_and_deactivation_do_not()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var auditStart = security.ControlPlaneAudit.HeadSequence;
        var teamMembers = $"/api/workspaces/{workspaceId}/team-members";

        using (var refused = await owner.PostAsJsonAsync($"{teamMembers}/operations-warden/activate", new { }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("step-up-required", (await Body(refused)).GetProperty("error").GetString());
        }

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var activation = await ReadOk(owner.PostAsJsonAsync($"{teamMembers}/operations-warden/activate",
            new { allowance = new { tokensPerWeek = 120_000 }, reason = "Start in shadow" }));
        var currentRevision = factory.Services.GetRequiredService<TeamMemberCatalogue>().Find("operations-warden")!.Descriptor.Revision;
        Assert.Equal(("shadow", currentRevision, 120_000), (activation.GetProperty("state").GetString(),
            activation.GetProperty("descriptorRevision").GetString(), activation.GetProperty("allowance").GetProperty("tokensPerWeek").GetInt32()));
        Assert.StartsWith("sha256:", activation.GetProperty("descriptorDigest").GetString());

        Assert.Equal("paused", (await ReadOk(owner.PostAsJsonAsync($"{teamMembers}/operations-warden/pause", new { })))
            .GetProperty("state").GetString());
        Assert.Equal("inactive", (await ReadOk(owner.PostAsJsonAsync($"{teamMembers}/operations-warden/deactivate", new { reason = "Retune" })))
            .GetProperty("state").GetString());

        var list = await ReadOk(owner.GetAsync(teamMembers));
        Assert.Equal(workspaceId, list.GetProperty("workspaceId").GetString());
        var entries = list.GetProperty("teamMembers").EnumerateArray().ToList();
        Assert.Equal(factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberCatalogue>().Entries.Count,
            entries.Count);
        Assert.Contains(entries, entry => entry.GetProperty("id").GetString() == "improvement-scout"
            && entry.GetProperty("activation").ValueKind == JsonValueKind.Null);
        var warden = entries.Single(entry => entry.GetProperty("id").GetString() == "operations-warden");
        Assert.Equal("inactive", warden.GetProperty("activation").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null,
            entries.Single(entry => entry.GetProperty("id").GetString() == "security-officer").GetProperty("activation").ValueKind);

        using (var unknown = await owner.PostAsJsonAsync($"/api/workspaces/elsewhere/team-members/operations-warden/pause", new { }))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(["team-member.activate", "team-member.pause", "team-member.deactivate"],
            security.ControlPlaneAudit.Read(auditStart + 1, 100)
                .Where(entry => entry.Target == $"team-member:{workspaceId}/operations-warden").Select(entry => entry.Operation));
    }
}

/// <summary>Installation assignments, receipts, team sessions and owner undo (AGT-5343 split).</summary>
public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Installation_assignment_confirmations_and_sweeps_replay_without_duplicate_cards()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        const string path = "/api/team-members/installation/assignments";
        const string proposal = "/api/team-members/installation/assignments/preview";
        var now = _clock.GetUtcNow();
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare the retry evidence.",
            "List matched failures and cite their receipts.", 1m, now.AddMinutes(1), Cadence: "daily", Count: 2);
        using var visitor = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        using (var unauthorized = await visitor.GetAsync(path))
            Assert.Contains(unauthorized.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        using (var ambiguous = await owner.PostAsJsonAsync(proposal, request with { FinishCondition = null }))
            Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        using (var unbounded = await owner.PostAsJsonAsync(proposal, request with { Count = null }))
            Assert.Equal(HttpStatusCode.BadRequest, unbounded.StatusCode);
        using (var outside = await owner.PostAsJsonAsync(proposal, request with { Scope = "production.credentials" }))
            Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);

        var preview = await ReadOk(owner.PostAsJsonAsync(proposal, request));
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        Assert.Empty((await ReadOk(owner.GetAsync(path))).GetProperty("assignments").EnumerateArray());

        var confirm = path + "/confirm/" + preview.GetProperty("id").GetString();
        var confirmed = await ReadOk(owner.PostAsJsonAsync(confirm, new { }));
        var id = confirmed.GetProperty("id").GetString();
        Assert.Equal(id, (await ReadOk(owner.PostAsJsonAsync(confirm, new { }))).GetProperty("id").GetString());
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var reopened = new TeamMemberSchedulingService(Path.Combine(_workspace, ".metadata", "team-member-scheduling"));
        var stored = reopened.AssignmentLedger(state => (state, Assert.Single(state.Assignments)));
        var first = Assert.Single(stored.Occurrences);
        Assert.True(first.State == "awaiting-evidence", $"Occurrence {first.State}: {first.Reason}");
        var card = scanner.FindJob(first.Reservation!.Card!, project.StorageLocation);
        Assert.NotNull(card);
        Assert.Equal(TaskStates.Backlog, card.State);
        Assert.Equal(stored.Current.Requester, card.OwnerClientId);
        Assert.Equal(TimelineActors.TeamMember("quality-lead", first.Key), card.CreatedBy);
        var lane = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(card.Id, TaskStates.Ready, project.StorageLocation);
        Assert.Equal(MoveJobStatus.Failure, lane.Status);
        var receiptUrl = $"{path}/{id}/occurrences/{Uri.EscapeDataString(first.Key)}/accept";
        const string evidence = "The report lists the matched failures and cites their receipts.";
        var externalUrl = $"/api/tasks/{card.Id}/external-completion?project={project.Id}";
        using (var missingReport = await owner.PostAsJsonAsync(externalUrl, new { summary = evidence }))
            Assert.Equal(HttpStatusCode.BadRequest, missingReport.StatusCode);
        var external = await ReadOk(owner.PostAsJsonAsync(externalUrl, new
        {
            summary = evidence, assignmentReportHtml = "<!doctype html><html><body>Matched failures: receipt A.</body></html>",
        }));
        var reviewSha = external.GetProperty("evidenceCommitSha").GetString();
        Assert.NotNull(reviewSha);
        var review = scanner.FindJob(card.Id, project.StorageLocation)!;
        Assert.Equal(TaskStates.HumanReview, review.State);
        using (var falseReceipt = await owner.PostAsJsonAsync(receiptUrl, new { resultVersion = "git-" + reviewSha, evidence }))
            Assert.Equal(HttpStatusCode.Conflict, falseReceipt.StatusCode);

        await ReadOk(owner.PostAsJsonAsync($"/api/tasks/{card.Id}/move?project={project.Id}",
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "Reviewed the external research report manually." }));
        var completed = scanner.FindJob(card.Id, project.StorageLocation)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        var committed = factory.Services.GetRequiredService<WorkspaceArtifactCommitService>()
            .TryCommitEvidence(_workspace, [project.StorageLocation], [], "test: persist the completed lane");
        Assert.True(committed.Success, committed.Error);
        var (acceptedSha, error, code) = WorktreeRepositorySeed.RunGit(_workspace, "rev-parse HEAD");
        Assert.True(code == 0, error);
        var receipt = new { resultVersion = "git-" + acceptedSha.Trim(), evidence };
        var recorded = await ReadOk(owner.PostAsJsonAsync(receiptUrl, receipt));
        Assert.Equal("accepted", Assert.Single(recorded.GetProperty("occurrences").EnumerateArray()).GetProperty("state").GetString());
        await ReadOk(owner.PostAsJsonAsync(receiptUrl, receipt));

        var control = $"{path}/{id}/control";
        await ReadOk(owner.PostAsJsonAsync(control, new { action = "pause", revision = 1 }));
        _clock.Advance(TimeSpan.FromDays(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        using var returningOwner = await OwnerClientAsync(factory);
        var paused = Assert.Single((await ReadOk(returningOwner.GetAsync(path))).GetProperty("assignments").EnumerateArray());
        Assert.Single(paused.GetProperty("occurrences").EnumerateArray());
        var cancelled = await ReadOk(returningOwner.PostAsJsonAsync(control, new { action = "cancel", revision = 1 }));
        Assert.Equal("cancelled", cancelled.GetProperty("state").GetString());
        Assert.Equal(card.Id, Assert.Single(cancelled.GetProperty("occurrences").EnumerateArray())
            .GetProperty("reservation").GetProperty("card").GetString());
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Installation_assignment_recovery_links_written_cards_and_cancel_keeps_their_finish_receipt(
        bool cancelBeforeRepair, bool repairAfterWindow)
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var ledger = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare the retry evidence.",
            "List matched failures and cite their receipts.", 1m, _clock.GetUtcNow().AddMinutes(1), Cadence: "daily", Count: 2);
        var preview = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var id = (await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + preview.GetProperty("id").GetString(), new { })))
            .GetProperty("id").GetString()!;
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var admitted = ledger.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
        Assert.True(admitted.State == "awaiting-evidence", $"Occurrence {admitted.State}: {admitted.Reason}");
        var cardId = admitted.Reservation!.Card!;

        // The card write finished, the ledger link did not, and the team member was reactivated before recovery.
        ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state.Put(row.Update(admitted with
            {
                State = "reserved", Reason = null, ActivationRevision = admitted.ActivationRevision + 1,
                Reservation = admitted.Reservation with { Status = "reserved", Card = null },
            })), true);
        });
        var control = $"{path}/{id}/control";
        if (cancelBeforeRepair)
        {
            var promptPath = Path.Combine(scanner.FindJob(cardId, project.StorageLocation)!.FolderPath, "prompt.md");
            var prompt = File.ReadAllText(promptPath);
            File.Delete(promptPath);
            await ReadOk(owner.PostAsJsonAsync(control, new { action = "cancel", revision = 1 }));
            assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
            var reopened = new TeamMemberSchedulingService(Path.Combine(_workspace, ".metadata", "team-member-scheduling"));
            var held = reopened.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
            Assert.Equal("card-reconciliation-required", held.Reason);
            Assert.Equal("held", held.State);
            Assert.Null(held.Reservation!.Card);

            if (repairAfterWindow)
            {
                var research = factory.Services.GetRequiredService<InstallationResearchCards>();
                var activation = factory.Services.GetRequiredService<InstallationModelWatch>().CurrentActivation("quality-lead")!;
                Assert.Equal("budget-exhausted", research.AssignmentEnvelope("quality-lead", activation, "other-occurrence",
                    1m, _clock.GetUtcNow().UtcDateTime).Hold);
                _clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
                var available = research.AssignmentEnvelope("quality-lead", activation, "other-occurrence",
                    1m, _clock.GetUtcNow().UtcDateTime);
                Assert.Null(available.Hold);
                Assert.Equal(admitted.Reservation.ReservedTokens, available.Tokens);
            }
            File.WriteAllText(promptPath, prompt);
        }

        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        if (!cancelBeforeRepair)
            await ReadOk(owner.PostAsJsonAsync(control, new { action = "cancel", revision = 1 }));
        var cancelled = ledger.AssignmentLedger(state => (state, state.Find(id)));
        Assert.Equal("cancelled", cancelled.State);
        Assert.Null(cancelled.NextDueUtc);
        var recovered = Assert.Single(cancelled.Occurrences);
        Assert.Equal("awaiting-evidence", recovered.State);
        Assert.Equal(admitted.Reservation, recovered.Reservation);
        Assert.Single(scanner.ScanWatchPathRaw(project.StorageLocation), card => card.Id == cardId);

        using var returningOwner = repairAfterWindow ? await OwnerClientAsync(factory) : null;
        var acceptingOwner = returningOwner ?? owner;
        const string evidence = "The report lists the matched failures and cites their receipts.";
        await ReadOk(acceptingOwner.PostAsJsonAsync($"/api/tasks/{cardId}/external-completion?project={project.Id}", new
        {
            summary = evidence, assignmentReportHtml = "<!doctype html><html><body>Matched failures: receipt A.</body></html>",
        }));
        await ReadOk(acceptingOwner.PostAsJsonAsync($"/api/tasks/{cardId}/move?project={project.Id}",
            new { targetState = TaskStates.Completed, operatorOverride = true, reason = "Reviewed the external research report manually." }));
        Assert.Equal(TaskStates.Completed, scanner.FindJob(cardId, project.StorageLocation)!.State);
        var committed = factory.Services.GetRequiredService<WorkspaceArtifactCommitService>()
            .TryCommitEvidence(_workspace, [project.StorageLocation], [], "test: persist the completed lane");
        Assert.True(committed.Success, committed.Error);
        var (acceptedSha, error, code) = WorktreeRepositorySeed.RunGit(_workspace, "rev-parse HEAD");
        Assert.True(code == 0, error);
        var recorded = await ReadOk(acceptingOwner.PostAsJsonAsync(
            $"{path}/{id}/occurrences/{Uri.EscapeDataString(admitted.Key)}/accept",
            new { resultVersion = "git-" + acceptedSha.Trim(), evidence }));
        Assert.Equal("cancelled", recorded.GetProperty("state").GetString());
        Assert.Equal("accepted", Assert.Single(recorded.GetProperty("occurrences").EnumerateArray()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_assignment_retry_reuses_its_reservation_and_cancel_links_only_matching_cards()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var ledger = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare the retry evidence.",
            "List matched failures and cite their receipts.", 1m, _clock.GetUtcNow().AddMinutes(1));
        var preview = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var id = (await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + preview.GetProperty("id").GetString(), new { })))
            .GetProperty("id").GetString()!;
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var admitted = ledger.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
        Assert.True(admitted.State == "awaiting-evidence", $"Occurrence {admitted.State}: {admitted.Reason}");

        // The reservation is durable but its card write failed, so the occurrence was held.
        var retryCard = "team-member-assignment-" + InstallationResearchCards.Hash("retry/" + admitted.Key);
        ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state.Put(row.Update(admitted with
            {
                State = "held", Reason = "card-draft-unavailable",
                Reservation = admitted.Reservation! with { Id = retryCard, Status = "reserved", Card = null },
            })), true);
        });
        await ReadOk(owner.PostAsJsonAsync($"{path}/{id}/control",
            new { action = "retry", revision = 1, occurrence = admitted.Key }));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var retried = ledger.AssignmentLedger(state => (state, Assert.Single(state.Find(id).Occurrences)));
        Assert.True(retried.State == "awaiting-evidence", $"Occurrence {retried.State}: {retried.Reason}");
        Assert.Equal(retryCard, retried.Reservation!.Card);
        var written = scanner.FindJob(retryCard, project.StorageLocation);
        Assert.NotNull(written);

        // The card exists but no longer matches its confirmed occurrence when the owner cancels.
        ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state.Put(row.Update(retried with
            {
                State = "reserved", Reason = null,
                Reservation = retried.Reservation with { Status = "reserved", Card = null },
            })), true);
        });
        var prompt = Path.Combine(written.FolderPath, "prompt.md");
        var promptText = File.ReadAllText(prompt);
        File.Delete(prompt);
        var cancelled = await ReadOk(owner.PostAsJsonAsync($"{path}/{id}/control", new { action = "cancel", revision = 1 }));
        Assert.Equal("cancelled", cancelled.GetProperty("state").GetString());
        var occurrence = Assert.Single(cancelled.GetProperty("occurrences").EnumerateArray());
        Assert.Equal("held", occurrence.GetProperty("state").GetString());
        Assert.Equal("card-reconciliation-required", occurrence.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, occurrence.GetProperty("reservation").GetProperty("card").ValueKind);

        // Retrying the cancelled assignment rechecks the written card only; while it still fails, it stays held.
        var rechecked = await ReadOk(owner.PostAsJsonAsync($"{path}/{id}/control",
            new { action = "retry", revision = 1, occurrence = admitted.Key }));
        Assert.Equal("held", Assert.Single(rechecked.GetProperty("occurrences").EnumerateArray()).GetProperty("state").GetString());

        // Once the card is repaired, the sweep links it under the cancelled assignment without a new admission.
        File.WriteAllText(prompt, promptText);
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var repaired = ledger.AssignmentLedger(state => (state, state.Find(id)));
        Assert.Equal("cancelled", repaired.State);
        var linked = Assert.Single(repaired.Occurrences);
        Assert.Equal("awaiting-evidence", linked.State);
        Assert.Equal(retryCard, linked.Reservation!.Card);
        Assert.Equal("drafted", linked.Reservation.Status);
    }

    [Fact]
    public async Task Installation_assignment_drafts_require_authority_and_budget_again_at_admission()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        using var factory = BuildFactory(maintenanceProject: "alpha");
        using var owner = await OwnerClientAsync(factory);
        RegisterAlpha(factory);
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        var now = _clock.GetUtcNow();
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare retry evidence.",
            "Cite retry receipts.", 0.0001m, now.AddMinutes(1));
        var draft = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var confirmed = await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + draft.GetProperty("id").GetString(), new { }));
        var filtered = await ReadOk(owner.GetAsync(path + "?teamMember=quality-lead"));
        Assert.Single(filtered.GetProperty("assignments").EnumerateArray());
        using var legacy = await owner.GetAsync("/api/personas/installation/assignments?persona=review-lead");
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Single(legacy.Headers.GetValues("Deprecation"));
        Assert.Empty((await legacy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("assignments").EnumerateArray());
        _clock.Advance(TimeSpan.FromMinutes(1));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var row = Assert.Single((await ReadOk(owner.GetAsync(path))).GetProperty("assignments").EnumerateArray());
        var first = Assert.Single(row.GetProperty("occurrences").EnumerateArray());
        Assert.Equal("team-member-authority-unavailable", first.GetProperty("reason").GetString());

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        await ReadOk(owner.PostAsJsonAsync(path + "/" + confirmed.GetProperty("id").GetString() + "/control",
            new { action = "retry", revision = 1, occurrence = first.GetProperty("key").GetString() }));
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        row = Assert.Single((await ReadOk(owner.GetAsync(path))).GetProperty("assignments").EnumerateArray());
        Assert.Equal("budget-exhausted", Assert.Single(row.GetProperty("occurrences").EnumerateArray())
            .GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Assignment_runner_caps_provider_output_and_records_budget_stop()
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (assignments, claim, _) = await AdmitAssignmentAsync(factory, owner);
        const long input = 10_000;
        int output = 0;
        var runner = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = input });
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            output = json.RootElement.GetProperty("max_output_tokens").GetInt32();
            Assert.Empty(json.RootElement.GetProperty("tools").EnumerateArray());
            Assert.Equal(claim.Model, json.RootElement.GetProperty("model").GetString());
            return AssignmentReply(claim, input, output, "max_output_tokens");
        });

        await runner.RunAsync(claim, default);

        var item = AssignmentItem(factory, claim);
        Assert.InRange(output, 16, (int)claim.TokenLimit - (int)input);
        Assert.Equal("budget-exhausted", item.Execution!.State);
        Assert.Equal(input + output, item.Execution.Spent.Tokens);
        Assert.InRange(item.Execution.Spent.Usd, 0.000001m, claim.UsdLimit);
        Assert.Equal(new AssignmentUsage(), item.Execution.Unreconciled);
        Assert.Null(assignments.ClaimExecution());
        Assert.Equal(TaskStates.Backlog, AssignmentCard(factory, claim).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Assignment_runner_cancels_in_flight_on_owner_cancellation_or_teamMember_stop(bool cancelAssignment)
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (_, claim, path) = await AdmitAssignmentAsync(factory, owner);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = 1_000 });
            started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { cancelled.TrySetResult(); }
            throw new InvalidOperationException("The assignment call should have been cancelled.");
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = runner.RunAsync(claim, deadline.Token);
        await started.Task.WaitAsync(deadline.Token);

        if (cancelAssignment)
            await ReadOk(owner.PostAsJsonAsync(path + "/control", new { action = "cancel", revision = claim.Revision }));
        else
            await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/stop", new { }));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await cancelled.Task.WaitAsync(deadline.Token);
        Assert.False(deadline.IsCancellationRequested);
        await run.WaitAsync(deadline.Token);

        var item = AssignmentItem(factory, claim);
        Assert.Equal("cancelled", item.Execution!.State);
        Assert.Equal(new AssignmentUsage(), item.Execution.Spent);
        Assert.InRange(item.Execution.Unreconciled.Tokens, 1, claim.TokenLimit);
        Assert.Equal(TaskStates.Backlog, AssignmentCard(factory, claim).State);
        Assert.False(File.Exists(ReportDeliverable.ResearchReportFile(AssignmentCard(factory, claim).FolderPath)));
    }

    [Fact]
    public async Task Assignment_publication_refuses_a_lane_move_after_the_owner_withdraws_authority()
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (assignments, claim, _) = await AdmitAssignmentAsync(factory, owner);
        var card = AssignmentCard(factory, claim);
        var checks = 0;
        var outcome = await factory.Services.GetRequiredService<ExternalCompletionService>().PublishAssignmentAsync(
            claim.Card, card.WatchPath, "<!doctype html><html><body>Assignment report</body></html>", () =>
            {
                var authorised = assignments.CheckExecution(claim);
                if (++checks == 2)
                    assignments.Control(claim.AssignmentId, "cancel", claim.Revision, null);
                return authorised;
            }, () => assignments.TryGuardPublication(claim), default);

        Assert.True(File.Exists(ReportDeliverable.ResearchReportFile(card.FolderPath)));
        Assert.Equal(ExternalCompletionStatus.MoveConflict, outcome.Status);
        Assert.Equal(TaskStates.Backlog, AssignmentCard(factory, claim).State);
        Assert.Equal("cancelled", AssignmentItem(factory, claim).Execution!.State);
    }

    [Theory]
    [InlineData(6_000, 8_000, "other")]
    [InlineData(4_000, InstallationResearchCards.MaximumAssignmentOutput, "max_output_tokens")]
    public async Task Assignment_runner_retry_uses_the_durable_remaining_allowance_and_publishes_to_review(
        int input, int spentOutput, string incomplete)
    {
        using var factory = BuildAssignmentFactory();
        using var owner = await OwnerClientAsync(factory);
        var (assignments, claim, path) = await AdmitAssignmentAsync(factory, owner);
        var first = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = input });
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (incomplete == "max_output_tokens")
                Assert.Equal(spentOutput, json.RootElement.GetProperty("max_output_tokens").GetInt32());
            return AssignmentReply(claim, input, spentOutput, incomplete);
        });
        await first.RunAsync(claim, default);
        var reopened = new TeamMemberSchedulingService(Path.Combine(_workspace, ".metadata", "team-member-scheduling"));
        var held = reopened.AssignmentLedger(state => (state, Assert.Single(state.Find(claim.AssignmentId).Occurrences)));
        Assert.Equal("held", held.State);
        Assert.Equal("interrupted", held.Execution!.State);
        Assert.Equal(input + spentOutput, held.Execution.Spent.Tokens);
        Assert.True(held.Execution.Spent.Usd > 0);

        await ReadOk(owner.PostAsJsonAsync(path + "/control",
            new { action = "retry", revision = claim.Revision, occurrence = claim.Key }));
        var retry = Assert.IsType<AssignmentClaim>(assignments.ClaimExecution());
        Assert.Equal(claim.Card, retry.Card);
        Assert.Equal(claim.TokenLimit, retry.TokenLimit);
        Assert.Equal(claim.UsdLimit, retry.UsdLimit);
        Assert.Equal(held.Execution.Spent, retry.Execution.Spent);
        int limit = 0;
        var second = AssignmentRunner(factory, async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return ProviderJson(new { input_tokens = input });
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            limit = json.RootElement.GetProperty("max_output_tokens").GetInt32();
            return AssignmentReply(claim, input, 10, null);
        });
        await second.RunAsync(retry, default);

        Assert.InRange(limit, 16, (int)(claim.TokenLimit - held.Execution.Spent.Tokens - input));
        var finished = AssignmentItem(factory, claim);
        Assert.Equal("published", finished.Execution!.State);
        Assert.Equal(held.Execution.Spent.Tokens + input + 10, finished.Execution.Spent.Tokens);
        Assert.InRange(finished.Execution.Spent.Usd, held.Execution.Spent.Usd, claim.UsdLimit);
        var reviewed = AssignmentCard(factory, claim);
        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var report = File.ReadAllText(ReportDeliverable.ResearchReportFile(reviewed.FolderPath));
        Assert.Contains(FormattableString.Invariant($"{finished.Execution.Spent.Tokens} tokens"), report);
        Assert.Contains("&lt;script&gt;", report);
        Assert.Null(assignments.ClaimExecution());
    }

    private WebApplicationFactory<Program> BuildAssignmentFactory()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        return BuildFactory(maintenanceProject: "alpha");
    }

    private async Task<(InstallationAssignments Assignments, AssignmentClaim Claim, string Path)> AdmitAssignmentAsync(
        WebApplicationFactory<Program> factory, HttpClient owner)
    {
        RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare retry evidence.",
            "Cite the receipts.", 1m, _clock.GetUtcNow().AddMinutes(1));
        var preview = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var confirmation = await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + preview.GetProperty("id").GetString(), new { }));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var claim = Assert.IsType<AssignmentClaim>(assignments.ClaimExecution());
        Assert.Equal("tests.flaky", claim.Scope);
        return (assignments, claim, path + "/" + confirmation.GetProperty("id").GetString());
    }

    private static AssignmentOccurrence AssignmentItem(WebApplicationFactory<Program> factory, AssignmentClaim claim) =>
        factory.Services.GetRequiredService<TeamMemberSchedulingService>().AssignmentLedger(state =>
            (state, Assert.Single(state.Find(claim.AssignmentId).Occurrences)));

    private static TaskInfo AssignmentCard(WebApplicationFactory<Program> factory, AssignmentClaim claim)
    {
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindById(claim.Project)!;
        return factory.Services.GetRequiredService<TaskScannerService>().FindJob(claim.Card, project.StorageLocation)!;
    }

    private static InstallationAssignmentRunner AssignmentRunner(WebApplicationFactory<Program> factory,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InstallationTeamMembers:AssignmentOpenAiApiKey"] = Guid.NewGuid().ToString("N"),
        }).Build();
        var model = new InstallationAssignmentModel(config, new AssignmentProvider(send));
        return ActivatorUtilities.CreateInstance<InstallationAssignmentRunner>(factory.Services, model);
    }

    private sealed class AssignmentProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private static HttpResponseMessage AssignmentReply(AssignmentClaim claim, long input, long output, string? incomplete)
        => ProviderJson(new
        {
            model = claim.Model,
            status = incomplete is null ? "completed" : "incomplete",
            incomplete_details = incomplete is null ? null : new { reason = incomplete },
            usage = new { input_tokens = input, output_tokens = output, input_tokens_details = new { cached_tokens = 0 } },
            output = incomplete is not null ? [] : new[]
            {
                new { type = "message", content = new[] { new { type = "output_text", text = "<script>fixture</script>" } } },
            },
        });

    private static HttpResponseMessage ProviderJson(object body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    [Fact]
    public async Task Installation_quality_has_its_own_grant_and_publishes_a_quiet_daily_receipt()
    {
        _clock.Advance(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(55));
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        const string path = "/api/team-members/installation/duties/integration-tests";
        Assert.Equal("inactive", (await ReadOk(owner.GetAsync(path))).GetProperty("state").GetString());
        using (var refused = await owner.PostAsJsonAsync($"{path}/activate", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));

        _clock.Advance(TimeSpan.FromMinutes(5));
        var duties = factory.Services.GetRequiredService<AgentStudio.TeamMembers.InstallationDuties>();
        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var result = await ReadOk(owner.GetAsync(path));
        var daily = result.GetProperty("daily");
        Assert.Equal("quality-lead", daily.GetProperty("roleId").GetString());
        Assert.Equal(0, daily.GetProperty("tokens").GetInt64());
        Assert.Empty(daily.GetProperty("installationDuty").GetProperty("research").EnumerateArray());

        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var repeated = await ReadOk(owner.GetAsync(path));
        Assert.Equal(daily.GetProperty("key").GetString(), repeated.GetProperty("daily").GetProperty("key").GetString());
        await ReadOk(owner.PostAsJsonAsync($"{path}/stop", new { }));
        Assert.Equal("inactive", (await ReadOk(owner.GetAsync(path))).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_quality_daily_receipt_excludes_failures_and_guards_at_and_after_its_cutoff()
    {
        _clock.Advance(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(55));
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        const string path = "/api/team-members/installation/duties/integration-tests";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));
        var project = RegisterAlpha(factory);
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var cutoff = new DateTimeOffset(2026, 11, 10, 8, 0, 0, TimeSpan.Zero);
        var sha = new string('a', 40);
        foreach (var (id, end) in new[] { ("before", cutoff.AddMinutes(-1)), ("at", cutoff), ("after", cutoff.AddMinutes(1)) })
        {
            var run = new AgentStudio.TaskServer.Contracts.PostMergeRunRecord(id, project.Id, "window", sha,
                null, null, null, 1, ["test"], [new("test", 1, false, FailedTests: [id]) { SuiteId = "guard" }],
                "red", end.AddMinutes(-2), end)
            {
                TestVerdicts = [new(id, "guard", "guard", [new("initial", "fail", null, sha)], "unknown")],
            };
            Assert.NotNull(store.Record(project.Id, run with { Status = "running", FinishedAtUtc = null }));
            Assert.NotNull(store.Record(project.Id, run));
        }

        _clock.Advance(TimeSpan.FromMinutes(8));
        await factory.Services.GetRequiredService<InstallationDuties>()
            .SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var result = await ReadOk(owner.GetAsync(path));
        var daily = result.GetProperty("daily").GetProperty("installationDuty").GetProperty("integration");
        var latest = result.GetProperty("latest").GetProperty("installationDuty").GetProperty("integration");
        Assert.Equal("guard/before", Assert.Single(daily.GetProperty("failures").EnumerateArray()).GetProperty("signature").GetString());
        Assert.Equal("before", Assert.Single(daily.GetProperty("guards").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(new[] { "after", "at" }, latest.GetProperty("guards").EnumerateArray()
            .Select(guard => guard.GetProperty("id").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Installation_team_scopes_receipts_assignments_and_costs_and_projects_grant_state()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invitation = security.InviteUser(new InviteUserRequest("team.viewer", "Team Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");

        const string team = "/api/team-members/installation/team";
        const string quality = team + "/quality-lead";
        const string cost = team + "/cost-controller";
        var roster = (await ReadOk(owner.GetAsync(team))).EnumerateArray().ToArray();
        Assert.Equal(InstallationAssignments.Roles, roster.Select(row => row.GetProperty("id").GetString()).ToArray());
        var empty = await ReadOk(owner.GetAsync(quality));
        Assert.Equal("inactive", empty.GetProperty("role").GetProperty("state").GetString());
        Assert.Empty(empty.GetProperty("actions").EnumerateArray());
        using (var denied = await scoped.GetAsync(quality))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var noProof = await owner.PostAsJsonAsync(quality + "/activate", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, noProof.StatusCode);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(quality + "/activate", new { }));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(cost + "/activate", new { }));
        var activation = factory.Services.GetRequiredService<InstallationModelWatch>().CurrentActivation("quality-lead")!;
        var ledger = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var period = MeasurementPeriod.DayEnding(MeasurementPeriod.DailyCutoff(now));
        var measured = InstallationMeasurements.Evaluate(InstallationMeasurements.Red, period, now,
            new(150, null, 2, 1, false, 150, ["quality-only-tip"]));
        var receipt = ledger.RecordInstallationDuty(activation, now, new(InstallationMeasurements.Integration,
            "quality-principal", period, "daily", "partial", ["unverified-tip"], now.AddDays(1), [measured], []));
        ledger.RecordInstallationResearch(receipt.Key, new("alpha-reservation", "quality-only-tip", "reserved",
            null, project.Id, null, 12_000, 0.3m, now));
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare quality evidence.",
            "Cite the affected branch.", 0.5m, new DateTimeOffset(now.AddHours(1)));
        const string assignment = "/api/team-members/installation/assignments";
        var draft = await ReadOk(owner.PostAsJsonAsync(assignment + "/preview", request));
        await ReadOk(owner.PostAsJsonAsync(assignment + "/confirm/" + draft.GetProperty("id").GetString(), new { }));

        var detail = await ReadOk(owner.GetAsync(quality));
        Assert.Equal("shadow", detail.GetProperty("role").GetProperty("state").GetString());
        var goal = Assert.Single(detail.GetProperty("goals").EnumerateArray()).GetProperty("measurement");
        Assert.Equal("missed", goal.GetProperty("status").GetString());
        Assert.Equal(150, goal.GetProperty("value").GetDecimal());
        Assert.Equal(0.5m, goal.GetProperty("coverage").GetDecimal());
        Assert.Single(detail.GetProperty("assignments").EnumerateArray());
        var rows = detail.GetProperty("costs").EnumerateArray().ToArray();
        var total = detail.GetProperty("total");
        Assert.Equal(12_000, total.GetProperty("reservedTokens").GetInt64());
        Assert.Equal(total.GetProperty("reservedTokens").GetInt64(), rows.Sum(row => row.GetProperty("reservedTokens").GetInt64()));
        Assert.Equal(total.GetProperty("reservedUsd").GetDecimal(), rows.Sum(row => row.GetProperty("reservedUsd").GetDecimal()));

        var exact = "/receipt?key=" + Uri.EscapeDataString(receipt.Key);
        Assert.Equal(receipt.Key, (await ReadOk(owner.GetAsync(quality + exact))).GetProperty("key").GetString());
        using (var denied = await scoped.GetAsync(quality + exact))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var wrongRole = await owner.GetAsync(cost + exact))
            Assert.Equal(HttpStatusCode.NotFound, wrongRole.StatusCode);
        var other = await ReadOk(owner.GetAsync(cost));
        Assert.Empty(other.GetProperty("assignments").EnumerateArray());
        Assert.Equal(0, other.GetProperty("total").GetProperty("reservedTokens").GetInt64());
        Assert.DoesNotContain("quality-only-tip", other.GetRawText(), StringComparison.Ordinal);

        var beta = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "beta", DefaultWorkspace.Id, _clock);
        var spender = factory.Services.GetRequiredService<InstallationModelWatch>().CurrentActivation("cost-controller")!;
        var spend = ledger.RecordInstallationDuty(spender, now, new(InstallationMeasurements.Efficiency,
            "cost-principal", period, "daily", "partial", [], now.AddDays(1), [], []));
        ledger.RecordInstallationResearch(spend.Key, new("beta-reservation", "cost-only-tip", "reserved",
            null, beta.Id, null, 30_000, 0.9m, now));
        foreach (var (path, tokens, usd) in new[] { (quality, 12_000L, 0.3m), (cost, 30_000L, 0.9m) })
        {
            var scopedDetail = await ReadOk(owner.GetAsync(path));
            var scopedRows = scopedDetail.GetProperty("costs").EnumerateArray().ToArray();
            var scopedTotal = scopedDetail.GetProperty("total");
            Assert.Equal(tokens, scopedTotal.GetProperty("reservedTokens").GetInt64());
            Assert.Equal(usd, scopedTotal.GetProperty("reservedUsd").GetDecimal());
            Assert.Equal(tokens, scopedRows.Sum(row => row.GetProperty("reservedTokens").GetInt64()));
            Assert.Equal(usd, scopedRows.Sum(row => row.GetProperty("reservedUsd").GetDecimal()));
            Assert.Equal(scopedTotal.GetProperty("spentTokens").GetInt64(), scopedRows.Sum(row => row.GetProperty("spentTokens").GetInt64()));
        }
        await ReadOk(owner.PostAsJsonAsync(cost + "/stop", new { }));

        await ReadOk(owner.PostAsJsonAsync(quality + "/pause", new { }));
        Assert.Equal("paused", (await ReadOk(owner.GetAsync(quality))).GetProperty("role").GetProperty("state").GetString());
        _clock.Advance(TimeSpan.FromDays(1));
        var renewal = security.Login("first.owner", Password, "team-renewal", CurrentCode(), requireSecondFactor: true);
        var renewalOwner = security.AuthenticateSession(renewal.SessionToken)!;
        security.VerifyStepUp(renewalOwner, CurrentCode());
        var grant = Assert.Single(security.RenewTeamMemberTeamGrants(InstallationModelWatch.ScopeId, ["quality-lead"], renewalOwner));
        _clock.Advance(activation.ShadowUntil - _clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(1));
        using var later = await OwnerClientAsync(factory);
        await ReadOk(later.PostAsJsonAsync(quality + "/resume", new { }));
        Assert.Equal("live", (await ReadOk(later.GetAsync(quality))).GetProperty("role").GetProperty("state").GetString());
        _clock.Advance(grant.ExpiresAt - _clock.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(1));
        using var expired = await OwnerClientAsync(factory);
        var blocked = (await ReadOk(expired.GetAsync(quality))).GetProperty("role");
        Assert.Equal("expired", blocked.GetProperty("grantState").GetString());
        Assert.Empty(blocked.GetProperty("operations").EnumerateArray());
        await ReadOk(expired.PostAsJsonAsync(quality + "/stop", new { }));
        Assert.Equal("inactive", (await ReadOk(expired.GetAsync(quality))).GetProperty("role").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_warden_receipts_require_owner_and_activation_and_coalesce_handoffs()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        const string duties = "/api/team-members/installation/duties";
        const string role = duties + "/operations-warden";
        using var unauthenticated = await anonymous.GetAsync(duties + "/hosts");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using var noStepUp = await owner.PostAsJsonAsync(role + "/activate", new { });
        Assert.Equal(HttpStatusCode.Forbidden, noStepUp.StatusCode);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync(role + "/activate", new { }));
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        Assert.NotNull(security.InstallationTeamMemberPrincipal("operations-warden"));
        Assert.Throws<SecurityOperationException>(() => security.MintTeamMemberOccurrenceSession(
            InstallationModelWatch.ScopeId, "operations-warden", "warden-no-worker"));
        var coordinator = factory.Services.GetRequiredService<InstallationDuties>();
        await coordinator.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var hosts = await ReadOk(owner.GetAsync(duties + "/hosts"));
        var posture = await ReadOk(owner.GetAsync(duties + "/security-backup"));
        var latest = posture.GetProperty("latest");
        Assert.Equal("shadow", hosts.GetProperty("state").GetString());
        Assert.Equal(0, latest.GetProperty("tokens").GetInt64());
        Assert.Equal("unknown", latest.GetProperty("installationDuty").GetProperty("securityBackup")
            .GetProperty("restoreDrill").GetProperty("state").GetString());

        var source = Assert.Single(factory.Services.GetServices<AgentStudio.Operator.IOperatorDecisionFactSource>()
            .OfType<InstallationWardenHandoffs>());
        var fact = source.Collect(_clock.GetUtcNow().UtcDateTime).Single(row => row.Reason.Contains("isolated restore drill"));
        _clock.Advance(TimeSpan.FromMinutes(20));
        await coordinator.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        var repeated = source.Collect(_clock.GetUtcNow().UtcDateTime).Single(row => row.Reason.Contains("isolated restore drill"));
        Assert.Equal(fact.Key, repeated.Key);
        Assert.Null(repeated.Project);
        await ReadOk(owner.PostAsJsonAsync(role + "/stop", new { }));
        Assert.Empty(source.Collect(_clock.GetUtcNow().UtcDateTime));
        Assert.Equal("inactive", (await ReadOk(owner.GetAsync(duties + "/hosts"))).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Installation_warden_reads_stale_role_when_another_role_is_fresh()
    {
        var at = _clock.GetUtcNow().UtcDateTime;
        var coding = new CapabilityHealthDto(CapabilityProtocol.CodingExecutor, "executor", "ready",
            CapabilityHealthStates.Healthy, null, at, at.AddMinutes(5), true, null, null,
            null, null, 0, null, null, null, [], []);
        var review = coding with
        {
            Key = CapabilityProtocol.ReviewExecutor, AdvertisedAt = at.AddMinutes(-10),
            FreshUntil = at.AddMinutes(-5), IsFresh = false,
        };
        var snapshot = new RunnerCapabilitySnapshotDto("executor", "Executor", "host", "instance", "1",
            TaskServerProtocol.Current, "active", at.AddDays(-1), at, new("host", "open", null, null, null, null),
            [coding, review], null);
        using var factory = BuildFactory(hostInventory: () => new HostInventoryHandler(snapshot));
        var facts = await factory.Services.GetRequiredService<InstallationOperationsSources>().HostsAsync(CancellationToken.None);

        Assert.True(facts.RegistryRead);
        var executor = Assert.Single(Assert.Single(facts.Hosts).Executors);
        Assert.Equal("fresh", executor.Heartbeat);
        Assert.Equal("stale", executor.Capability);
        Assert.Equal(review.FreshUntil, executor.FreshUntilUtc);
    }

    [Fact]
    public async Task Installation_spend_reads_repeat_counts_and_evidence_from_the_model_call_ledger()
    {
        _clock.Advance(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(55));
        using var factory = BuildFactory(taskServer: () => new WaitCountHandler());
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/model-watch/activate", new { }));
        _clock.Advance(TimeSpan.FromMinutes(5));
        await factory.Services.GetRequiredService<InstallationDuties>()
            .SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);

        var result = await ReadOk(owner.GetAsync("/api/team-members/installation/duties/spend-efficiency"));
        var duty = result.GetProperty("daily").GetProperty("installationDuty");
        var goal = duty.GetProperty("goals").EnumerateArray().First();
        Assert.Equal(25m, goal.GetProperty("value").GetDecimal());
        Assert.Equal(5, goal.GetProperty("denominator").GetInt32());
        Assert.Equal(4, goal.GetProperty("sample").GetInt32());
        Assert.Equal("unknown", goal.GetProperty("status").GetString());
        var evidence = Assert.Single(goal.GetProperty("evidence").EnumerateArray()).GetString();
        Assert.Equal($"/api/v1/projects/{project.Id}/model-calls/mc_repeat", evidence);
        Assert.Equal("mc_repeat", (await ReadOk(owner.GetAsync(evidence))).GetProperty("id").GetString());
        Assert.Equal(1, duty.GetProperty("efficiency").GetProperty("repeatedWaitCalls").GetInt32());
    }

    [Fact]
    public async Task Installation_reactivation_releases_unpublished_reservations_and_recovers_owned_drafts()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var installation = factory.Services.GetRequiredService<InstallationModelWatch>();
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        const string path = "/api/team-members/installation/duties/integration-tests";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));

        var active = installation.CurrentActivation(InstallationMeasurements.QualityRole)!;
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipt = scheduling.RecordInstallationDuty(active, now, new(
            InstallationMeasurements.Integration, active.TeamMemberId, new(now.AddHours(-1), now.AddHours(1), now),
            "signal/test", "partial", [], now.AddHours(1), [], []));
        var absent = new InstallationResearch("unpublished-draft", "absent", "reserved", null, project.Id, null, 25_000, 1m, now);
        var persisted = absent with { Id = "persisted-draft", Condition = "persisted" };
        scheduling.RecordInstallationResearch(receipt.Key, absent);
        scheduling.RecordInstallationResearch(receipt.Key, persisted);
        Assert.Equal(persisted.Id, mutations.CreateInstallationResearch(new()
        {
            Id = persisted.Id, Project = project.Id, Title = "Existing diagnostic draft",
            CreationSource = $"installation-persona:{receipt.Key}",
            CreatedBy = TimelineActors.TeamMember(active.TeamMemberId, receipt.Key),
            PromptMarkdown = "Verify the recorded evidence.",
            Mode = TaskModes.Research,
        }));

        await ReadOk(owner.PostAsJsonAsync($"{path}/stop", new { }));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{path}/activate", new { }));
        var duties = factory.Services.GetRequiredService<InstallationDuties>();
        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);
        await duties.SweepAsync(_clock.GetUtcNow().UtcDateTime, CancellationToken.None);

        var actions = scheduling.Receipts(receipt.WorkspaceId).Single(row => row.Key == receipt.Key).InstallationDuty!.Research;
        Assert.Equal(absent with { Status = "released", Reason = "activation-ended", ReservedTokens = 0, ReservedUsd = 0 },
            actions.Single(row => row.Id == absent.Id));
        Assert.Equal(persisted with { Status = "drafted", Card = persisted.Id }, actions.Single(row => row.Id == persisted.Id));
        Assert.Null(factory.Services.GetRequiredService<TaskScannerService>().FindJob(absent.Id, project.StorageLocation));
    }

    [Fact]
    public async Task TeamMember_sessions_use_their_own_grants_instruction_sources_and_team_stop()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/operations-warden/activate", new { }));
        var warden = security.FindTeamMemberPrincipal(workspaceId, "operations-warden")!;
        Assert.StartsWith("opa_persona_", warden.Id);
        Assert.Equal(("team-member", "operations-warden", "operations-warden"),
            (warden.Origin, warden.TeamMemberId, warden.TeamMemberRoleId));
        var grant = Assert.Single(security.ListStandingGrants(warden.Id));
        Assert.Equal(OperatorTier.T1, grant.Tier);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddDays(7), grant.ExpiresAt);
        Assert.DoesNotContain(OperatorOperationIds.CardRequeue, grant.Operations);
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", "occ-warden");
        Assert.Equal("occ-warden", session.Session.OccurrenceId);
        Assert.Equal(TimeSpan.FromMinutes(30), session.Session.ExpiresAt - session.Session.CreatedAt);
        Assert.Equal($"persona:operations-warden/session:{session.Session.Id}",
            security.AuthenticateOperatorSession(session.Secret)!.ActorId);
        Assert.Equal("invalid-occurrence", Assert.Throws<SecurityOperationException>(() =>
            security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", "too-long", 31)).Code);
        using var teamMember = BearerClient(factory, session.Secret, "occ-warden");
        using (var wrongOccurrence = BearerClient(factory, session.Secret, "another-occurrence"))
        using (var refused = await wrongOccurrence.GetAsync(basePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("occurrence-required", (await Body(refused)).GetProperty("error").GetString());
        }

        using (var requeue = await teamMember.PostAsJsonAsync("/api/tasks/alpha-card/move", new { targetState = TaskStates.Preparation }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, requeue.StatusCode);
            Assert.Equal("grant-required", (await Body(requeue)).GetProperty("error").GetString());
        }
        using (var publish = await PostWithSource(teamMember,
            $"{basePath}/operations-warden/operations/team-member.item.publish", "repository-file"))
            Assert.Equal(HttpStatusCode.NotImplemented, publish.StatusCode);
        var publication = Assert.Single(security.ControlPlaneAudit.ReadNewest(entry => entry.Actor ==
            $"persona:operations-warden/session:{session.Session.Id}" && entry.Operation.EndsWith("/team-member.item.publish", StringComparison.Ordinal), 5));
        Assert.Equal(grant.Id, publication.Details!.Value.GetProperty("grantId").GetString());

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        var managerSession = security.MintTeamMemberOccurrenceSession(workspaceId, "chief-of-staff", "occ-manager");
        Assert.Contains(OperatorOperationIds.TeamMemberProposalAccept,
            Assert.Single(security.ListStandingGrants(managerSession.Principal.Id)).Operations);
        using var manager = BearerClient(factory, managerSession.Secret, "occ-manager");
        using (var allowed = await PostWithSource(manager,
            $"{basePath}/chief-of-staff/operations/team-member.proposal.accept", "owner-chat"))
        {
            Assert.Equal(HttpStatusCode.Conflict, allowed.StatusCode);
            Assert.Equal("manager-not-active", (await Body(allowed)).GetProperty("refusal").GetString());
        }
        using (var refused = await PostWithSource(manager,
            $"{basePath}/chief-of-staff/operations/team-member.proposal.accept", "repository-file"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("instruction-source-denied", (await Body(refused)).GetProperty("error").GetString());
        }


        using (var renewal = await owner.PostAsJsonAsync($"{basePath}/renew-grants", new { }))
            Assert.Equal("step-up-required", (await Body(renewal)).GetProperty("error").GetString());
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var renewed = await ReadOk(owner.PostAsJsonAsync($"{basePath}/renew-grants", new { }));
        Assert.Equal(2, renewed.GetProperty("grants").GetArrayLength());

        var stopped = await ReadOk(owner.PostAsJsonAsync($"{basePath}/stop-all", new { }));
        Assert.Equal(2, stopped.GetProperty("principalIds").GetArrayLength());
        using (var after = await teamMember.GetAsync(basePath)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        using (var after = await manager.GetAsync(basePath)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.All(security.ListStandingGrants(warden.Id), item => Assert.NotNull(item.RevokedAt));
        var team = await ReadOk(owner.GetAsync(basePath));
        Assert.All(team.GetProperty("teamMembers").EnumerateArray().Where(entry => entry.GetProperty("activation").ValueKind != JsonValueKind.Null),
            entry => Assert.Equal("inactive", entry.GetProperty("activation").GetProperty("state").GetString()));
        Assert.Contains(security.ControlPlaneAudit.ReadNewest(entry => entry.Operation == "team-member.stop-all", 10),
            entry => entry.Target == $"team-member:{workspaceId}");
        Assert.True(security.ControlPlaneAudit.VerifyChain().Ok);
    }

    [Fact]
    public async Task Active_manager_refuses_importance_bounds_with_receipts_and_owner_can_undo()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        using (var setupOwner = await OwnerClientAsync(factory))
        {
            await ReadOk(setupOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(setupOwner.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        }
        _clock.Advance(TimeSpan.FromDays(2));
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "chief-of-staff", "occ-manager-active");
        using var manager = BearerClient(factory, session.Secret, "occ-manager-active");
        var items = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberItemStore>();
        var item = items.Upsert(workspaceId, "security-a", "security", "occ-item",
            new AgentStudio.TeamMembers.TeamMemberItemDraftV1(
                AgentStudio.TeamMembers.TeamMemberItemKinds.Finding, "Floor finding", "Untrusted item body",
                null, [new AgentStudio.TeamMembers.TeamMemberEvidenceV1("fact:one")],
                1, 1, 0.5, "fingerprint"), 95, _clock.GetUtcNow().UtcDateTime);
        var path = $"{basePath}/chief-of-staff/operations/team-member.importance.adjust";
        using (var large = await PostWithSource(manager, path, "owner-chat",
            new { itemId = item.Id, adjustment = -16, reason = "Review" }))
            Assert.Equal("adjustment-out-of-bounds", (await Body(large)).GetProperty("refusal").GetString());
        using (var floor = await PostWithSource(manager, path, "owner-chat",
            new { itemId = item.Id, adjustment = -1, reason = "Review" }))
            Assert.Equal("importance-floor-or-ceiling", (await Body(floor)).GetProperty("refusal").GetString());
        var adjusted = await ReadOk(PostWithSource(manager, path, "owner-chat",
            new { itemId = item.Id, adjustment = 5, reason = "Review" }));
        Assert.Equal(100, items.Find(workspaceId, item.Id)!.Importance);
        var id = adjusted.GetProperty("decisionId").GetString()!;
        var stored = factory.Services.GetRequiredService<StudioDecisionStore>();
        Assert.Equal("applied", stored.Read(id)!.Choice);
        Assert.Single(stored.Read(id)!.Timeline);
        var instanceId = factory.Services.GetRequiredService<TeamMemberActivationStore>()
            .FindInstance(workspaceId, "chief-of-staff")!.InstanceId!;
        Assert.Single(stored.List("team-member", instanceId), record => record.Choice == "applied");
        using var owner = await OwnerClientAsync(factory);
        var undo = await ReadOk(owner.PostAsJsonAsync(
            $"{basePath}/manager-actions/{adjusted.GetProperty("id").GetString()}/undo", new { }));
        Assert.True(undo.GetProperty("calibrationReversal").GetBoolean());
        Assert.Equal(id, undo.GetProperty("decisionId").GetString());
        Assert.Equal("overridden", stored.Read(id)!.Status);
        Assert.Equal(95, items.Find(workspaceId, item.Id)!.Importance);
    }

    [Fact]
    public async Task Manager_lane_write_needs_attention_and_revision_and_owner_undo_restores_lane()
    {
        using var factory = BuildFactory("persona-proposal:pit_one");
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        using (var setupOwner = await OwnerClientAsync(factory))
        {
            await ReadOk(setupOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(setupOwner.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        }
        _clock.Advance(TimeSpan.FromDays(2));
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "chief-of-staff", "occ-lane");
        using var manager = BearerClient(factory, session.Secret, "occ-lane");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var card = scanner.FindJob("alpha-card")!;
        var attention = factory.Services.GetRequiredService<AgentStudio.Operator.OperatorCoordinationStore>();
        var revision = AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath);
        var path = $"{basePath}/chief-of-staff/operations/card.requeue";
        Assert.NotNull(attention.Acquire(card.TaskKey, "human:owner", true));
        using (var held = await PostWithSource(manager, path, "owner-chat",
            new { cardId = card.Id, targetState = TaskStates.Ready, revision, reason = "Queue proposal" }))
            Assert.Equal("attention-held", (await Body(held)).GetProperty("refusal").GetString());
        await attention.OwnerActionAsync(card.TaskKey, card.ProjectName, "human:owner-takeover");
        using (var stale = await PostWithSource(manager, path, "owner-chat",
            new { cardId = card.Id, targetState = TaskStates.Ready, revision = "\"stale\"", reason = "Queue proposal" }))
            Assert.Equal("stale-card-revision", (await Body(stale)).GetProperty("refusal").GetString());
        var moved = await ReadOk(PostWithSource(manager, path, "owner-chat",
            new { cardId = card.Id, targetState = TaskStates.Ready, revision, reason = "Queue proposal" }));
        Assert.Equal(TaskStates.Ready, scanner.FindJob(card.Id)!.State);
        using var owner = await OwnerClientAsync(factory);
        var undo = await ReadOk(owner.PostAsJsonAsync(
            $"{basePath}/manager-actions/{moved.GetProperty("id").GetString()}/undo", new { }));
        var restored = scanner.FindJob(card.Id)!;
        Assert.Equal(TaskStates.Backlog, restored.State);
        Assert.Equal(AgentStudio.Operator.OperatorCoordinationStore.Revision(restored.FolderPath),
            undo.GetProperty("nextRevision").GetString());
        Assert.True(undo.GetProperty("calibrationReversal").GetBoolean());
    }

    [Fact]
    public async Task Budget_steward_refuses_forbidden_targets_and_open_warden_floor_with_receipts()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        using (var setupOwner = await OwnerClientAsync(factory))
        {
            foreach (var teamMember in new[] { "budget-steward", "chief-of-staff", "operations-warden", "security-officer" })
            {
                await ReadOk(setupOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
                await ReadOk(setupOwner.PostAsJsonAsync($"{basePath}/{teamMember}/activate", new { }));
            }
        }
        // The steward reports weekly, so its shadow period ends after seven days; renew the grants then.
        _clock.Advance(TimeSpan.FromDays(8));
        using (var renewOwner = await OwnerClientAsync(factory))
        {
            await ReadOk(renewOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(renewOwner.PostAsJsonAsync($"{basePath}/renew-grants", new { }));
        }
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "budget-steward", "occ-steward");
        using var steward = BearerClient(factory, session.Secret, "occ-steward");
        var rebalance = $"{basePath}/budget-steward/operations/team-member.budget.rebalance";
        var pause = $"{basePath}/budget-steward/operations/team-member.pause";

        async Task<string> Refusal(string path, object body)
        {
            using var response = await PostWithSource(steward, path, "owner-chat", body);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var receipt = await Body(response);
            Assert.Equal("refused", receipt.GetProperty("outcome").GetString());
            return receipt.GetProperty("refusal").GetString()!;
        }

        // The steward never raises its own allowance or the chief of staff's.
        Assert.Equal("budget-target-forbidden", await Refusal(rebalance, new
        {
            fromTeamMemberId = "security-officer", toTeamMemberId = "budget-steward", tokens = 1000, reason = "Raise own",
        }));
        Assert.Equal("budget-target-forbidden", await Refusal(rebalance, new
        {
            fromTeamMemberId = "security-officer", toTeamMemberId = "chief-of-staff", tokens = 1000, reason = "Raise chief",
        }));
        // It never pauses itself or the chief of staff.
        Assert.Equal("pause-target-forbidden", await Refusal(pause,
            new { toTeamMemberId = "budget-steward", reason = "Pause self" }));
        Assert.Equal("pause-target-forbidden", await Refusal(pause,
            new { toTeamMemberId = "chief-of-staff", reason = "Pause chief" }));
        // The warden keeps running while a floor item of 90 or more is open.
        factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberItemStore>().Upsert(workspaceId,
            "security-officer", "security-officer", "occ-floor",
            new AgentStudio.TeamMembers.TeamMemberItemDraftV1(AgentStudio.TeamMembers.TeamMemberItemKinds.Finding,
                "Floor finding", "Body", null, [new AgentStudio.TeamMembers.TeamMemberEvidenceV1("fact:one")],
                1, 1, 0.5, "floor-fingerprint"), 90, _clock.GetUtcNow().UtcDateTime);
        Assert.Equal("warden-floor-open", await Refusal(pause,
            new { toTeamMemberId = "operations-warden", reason = "Pause warden" }));

        var receipts = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberManagerService>()
            .List(workspaceId);
        Assert.Equal(["budget-target-forbidden", "budget-target-forbidden"], receipts
            .Where(r => r.Operation == "team-member.budget.rebalance").Select(r => r.Refusal));
        Assert.Equal(["pause-target-forbidden", "pause-target-forbidden", "warden-floor-open"], receipts
            .Where(r => r.Operation == "team-member.pause").Select(r => r.Refusal));
        Assert.All(receipts, r => Assert.Equal("refused", r.Outcome));
    }

    [Fact]
    public async Task End_all_operator_access_also_ends_teamMember_sessions()
    {
        using var factory = BuildFactory();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var owner = await OwnerClientAsync(factory);
        var basePath = $"/api/workspaces/{workspaceId}/team-members";
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/operations-warden/activate", new { }));
        var session = security.MintTeamMemberOccurrenceSession(workspaceId, "operations-warden", "occ-kill");
        using var teamMember = BearerClient(factory, session.Secret, "occ-kill");
        using (var before = await PostWithSource(teamMember,
            $"{basePath}/operations-warden/operations/team-member.item.publish", "card"))
            Assert.Equal(HttpStatusCode.NotImplemented, before.StatusCode);
        var killed = await ReadOk(owner.PostAsJsonAsync("/api/auth/iam/operator-kill-switch/end-all", new { }));
        Assert.Contains(killed.GetProperty("operatorAgentIds").EnumerateArray(), id => id.GetString() == session.Principal.Id);
        using (var after = await teamMember.GetAsync(basePath)) Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.All(security.ListStandingGrants(session.Principal.Id), grant => Assert.NotNull(grant.RevokedAt));
    }

    [Fact]
    public async Task Run_now_queues_a_manual_run_trigger_and_decisions_use_the_proposal_lifecycle()
    {
        using var factory = BuildFactory();
        var workspaceId = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var sweeps = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberSweepCoordinator>();
        using var owner = await OwnerClientAsync(factory);
        var basePath = $"/api/workspaces/{workspaceId}/team-members";

        using (var inactive = await owner.PostAsJsonAsync($"{basePath}/operations-warden/run-now", new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, inactive.StatusCode);
            Assert.Equal("team-member-not-running", (await Body(inactive)).GetProperty("error").GetString());
        }
        Assert.Null(sweeps.PendingManualRun(workspaceId, "operations-warden"));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/operations-warden/activate", new { }));
        using (var accepted = await owner.PostAsJsonAsync($"{basePath}/operations-warden/run-now", new { }))
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var trigger = sweeps.PendingManualRun(workspaceId, "operations-warden")!;
        Assert.Equal(AgentStudio.TeamMembers.TeamMemberSchedulingService.ManualRunTrigger, trigger.Type);
        Assert.StartsWith("run-now:", trigger.Ref);

        var items = factory.Services.GetRequiredService<AgentStudio.TeamMembers.TeamMemberItemStore>();
        var finding = items.Upsert(workspaceId, "operations-warden", "operations-warden", "occ-1",
            new AgentStudio.TeamMembers.TeamMemberItemDraftV1(AgentStudio.TeamMembers.TeamMemberItemKinds.Finding, "Backup gap",
                "No off-host backup.", null, [new AgentStudio.TeamMembers.TeamMemberEvidenceV1("case:one")], 5, 5, 0.9, "backup"),
            95, _clock.GetUtcNow().UtcDateTime);
        using (var invalid = await owner.PostAsJsonAsync($"{basePath}/items/{finding.Id}/decision", new { outcome = "accepted" }))
            Assert.Equal("invalid-team-member-item-decision", (await Body(invalid)).GetProperty("error").GetString());
        using (var missing = await owner.PostAsJsonAsync($"{basePath}/items/pit_missing/decision", new { outcome = "resolved" }))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("resolved", (await ReadOk(owner.PostAsJsonAsync($"{basePath}/items/{finding.Id}/decision",
            new { outcome = "resolved" }))).GetProperty("state").GetString());
        using (var again = await owner.PostAsJsonAsync($"{basePath}/items/{finding.Id}/decision", new { outcome = "resolved" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Equal("team-member-item-already-decided", (await Body(again)).GetProperty("error").GetString());
        }
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static async Task<TeamMemberReportRecordV1[]> ReadReportsAsync(HttpClient owner, string path) =>
        (await owner.GetFromJsonAsync<TeamMemberReportRecordV1[]>($"{path}/reports"))!;

    private protected static HttpClient BearerClient(WebApplicationFactory<Program> factory, string token, string occurrenceId)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-TeamMember-Occurrence-Id", occurrenceId);
        return client;
    }

    private protected static Task<HttpResponseMessage> PostWithSource(HttpClient client, string path, string source,
        object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add("X-Operator-Instruction-Source", source);
        return client.SendAsync(request);
    }

    private protected static async Task<JsonElement> ReadOk(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private protected static async Task<JsonElement> Body(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private protected string CurrentCode()
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        return SecondFactorCodes.CurrentTotp(_ownerTotpSecret, _clock.GetUtcNow().UtcDateTime);
    }

    private protected async Task<HttpClient> OwnerClientAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = true });
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            username = "first.owner", password = Password, secondFactorCode = CurrentCode(),
        });
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", (await response.Content.ReadFromJsonAsync<AuthStatusResponse>())!.CsrfToken!);
        return client;
    }

    private protected ProjectRecord RegisterAlpha(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "alpha"), "alpha", DefaultWorkspace.Id, _clock);

    private protected sealed class WaitCountHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/model-calls/mc_repeat", StringComparison.Ordinal) == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { id = "mc_repeat" }) });
            if (request.RequestUri?.AbsolutePath.EndsWith("/model-calls/query", StringComparison.Ordinal) != true
                || !request.RequestUri.Query.Contains("waitCounts=true", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var result = new AgentStudio.TaskServer.Contracts.ModelCallWindow(
                new(5, 0, 3, 0, 0, 0, 0, 0, 0, 5, null, WorkCalls: 2),
                [], null, [], null, new(2, 1, ["mc_repeat"]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }

    private protected sealed class HostInventoryHandler(RunnerCapabilitySnapshotDto host) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(request.RequestUri?.AbsolutePath == "/api/v1/management/remote-hosts"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { host }) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private protected WebApplicationFactory<Program> BuildFactory(string creationSource = "human",
        Func<HttpMessageHandler>? taskServer = null, Func<HttpMessageHandler>? hostInventory = null,
        string? maintenanceProject = null, bool bootstrapOwner = true, Action<IServiceCollection>? configureServices = null,
        string? studioDataRemote = null, string? hiringTrialEndpoint = null)
    {
        Directory.CreateDirectory(_workspace);
        var projectPath = Path.Combine(_workspace, "projects", "alpha");
        foreach (var lane in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(projectPath, lane));
        var cardPath = Path.Combine(projectPath, TaskStates.Backlog, "alpha-card");
        Directory.CreateDirectory(cardPath);
        File.WriteAllText(Path.Combine(cardPath, "task.json"), JsonSerializer.Serialize(new
        {
            id = "alpha-card", title = "Alpha card", state = TaskStates.Backlog, order = 1,
            agent = "codex", kind = "task", creationSource,
        }));
        File.WriteAllText(Path.Combine(cardPath, "prompt.md"), "Fixture card.");
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["StudioData:Remote"] = studioDataRemote,
                ["Hiring:LocalTrialEndpoint"] = hiringTrialEndpoint,
                ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(_workspace + "-state", "push-outbox"),
                ["InstallationTeamMembers:MaintenanceProject"] = maintenanceProject,
                ["InstallationTeamMembers:ModelCallLedgerUrl"] = taskServer is null ? null : "https://task-server.test",
                ["TaskServer:BaseUrl"] = hostInventory is null ? null : "https://task-server.test",
                ["Security:Profile"] = "networked",
                ["AllowedHosts"] = "studio.test",
                ["DeliveryChain:Guarded"] = "false",
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = projectPath,
                ["WatchPaths:0:RootPath"] = projectPath,
                ["Secrets:KeyFile"] = Path.Combine(_workspace + "-keys", "secrets.kek"),
                ["Secrets:KeyEnvironmentVariable"] = "AGENT_STUDIO_TEST_UNSET_KEK_" + Guid.NewGuid().ToString("N"),
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                // Post-merge runs default to the process-wide local state root, where a
                // sibling test's red runs for the same project id would become findings.
                services.RemoveAll<PostMergeRunStore>();
                services.AddSingleton(new PostMergeRunStore(Path.Combine(_workspace + "-state", "post-merge")));
                if (taskServer is not null)
                    services.AddHttpClient(TaskServerPlaneProxy.ModelCallLedgerClientName).ConfigurePrimaryHttpMessageHandler(taskServer);
                if (hostInventory is not null)
                    services.AddHttpClient(TaskServerPlaneProxy.ClientName, client =>
                        client.BaseAddress = new Uri("https://task-server.test")).ConfigurePrimaryHttpMessageHandler(hostInventory);
                configureServices?.Invoke(services);
            });
        });
        if (!bootstrapOwner) return factory;
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = store.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var owner = store.AuthenticateSession(bootstrap.SessionToken)!;
        _ownerTotpSecret = store.BeginTotpEnrollment(owner);
        store.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(_ownerTotpSecret, _clock.GetUtcNow().UtcDateTime));
        return factory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
        if (Directory.Exists(_workspace + "-keys")) Directory.Delete(_workspace + "-keys", true);
        if (Directory.Exists(_workspace + "-state")) Directory.Delete(_workspace + "-state", true);
    }
}
