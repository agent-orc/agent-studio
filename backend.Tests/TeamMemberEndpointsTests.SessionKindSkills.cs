using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Runner;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests
{
    [Fact]
    public async Task Warden_weekly_claim_includes_the_required_inspection_digest_and_skill_receipt()
    {
        const string role = "operations-warden";
        using var factory = BuildFactory();
        var services = factory.Services;
        var alpha = RegisterAlpha(factory);
        var workspace = alpha.WorkspaceId;
        var team = $"/api/workspaces/{workspace}/team-members";
        using (var owner = await OwnerClientAsync(factory))
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(owner.PostAsJsonAsync($"{team}/{role}/activate", new { }));
        }
        var members = services.GetRequiredService<TeamMemberActivationStore>();
        var member = members.List(workspace).TeamMembers.Single(row => row.Id == role).Activation!;
        _clock.SetUtcNow(new DateTimeOffset(member.ActivatedAt.Date.AddDays(21).AddHours(7)));
        using var current = await OwnerClientAsync(factory);
        await ReadOk(current.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(current.PostAsJsonAsync($"{team}/renew-grants", new { }));
        member = members.FindInstance(workspace, member.InstanceId!)!;
        var runner = FreeRunner(factory);
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var admitted = scheduling.Sweep(workspace, now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => new("ok", true, [runner], true));
        var investigation = Assert.Single(admitted, TeamMemberSchedulingService.IsInvestigation);
        var daily = Assert.Single(admitted, row => row.TriggerRefs.Contains("cadence"));
        var finding = ToolUseFindingKey.For("G5", "agent-check build");
        services.GetRequiredService<ToolUseDigestStore>().Append(new ToolUseDigest
        {
            AttemptId = "build-review", TaskKey = "AGT-7", WatchPath = alpha.StorageLocation,
            StartedAt = investigation.WindowEndUtc.AddDays(-1), CheckCalls = 5,
            ChecksByFamily = new Dictionary<string, int> { [finding.Family] = 5 },
            TimeoutReruns = [new(finding.Family, 2, 2)],
        });
        var first = await occurrences.ClaimAsync(new(runner, SkipRunnerInstance, RoutedProviderSupported: true),
            now, default);
        Assert.NotNull(first);
        Assert.Equal(daily.Key, first.Key);
        Assert.Contains("Omit the tool-use section", first.Prompt);
        Assert.DoesNotContain("TASKBOARD-SKILL-TOOL-USE-INSPECTION", first.Prompt);
        Assert.Equal(0, first.SessionSkillInputTokens);
        Assert.Equal((true, null), await occurrences.CompleteAsync(new(runner, workspace, first.Key, first.ClaimToken,
            true, """{"items":[]}""", 100, 20, first.Model), now.AddSeconds(1), default));

        now = now.AddSeconds(5);
        _clock.SetUtcNow(now);
        scheduling.Sweep(workspace, now, null, [member], new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(),
            _ => new("ok", true, [runner], true));
        var lease = await occurrences.ClaimAsync(new(runner, SkipRunnerInstance, RoutedProviderSupported: true,
            ToolUseReadSupported: true), now, default);
        var receipt = Assert.Single(scheduling.Receipts(workspace), row => row.Key == investigation.Key);
        Assert.True(lease is not null, receipt.Reason ?? receipt.NoCalls.LastOrDefault()?.Reason);
        Assert.Equal(investigation.Key, lease.Key);
        Assert.Contains("TASKBOARD-SKILL-TOOL-USE-INSPECTION", lease.Prompt);
        Assert.Contains("Inspect the weekly tool-use-digest", lease.Prompt);
        Assert.Contains("\"toolUseDigest\"", lease.Prompt);
        Assert.True(lease.ToolUseReadSupported);
        Assert.InRange(lease.SessionSkillInputTokens, 1, 2_000);

        var versions = services.GetRequiredService<StudioDecisionStore>().RunVersions(StudioRunIds.TeamMember(workspace, lease.Key));
        var entry = Assert.Single(versions, row => row.Kind == StudioVersionKinds.SkillSession);
        var stored = await ReadOk(current.GetAsync($"/api/versions/{entry.Kind}/{entry.Id}/{entry.Version}"));
        using var content = JsonDocument.Parse(stored.GetProperty("content").GetString()!);
        Assert.Equal("investigation", content.RootElement.GetProperty("mode").GetString());
        var candidate = Assert.Single(content.RootElement.GetProperty("candidates").EnumerateArray());
        Assert.Equal("studio/tool-use-inspection", candidate.GetProperty("skillId").GetString());
        Assert.Equal(RunSkillSelection.Included, candidate.GetProperty("reason").GetString());
        Assert.True(candidate.GetProperty("required").GetBoolean());
        Assert.InRange(candidate.GetProperty("tokenCount").GetInt32(), 1, 2_000);

        Assert.Contains(finding.FindingId, lease.Prompt);
        var response = $$"""
            {"items":[{"kind":"finding","title":"Build reruns","body":"Two reruns after timeouts.",
            "project":null,"area":"runs.tool-use","evidence":[{"ref":"tool-use-digest","measured":true}],
            "impact":4,"urgency":4,"confidence":1,"fingerprintKey":"build-timeout","findingId":"{{finding.FindingId}}"},
            {"kind":"report-line","title":"tool-use","body":"Two of five builds ran again.",
            "project":null,"area":"runs.tool-use","evidence":[{"ref":"tool-use-digest","measured":true}],
            "impact":4,"urgency":4,"confidence":1,"fingerprintKey":"tool-use"}]}
            """;
        Assert.Equal((true, null), await occurrences.CompleteAsync(new(runner, workspace, lease.Key, lease.ClaimToken,
            true, response, 100, 20, lease.Model), now.AddSeconds(1), default));

        var entryRow = Assert.Single(services.GetRequiredService<ToolUseFindingLedger>().Read(workspace,
            TeamMemberOccurrenceService.FindingScope([alpha])));
        Assert.Equal(finding.FindingId, entryRow.FindingId);
        Assert.Equal(Assert.Single(services.GetRequiredService<TeamMemberItemStore>().List(workspace),
            item => item.Title == "Build reruns").Id, Assert.Single(entryRow.ItemIds));
        var tomorrow = now.AddDays(1);
        _clock.SetUtcNow(tomorrow);
        var nextRunner = FreeRunner(factory);
        var next = Assert.Single(scheduling.Sweep(workspace, tomorrow, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => new("ok", true, [nextRunner], true)));
        var handoff = await occurrences.ClaimAsync(new(nextRunner, SkipRunnerInstance, RoutedProviderSupported: true), tomorrow, default);
        Assert.NotNull(handoff);
        Assert.Equal(next.Key, handoff.Key);
        Assert.Contains("Two of five builds ran again.", handoff.Prompt);
        Assert.DoesNotContain("TASKBOARD-SKILL-TOOL-USE-INSPECTION", handoff.Prompt);
        Assert.Contains("carry the previous investigation", handoff.Prompt);
        Assert.Equal((true, null), await occurrences.CompleteAsync(new(nextRunner, workspace, next.Key, handoff.ClaimToken,
            true, """{"items":[]}""", 100, 20, handoff.Model), tomorrow.AddSeconds(1), default));
        var later = occurrences.BuildGrounds(next with { WindowEndUtc = next.WindowEndUtc.AddDays(1) },
            member, tomorrow.AddDays(1));
        Assert.DoesNotContain(later.Sources, source => source.Kind == "tool-use");
        AssertToolUseReducesDecisionBudget(services, next, member, tomorrow, "tool-use");
    }

    [Fact]
    public async Task Fleet_diagnosis_delivers_the_selected_skill_and_keeps_its_input_allowance()
    {
        const string role = FleetOperatorPolicy.RoleId;
        const string id = "studio/fleet-test";
        const string instructions = "Compare the case evidence.";
        var sidecar = new SkillSidecarV1(2, id, "1.0.0", "task-procedure", role, [role],
            new([], [], [TeamMemberSessionKindSkills.Report]), []);
        var package = new InstalledSkillPackage("studio-fleet-test", sidecar, instructions, instructions, null);
        var catalogue = new TeamMemberCatalogue().Entries.Select(entry => entry.Descriptor.Id == role
            ? entry.Descriptor with
            {
                Model = new("medium", "Light"),
                Skills = [new RoleSkillDeclaration(sidecar.Kind, id, "^1.0.0")],
            }
            : entry.Descriptor);
        using var factory = BuildFactory(configureServices: services =>
        {
            services.AddSingleton(new TeamMemberCatalogue(catalogue, fromPolicy: true));
            services.AddSingleton(new WorkspaceSkillStore(_workspace, _clock, product: () => [package]));
        });
        var (workspace, activation, now) = await ActivateFleetAsync(factory);
        var runner = FreeRunner(factory);
        var project = RegisterAlpha(factory);
        var services = factory.Services;
        services.GetRequiredService<FleetDiagnosisGrounds>().Set(new(project, activation, "owner"),
            [new("case:current", "operator-case", project.DisplayName, 100, "Unverified delivery.", true)
                { Area = FleetOperatorPolicy.Acceptance }], _clock.GetUtcNow());
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var admitted = Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.TeamMemberId] = [new(now, FleetOperatorPolicy.DiagnosisTrigger, "case:current"),
                    new(now, TeamMemberSchedulingService.ManualRunTrigger, "manual:fixture")],
            }, _ => new("ok", true, [runner], true)));
        Assert.Equal(TeamMemberSessionKindSkills.Report, TeamMemberSchedulingService.SessionKind(admitted));
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var lease = await occurrences.ClaimAsync(new(runner, SkipRunnerInstance, FleetDiagnosisSupported: true,
            RoutedProviderSupported: true), now, default);
        var current = Assert.Single(scheduling.Receipts(workspace), row => row.Key == admitted.Key);
        Assert.True(lease is not null, current.Reason ?? current.NoCalls.LastOrDefault()?.Reason);
        var preface = "## Role skills\n\n" + instructions + "\n\n";
        var allowance = TeamMemberLeaseProtocol.EstimateInputTokens(preface);
        Assert.StartsWith(preface + "Diagnose the unresolved cases", lease.Prompt, StringComparison.Ordinal);
        Assert.Equal(allowance, lease.SessionSkillInputTokens);
        Assert.Equal(FleetOperatorPolicy.InputLimit(lease.Investigation) + allowance, lease.MaxInputTokens);
        // The reply reaches schema validation even when the runner used the entire enlarged allowance.
        Assert.Equal((false, "response-schema-invalid"), await occurrences.CompleteAsync(new(runner, workspace,
            lease.Key, lease.ClaimToken, true, "[]", lease.MaxInputTokens, 20, lease.Model, UsageMetered: true),
            now.AddSeconds(1), default));
    }

    [Fact]
    public async Task Required_skill_finding_survives_an_item_write_failure_and_session_completion()
    {
        _clock.Advance(TimeSpan.FromDays(14));
        string workspace, instance;
        using (var setup = BuildFactory())
        using (var owner = await OwnerClientAsync(setup))
        {
            var project = RegisterAlpha(setup);
            workspace = project.WorkspaceId;
            var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{workspace}/team-members/instances",
                new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
            instance = member.InstanceId!;
            _clock.SetUtcNow(member.ShadowUntil.AddDays(1));
            using var current = await OwnerClientAsync(setup);
            await ReadOk(current.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(current.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/renew-grants", new { }));
        }
        const string skill = "studio/missing-required";
        EditStoredMember(workspace, instance, row => row["descriptor"]!["skills"] = JsonSerializer.SerializeToNode(
            new[] { new RoleSkillDeclaration("task-procedure", skill, "^1.0.0", Required: true) }, JsonSerializerOptions.Web));

        var path = Path.Combine(_workspace, ".metadata", "team-member-items", workspace + ".json");
        using (var factory = BuildFactory(bootstrapOwner: false))
        {
            var runner = FreeRunner(factory);
            var services = factory.Services;
            var member = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, instance)!;
            var now = _clock.GetUtcNow().UtcDateTime;
            var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
            var receipt = Assert.Single(scheduling.Sweep(workspace, now, null, [member],
                new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
                {
                    [instance] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "run-now:test")],
                }, _ => new("ok", true, [runner], true)));
            Assert.Equal(TeamMemberOccurrenceStates.Admitted, receipt.State);
            var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
            Directory.CreateDirectory(path);
            var lease = await occurrences.ClaimAsync(new(runner, SkipRunnerInstance, RoutedProviderSupported: true), now, default);
            var current = Assert.Single(scheduling.Receipts(workspace));
            Assert.True(lease is not null, current.Reason ?? current.NoCalls.LastOrDefault()?.Reason);
            Assert.Equal(receipt.Key, lease.Key);
            Assert.Empty(services.GetRequiredService<TeamMemberItemStore>().List(workspace));
            Assert.Equal((true, null), await occurrences.CompleteAsync(new(runner, workspace, lease.Key, lease.ClaimToken,
                true, """{"items":[],"status":"good","statusReason":"Quality is on track."}""",
                100, 20, lease.Model), now.AddSeconds(1), default));
        }

        Directory.Delete(path);
        using var restarted = BuildFactory(bootstrapOwner: false);
        var resumed = restarted.Services.GetRequiredService<TeamMemberOccurrenceService>();
        await resumed.ResumeReportPublicationsAsync(default);
        await resumed.ResumeReportPublicationsAsync(default);
        var finding = Assert.Single(restarted.Services.GetRequiredService<TeamMemberItemStore>().List(workspace));
        Assert.Contains(skill, finding.Title);
        Assert.Equal(TeamMemberSessionKindSkills.RequiredMissingFloor, finding.Floor);
        Assert.Single(finding.History);
        Assert.Empty(restarted.Services.GetRequiredService<TeamMemberSchedulingService>().PendingSkillFindingsFor(workspace));
    }
}

