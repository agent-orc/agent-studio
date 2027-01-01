using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Warden_counts_calibration_then_runs_two_budgeted_alarms_across_restart()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/operations-warden/activate", new { }));
        var activation = services.GetRequiredService<TeamMemberActivationStore>().List(workspace).TeamMembers
            .Single(row => row.Descriptor.Id == "operations-warden").Activation!;
        var digests = services.GetRequiredService<ToolUseDigestStore>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var deployed = digests.DeployedAt;
        DateTime Now() => _clock.GetUtcNow().UtcDateTime;
        async Task RenewGrant()
        {
            using var current = await OwnerClientAsync(factory);
            await ReadOk(current.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(current.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/renew-grants", new { }));
            activation = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, activation.InstanceId!)!;
        }

        ToolUseDigest Row(int i) => new()
        {
            AttemptId = "crossing-" + i, TaskKey = "AGT-1", WatchPath = project.StorageLocation,
            StartedAt = Now().AddMinutes(-5), ComputedAt = Now(),
            CheckCalls = 5, TimeoutReruns = [new("build", 1, 1)],
        };
        _clock.Advance(TimeSpan.FromDays(7));
        digests.AppendMany(Enumerable.Range(1, 21).Select(Row).ToArray());
        await RenewGrant();
        var calibration = digests.Outliers(deployed, Now());
        Assert.Equal(2, calibration.Count);
        Assert.Empty(TeamMemberSweepCoordinator.ToolUseAlarms(calibration, [project]));
        var weekly = new TeamMemberOccurrenceReceipt("test", workspace, activation.TeamMemberId,
            activation.Descriptor.Id, activation.DescriptorRevision, Now(), Now(), TeamMemberOccurrenceStates.Admitted,
            null, ["investigation"], "runner");
        var grounds = occurrences.BuildGrounds(weekly, activation, Now());
        Assert.Contains(grounds.Sources, source => source.Kind == "tool-use.calibration");
        var counts = TeamMemberOccurrenceService.CalibrationLine(grounds, [])!;
        Assert.Equal("tool-use", counts.Title);
        Assert.Contains("timeout-rerun-share 2", counts.Body);
        var measured = TeamMemberOccurrenceService.CalibrationLine(grounds, [counts with { Body = "Coverage complete." }])!;
        Assert.Equal(counts.Body + " Coverage complete.", measured.Body);

        _clock.Advance(TimeSpan.FromDays(7));
        await RenewGrant();
        var restarted = new ToolUseDigestStore(digests.Root, _clock);
        Assert.Equal(deployed, restarted.DeployedAt);
        restarted.AppendMany(Enumerable.Range(22, 22).Select(Row).ToArray());
        var all = restarted.Outliers(deployed, Now());
        Assert.Equal(5, all.Count);
        Assert.Empty(TeamMemberSweepCoordinator.ToolUseAlarms(all, []));
        var triggers = TeamMemberSweepCoordinator.ToolUseAlarms(all, [project]).ToArray();
        Assert.Equal(3, triggers.Length);
        var input = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            { [activation.InstanceId ?? activation.TeamMemberId] = triggers };
        for (var index = 0; index < 3; index++)
        {
            var sessions = scheduling.Sweep(workspace, Now(), null, [activation], input, _ => new("ok", true, ["runner"], true));
            foreach (var row in sessions.Where(r => r.State == TeamMemberOccurrenceStates.Admitted))
                scheduling.Complete(workspace, row.Key, 1, 1, 0, 0, null);
        }
        var alarms = scheduling.Receipts(workspace).Where(row => row.WakeCause == "alarm" &&
            TeamMemberSchedulingService.UsesSession(row)).ToArray();
        Assert.Equal(2, alarms.Length);
        Assert.All(alarms, row =>
        {
            Assert.Equal(TeamMemberOccurrenceStates.Completed, row.State);
            Assert.Equal("alarm", TeamMemberSchedulingService.SessionKind(row));
        });
        Assert.Equal(2, scheduling.Budget(workspace, Now(), null, [activation]).UsedSessions -
            scheduling.Receipts(workspace).Count(row => row.WakeCause != "alarm" && TeamMemberSchedulingService.UsesSession(row)));
        var alarm = occurrences.BuildGrounds(alarms[0], activation, Now());
        var evidence = Assert.Single(alarm.Sources, source => source.Kind == "tool-use.outlier");
        Assert.Equal(project.Id, evidence.Project);
        var prompt = TeamMemberOccurrenceService.PrepareSession(activation, alarm, "", "")!.Prompt;
        Assert.Contains("Inspect the measured tool-use.outlier", prompt);
        var selection = TeamMemberSessionKindSkills.Select(activation, TeamMemberSchedulingService.SessionKind(alarms[0]), "test");
        Assert.Equal("studio/tool-use-inspection", Assert.Single(selection!.Receipt.Candidates).SkillId);
        Assert.Contains("TASKBOARD-SKILL-TOOL-USE-INSPECTION", selection.PromptText);

        _clock.Advance(TimeSpan.FromDays(7));
        digests.AppendMany(Enumerable.Range(44, 20).Select(Row).ToArray());
        var next = digests.Outliers(TeamMemberSchedulingService.WeekStart(Now()), Now());
        input[activation.InstanceId ?? activation.TeamMemberId] = TeamMemberSweepCoordinator.ToolUseAlarms(next, [project]).ToArray();
        Assert.Single(scheduling.Sweep(workspace, Now(), null, [activation], input, _ => new("ok", true, ["runner"], true)),
            row => row.WakeCause == "alarm" && row.State == TeamMemberOccurrenceStates.Admitted);
    }

    [Fact]
    public async Task Warden_evidence_is_scoped_bounded_and_reads_require_the_live_lease_and_grant()
    {
        const string role = "operations-warden";
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var team = $"/api/workspaces/{workspace}/team-members";
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{team}/{role}/activate", new { }));
        var activation = services.GetRequiredService<TeamMemberActivationStore>().List(workspace).TeamMembers
            .Single(row => row.Descriptor.Id == role).Activation!;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("tool-use-runner", [RunnerScopes.Claim], null, null)).Code);
        using var client = factory.CreateClient(new() { BaseAddress = new("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);

        var now = _clock.GetUtcNow().UtcDateTime;
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var admitted = Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.InstanceId ?? activation.TeamMemberId] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "tool-use-test")],
            }, _ => new("ok", true, [runner.Runner.Id], true)),
            row => row.State == TeamMemberOccurrenceStates.Admitted);
        var digests = services.GetRequiredService<ToolUseDigestStore>();
        ToolUseDigest Row(int days, string id, string path) => new()
        {
            AttemptId = id, TaskKey = "AGT-7", WatchPath = path, StartedAt = admitted.WindowEndUtc.AddDays(-days),
            CheckCalls = days == 1 ? 9 : 10,
            TimeoutReruns = [new("build", 1, 1)],
            Waste = Enumerable.Range(1, 25).Select(n => new ToolUseWaste("check-" + n + new string('x', 90),
                "shell", n, n)).ToList(),
        };
        digests.AppendMany([Row(1, "current-run", project.StorageLocation), Row(8, "prior-run", project.StorageLocation),
            Row(3, "other-run", project.StorageLocation + "-outside"), Row(15, "older-run", project.StorageLocation)]);
        var without = occurrences.BuildGrounds(admitted, activation with
        {
            Operations = activation.Operations.Where(op => op != OperatorOperationIds.ToolUseRead).ToArray(),
        }, now, toolUseReadSupported: true);
        Assert.DoesNotContain(without.Sources, source => source.Kind == "tool-use-digest");
        var narrowed = occurrences.BuildGrounds(admitted, activation with
        {
            Scope = activation.Scope with { Areas = ["operations.backups"] },
        }, now);
        Assert.DoesNotContain(narrowed.Sources, source => source.ToolUseDigest is not null);
        var weekly = admitted with { TriggerRefs = ["investigation"] };
        var facts = occurrences.BuildGrounds(weekly, activation, now);
        Assert.Equal(70, Assert.Single(facts.Sources, source => source.Ref == "tool-use.timeout-rerun>10%").Floor);
        var boundary = occurrences.BuildGrounds(weekly with { WindowEndUtc = weekly.WindowEndUtc.AddDays(-7) }, activation, now);
        Assert.DoesNotContain(boundary.Sources, source => source.Ref == "tool-use.timeout-rerun>10%");
        var legacy = occurrences.BuildGrounds(admitted, activation, now);
        Assert.DoesNotContain("tool-use.read", TeamMemberOccurrenceService.PrepareSession(activation, legacy, "", "")!.Prompt);
        var grounds = occurrences.BuildGrounds(admitted, activation, now, toolUseReadSupported: true);
        var source = Assert.Single(grounds.Sources, item => item.Kind == "tool-use-digest");
        var digestView = Assert.IsType<TeamMemberToolUseDigest>(source.ToolUseDigest);
        Assert.InRange(digestView.Current.TopByWastedCalls.Count, 1, ToolUseWeeklyFold.TopGroupCount - 1);
        Assert.Equal(25, digestView.Current.TopByWastedCalls.First().WastedCalls);
        Assert.Equal(1, digestView.Current.Coverage.Attempts);
        Assert.Equal(1, digestView.Previous.Coverage.Attempts);
        Assert.Equal("current-run", Assert.Single(digestView.Current.TopByWastedCalls.First().RunIds));
        Assert.Equal("prior-run", Assert.Single(digestView.Previous.TopByWastedCalls.First().RunIds));
        Assert.Contains("tool-use.read", TeamMemberOccurrenceService.PrepareSession(activation, grounds, "", "")!.Prompt);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(source, json).Length, 1, 10 * 1024);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(grounds.Sources, json).Length, 1, 18_000);
        var body = JsonSerializer.SerializeToUtf8Bytes(grounds, json);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));
        var claim = Assert.IsType<TeamMemberOccurrenceReceipt>(
            scheduling.Claim(workspace, admitted.Key, runner.Runner.Id, now, digest, "model"));
        var groundDir = Path.Combine(_workspace, ".metadata", "team-member-grounds");
        Directory.CreateDirectory(groundDir);
        await File.WriteAllBytesAsync(Path.Combine(groundDir, claim.ClaimToken + ".json"), body);

        var ledger = services.GetRequiredService<ToolUseFindingLedger>();
        var key = ToolUseFindingKey.For("G5", "agent-check build");
        ledger.Publish(workspace, digestView.ScopeKey!, key, "pit_1", TeamMemberItemKinds.Finding, now);
        var query = new TeamMemberToolUseQuery("finding", FindingId: "finding-7");
        var request = new TeamMemberLeaseToolUseRequest(runner.Runner.Id, workspace, admitted.Key, claim.ClaimToken!, query);
        const string path = TeamMemberToolUseOperation.RunnerPath;
        using var foreign = await client.PostAsJsonAsync(path, request with { ClaimToken = "wrong" });
        Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        using var outside = await client.PostAsJsonAsync(path, request with { Query = new("sequence", "other-run", "foo") });
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        using var invalid = await client.PostAsJsonAsync(path, request with { Query = new("sequence") });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        for (var turn = 0; turn < 2; turn++)
        {
            var result = await ReadOk(client.PostAsJsonAsync(path, turn == 0 ? request :
                request with { Query = new("finding", FindingId: key.FindingId) }));
            if (turn == 0) Assert.Empty(result.GetProperty("history").EnumerateArray());
            else
            {
                var history = Assert.Single(result.GetProperty("history").EnumerateArray());
                Assert.Equal(key.FindingId, history.GetProperty("findingId").GetString());
                Assert.Equal("new", history.GetProperty("state").GetString());
                Assert.Equal("pit_1", Assert.Single(history.GetProperty("itemIds").EnumerateArray()).GetString());
            }
        }
        using var limit = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Conflict, limit.StatusCode);
        AssertToolUseReducesDecisionBudget(services, weekly, activation, now, "typed-fact");
        var principal = security.FindTeamMemberPrincipal(workspace, activation.InstanceId ?? activation.TeamMemberId)!;
        var grant = Assert.Single(security.ListStandingGrants(principal.Id));
        security.RevokeStandingGrant(grant.Id, new("Grant withdrawn"), principal.CreatedBy!);
        using var denied = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static void AssertToolUseReducesDecisionBudget(IServiceProvider services,
        TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation, DateTime now, string extraKind)
    {
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var items = services.GetRequiredService<TeamMemberItemStore>();
        var manual = receipt with { TriggerRefs = ["manual"] };
        var proposal = new TeamMemberItemDraftV1(TeamMemberItemKinds.Proposal, "Retry checks",
            "Review the timeout.", null, [], 2, 2, .5, "retry-checks");
        var item = items.Upsert(receipt.WorkspaceId, receipt.TeamMemberId, receipt.RoleId, receipt.Key, proposal, 0, now);

        // Fill the decision share exactly when the digest is the only tool-use source.
        var baseline = occurrences.BuildGrounds(manual, activation, now);
        var digest = Assert.Single(baseline.Sources, source => source.ToolUseDigest is not null);
        var json = JsonSerializerOptions.Web;
        var share = (18_000 - JsonSerializer.SerializeToUtf8Bytes(digest, json).Length - 1) / 10;
        var decision = new TeamMemberGroundDecisionV1(item.Id, item.Kind, item.Title, "rejected", "");
        var used = JsonSerializer.SerializeToUtf8Bytes(new { decisions = new[] { decision } }, json).Length - 1;
        items.RecordDecision(receipt.WorkspaceId, item.Id, "rejected", new string('x', share - used), now);
        Assert.Single(occurrences.BuildGrounds(manual, activation, now).Decisions!);

        var grounds = occurrences.BuildGrounds(receipt, activation, now);
        Assert.Contains(grounds.Sources, source => source.Kind == extraKind);
        Assert.Contains(item.Id, grounds.OmittedSources);
        Assert.Null(grounds.Decisions);
    }
}
