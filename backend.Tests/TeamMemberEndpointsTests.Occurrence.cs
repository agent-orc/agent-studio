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

// clock-independent: the dates meet only the FakeTimeProvider _clock of TeamMemberEndpointsTests.
/// <summary>
/// Team member occurrences: scheduled and fleet reports, host claims, model
/// admission, activation, benchmarks, deployment hosting, the platform and
/// release roles, member chat and production promotion.
/// </summary>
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
                    new(CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth", "ready"),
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
            // The team pool gets one tenth of the workspace limit. Let it cover the active allowance.
            quota.SetLimits(workspaceId, null, new QuotaLimits(10L * activation.Allowance.TokensPerWeek, null, null));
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

    [Theory]
    [InlineData(4_000)]
    [InlineData(60_000)]
    public async Task Session_size_is_resolved_before_claim_and_source_evidence_is_frozen(int additionLength)
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var created = await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/instances",
            new TeamMemberCreateRequest("quality-lead", new(TeamMemberPlaces.Project, project.Id))));
        var member = created.Deserialize<TeamMemberActivationV1>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var now = _clock.GetUtcNow().UtcDateTime;
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var receipt = Assert.Single(scheduling.Sweep(workspace, now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [member.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "manual")],
            }, _ => new(WorkspaceQuotaPolicy.Ok, true, ["runner"], true)), row => row.State == TeamMemberOccurrenceStates.Admitted);
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var cards = Enumerable.Range(1, 60).Select(index => new TeamMemberGroundsSourceV1(
            $"card:{index}", "card", project.DisplayName, index, "test " + new string('!', 295), false) { Area = "tests.gaps" });
        var omitted = new List<string>();
        var sources = TeamMemberOccurrenceService.SelectSources(member, cards, 0, omitted);
        Assert.Equal(60, sources.Count + omitted.Count);
        var grounds = occurrences.BuildGrounds(receipt, member, now, historySupported: true) with
        {
            Sources = sources, OmittedSources = omitted, OmittedSourceCount = omitted.Count,
        };
        // Supply the rendered text directly because the project rule loader skips an oversized addition.
        var guide = services.GetRequiredService<CardWritingGuide>().RenderForAuthor(project.DisplayName) +
            "\n" + new string('!', additionLength) + "\n\n";
        var session = occurrences.PrepareForClaim(receipt, member, grounds, new string('!', 5_000), guide, now);
        if (additionLength == 60_000)
        {
            Assert.Null(session);
            var reopened = new TeamMemberSchedulingService(services.GetRequiredService<IConfiguration>());
            var failed = Assert.Single(reopened.Receipts(workspace), row => row.Key == receipt.Key);
            Assert.Equal((TeamMemberOccurrenceStates.Failed, "session-instructions-too-long"), (failed.State, failed.Reason));
            Assert.Null(failed.ClaimToken);
            Assert.Null(failed.GroundsDigest);
            Assert.Null(reopened.Claim(workspace, receipt.Key, "runner", now, "digest", "model"));
            return;
        }

        Assert.NotNull(session);
        var lease = session.CreateLease(member, "claim", "model", "low", false, "session", [], "host", "codex");
        Assert.NotEmpty(session.Grounds.Sources);
        Assert.Equal("card:60", session.Grounds.Sources[0].Ref);
        Assert.True(TeamMemberLeaseProtocol.EstimateInputTokens(lease.Prompt) <= lease.MaxInputTokens);
        Assert.Equal(session.Instructions + TeamMemberOccurrenceService.PromptGrounds(session.Grounds), lease.Prompt);
        var dropped = grounds.Sources.Skip(session.Grounds.Sources.Count).Select(source => source.Ref).ToArray();
        Assert.NotEmpty(dropped);
        Assert.Equal(dropped.Concat(grounds.OmittedSources), session.Grounds.OmittedSources);
        Assert.Equal(session.Grounds.OmittedSources.Count, session.Grounds.OmittedSourceCount);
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
        Assert.Null(sweeps.RequestRun(workspace, "budget-steward", now).Refusal);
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

        var profileUrl = $"/api/workspaces/{workspace}/team-members/instances/{cost.InstanceId}/profile";
        var unused = await ReadOk(owner.GetAsync(profileUrl));
        Assert.Equal(0, unused.GetProperty("models").GetArrayLength());
        Assert.Equal(CodexCliRelease.Gpt62Sol, unused.GetProperty("plannedModel").GetProperty("model").GetString());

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
        var profile = await ReadOk(owner.GetAsync(profileUrl));
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("plannedModel").ValueKind);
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
        _clock.Advance(TimeSpan.FromDays(14));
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
                new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", Version: CodexCliRelease.Gpt62MinimumVersion),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, CodexCliRelease.Gpt62Astra), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, CodexCliRelease.Gpt62Sol), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1),
                new(CapabilityProtocol.CliExecution(CliTypes.Claude), "cli-execution", Version: "2.1.293"),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Claude), "provider-auth", "ready"),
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
        Assert.Equal(CodexCliRelease.Gpt62Sol, modelRoute.GetProperty("effective").GetProperty("model").GetString());
        Assert.Equal("Balanced", modelRoute.GetProperty("teamMemberRouting").GetProperty("category").GetString());
        Assert.Contains("Newest eligible release", modelRoute.GetProperty("reason").GetString());

        var sweeps = services.GetRequiredService<TeamMemberSweepCoordinator>();
        Assert.Null(sweeps.RequestRun(workspace, "operations-warden", now).Refusal);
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
        Assert.Equal(CodexCliRelease.Gpt62Astra, lease.GetProperty("model").GetString());
        var receipt = Assert.Single(services.GetRequiredService<TeamMemberSchedulingService>().Receipts(workspace),
            row => row.Key == admitted.Key);
        Assert.Equal(("codex", CodexCliRelease.Gpt62Astra, "high"), (receipt.CliType, receipt.Model, receipt.ThinkingLevel));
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
                    new(CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth", "ready"),
                    new(CapabilityProtocol.ModelAcceptance("claude", ClaudeCliRelease.Haiku55),
                        "model-acceptance", acceptance, CredentialGeneration: "login-1",
                        CredentialObservedAt: now, ProbeSequence: generation),
                ]));

        Advertise("2.1.292", "ready", 1);
        Assert.Null(sweeps.RequestRun(workspace, "operations-warden", now).Refusal);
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
        var skipped = Assert.Single(scheduling.Receipts(workspace), row => row.Key == admitted.Key);
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, "no-model-route"), (skipped.State, skipped.NoCalls[^1].Reason));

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
    public async Task Fleet_session_on_a_host_without_diagnosis_stays_admitted_without_a_report()
    {
        using var factory = BuildFactory();
        var (workspace, activation, now) = await ActivateFleetAsync(factory);
        var (occurrences, scheduling, reports, _, _) = FleetStores(factory, workspace);
        const string instance = "fleet-instance";
        factory.Services.GetRequiredService<V1ReviewExecutorRegistry>().Register("runner", new RegisterRunnerRequest(
            "runner", "host-a", instance, "test", TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        var admitted = ScheduleFleet(scheduling, workspace, activation, now);

        Assert.Null(await occurrences.ClaimAsync(new("runner", instance), now, default));
        await occurrences.PublishRefusalsAsync([], now, default);

        var skipped = Assert.Single(scheduling.Receipts(workspace));
        Assert.Equal((admitted.Key, TeamMemberOccurrenceStates.Admitted, admitted.ReservedTokens, "fleet-diagnosis-not-supported"),
            (skipped.Key, skipped.State, skipped.ReservedTokens, Assert.Single(skipped.NoCalls).Reason));
        Assert.Empty(reports.List(workspace));

        // Nobody took it: the reservation is free and the stub names the condition.
        var failed = Assert.Single(scheduling.Sweep(workspace, now.AddMinutes(30), null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => new(WorkspaceQuotaPolicy.Ok, true, ["runner"], true)));
        Assert.Equal(("runner-lease-unclaimed", 0), (failed.Reason, failed.ReservedTokens));
        await occurrences.PublishRefusalsAsync([failed], now.AddMinutes(30), default);
        Assert.Equal("fleet-diagnosis-not-supported", Assert.Single(reports.List(workspace)).Reason);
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

    [Fact]
    public async Task Reply_after_the_member_was_paused_mid_run_is_refused_and_still_counts_its_tokens()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var team = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var quality = await CreateNoteTeamMember(owner, team + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var scheduling = factory.Services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = factory.Services.GetRequiredService<TeamMemberOccurrenceService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var admitted = Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [quality],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [quality.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "mid-run-pause")],
            }, _ => new("ok", true, ["runner"], true)));
        var area = quality.Scope.Areas[0];
        var grounds = new TeamMemberGroundsV1(1, admitted.Key, quality.TeamMemberId, quality.RoleId!, project.WorkspaceId,
            quality.DescriptorRevision, quality.DescriptorDigest,
            [new("card:ALPHA-1", "card", project.DisplayName, 100, "Quality evidence.", true) { Area = area }], admitted.TriggerRefs)
            { ActivationRevision = quality.ActivationRevision, AllowedAreas = [area] };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var body = JsonSerializer.Serialize(grounds, json);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var claim = scheduling.Claim(project.WorkspaceId, admitted.Key, "runner", now, digest, "model")!;
        var groundsDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
        Directory.CreateDirectory(groundsDir);
        File.WriteAllText(Path.Combine(groundsDir, claim.ClaimToken + ".json"), body);

        // The owner pauses the member while its claimed session is still in flight.
        await ReadOk(owner.PostAsJsonAsync($"{team}/instances/{quality.InstanceId}/pause", new { }));

        var response = new TeamMemberOccurrenceResponseV1([]) { Status = "good", StatusReason = "Late reply." };
        var completion = new TeamMemberLeaseCompletion("runner", project.WorkspaceId, claim.Key, claim.ClaimToken!,
            true, JsonSerializer.Serialize(response, json), 100, 20, "model");
        Assert.Equal((false, "team-member-grant-or-activation-changed"),
            await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));

        var finished = Assert.Single(scheduling.Receipts(project.WorkspaceId));
        Assert.Equal((TeamMemberOccurrenceStates.Failed, "team-member-grant-or-activation-changed", 100L, 20L),
            (finished.State, finished.Reason, finished.InputTokens, finished.OutputTokens));
        Assert.Empty(await ReadReportsAsync(owner, team));
    }
}