/// <summary>AGT-5768: session-kind role skills record one run-versions receipt with every candidate.</summary>
public sealed partial class TeamMemberEndpointsSessionKindSkillTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Session_kind_skill_selection_is_recorded_as_one_run_versions_entry_per_candidate()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, $"/api/workspaces/{workspace}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));

        var sidecar = new SkillSidecarV1(2, "studio/session-kind-test", "1.0.0", "task-procedure", "quality-lead",
            ["quality-lead"], new([], [], ["report"]), []);
        var package = new InstalledSkillPackage("studio-session-kind-test", sidecar, "Report skill text", "Report skill text", null);
        activation = activation with { Descriptor = activation.Descriptor with
        {
            Skills = [new RoleSkillDeclaration("task-procedure", "studio/session-kind-test", "^1.0.0", Required: true)],
        } };

        var runId = "run-session-kind-1";
        var selection = TeamMemberSessionKindSkills.Select(activation, TeamMemberSessionKindSkills.Report, runId, [package]);
        Assert.NotNull(selection);
        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal(("studio/session-kind-test", RunSkillSelection.Included, true), (candidate.SkillId, candidate.Reason, candidate.Required));

        var capture = services.GetRequiredService<StudioVersionCapture>();
        var at = _clock.GetUtcNow().UtcDateTime;
        var entries = capture.TeamMemberRun(workspace, activation, "codex", "gpt-6-sol", "high",
            "instructions", null, [], at, sessionSkills: selection);
        var entry = Assert.Single(entries, row => row.Kind == StudioVersionKinds.SkillSession);
        Assert.Equal(runId, entry.Id);

        var kept = await ReadOk(owner.GetAsync($"/api/versions/{StudioVersionKinds.SkillSession}/{entry.Id}/{entry.Version}"));
        Assert.True(kept.GetProperty("retained").GetBoolean());
        using var content = JsonDocument.Parse(kept.GetProperty("content").GetString()!);
        Assert.Equal((runId, TeamMemberSessionKindSkills.Report, "quality-lead"),
            (content.RootElement.GetProperty("attemptId").GetString(),
                content.RootElement.GetProperty("mode").GetString(),
                content.RootElement.GetProperty("roleId").GetString()));
        var candidates = content.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
        var keptCandidate = Assert.Single(candidates);
        Assert.Equal("studio/session-kind-test", keptCandidate.GetProperty("skillId").GetString());
        Assert.Equal(RunSkillSelection.Included, keptCandidate.GetProperty("reason").GetString());
        Assert.True(keptCandidate.GetProperty("required").GetBoolean());
    }
}
