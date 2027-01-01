using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.DecisionRecords;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5256: role skills reach model-backed team member sessions.</summary>
public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Guard")]
    public async Task Design_lead_walk_session_receives_its_declared_skill_and_records_it_in_the_run_versions(bool bySession)
    {
        _clock.Advance(TimeSpan.FromDays(14));
        var skill = Assert.Single(RunSkillSelector.InstalledPackages(), package => package.Sidecar?.Id == DesignWalkSession.DesignSkill);
        var text = skill.Bundle!;
        var sidecar = skill.Sidecar!;
        var reportSkill = skill with { Sidecar = sidecar with { Triggers = sidecar.Triggers with { Sessions = ["report"] } } };
        using var factory = BuildFactory(configureServices: services =>
            services.AddSingleton(new WorkspaceSkillStore(_workspace, _clock, product: () => [bySession ? reportSkill : skill])));
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        var team = $"/api/workspaces/{workspace}/team-members";
        using var owner = await OwnerClientAsync(factory);
        var activation = await CreateNoteTeamMember(owner, team + "/instances",
            new(DesignWalkCapture.Role, new(TeamMemberPlaces.Project, project.Id)));
        var after = activation.ShadowUntil.AddDays(1).Date;
        var friday = after.AddDays(((int)DayOfWeek.Friday - (int)after.DayOfWeek + 7) % 7);
        var now = DateTime.SpecifyKind(friday.AddHours(7), DateTimeKind.Utc);
        _clock.SetUtcNow(now);
        using var current = await OwnerClientAsync(factory);
        await ReadOk(current.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(current.PostAsJsonAsync(team + "/renew-grants", new { }));
        activation = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspace, activation.InstanceId!)!;

        // The published weekly capture, with the captured copy of the skill.
        var artifacts = Path.Combine(_workspace + "-state", "design-walk");
        var id = DesignWalkCapture.Id(friday);
        var fixture = Path.Combine(artifacts, id);
        Directory.CreateDirectory(Path.Combine(fixture, "reference"));
        var references = Path.Combine(RepositoryRoot.Find(), "docs", "design", "reference");
        using (var routes = JsonDocument.Parse(File.ReadAllText(Path.Combine(references, "routes.json"))))
        {
            var views = routes.RootElement.GetProperty("views").EnumerateArray()
                .Select(view => view.GetProperty("view").GetString()!).ToArray();
            File.WriteAllText(Path.Combine(fixture, "routes.json"), JsonSerializer.Serialize(new
            {
                width = 1440, height = 900, views = views.Select(view => new { view }),
            }));
            foreach (var view in views)
            foreach (var theme in DesignWalkCapture.Themes)
            {
                File.Copy(Path.Combine(references, $"{view}-{theme}.png"), Path.Combine(fixture, $"{view}-{theme}.png"));
                File.Copy(Path.Combine(references, $"{view}-{theme}.png"), Path.Combine(fixture, "reference", $"{view}-{theme}.png"));
            }
        }
        File.WriteAllText(Path.Combine(fixture, "rules.md"), """
            ```design-rules
            [{"id":"DR-13","kind":"soft","statement":"Fill the viewport."}]
            ```
            """);
        File.WriteAllText(Path.Combine(fixture, "skill.md"), "Captured design skill fixture");
        File.WriteAllText(Path.Combine(fixture, "walk-id"), id);
        var configuration = services.GetRequiredService<IConfiguration>();
        configuration["DesignWalk:ArtifactRoot"] = artifacts;
        configuration["DesignWalk:DevelopCheckout"] = RepositoryRoot.Find();

        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("skill-runner", [RunnerScopes.Claim], null, null)).Code);
        var runnerId = runner.Runner.Id;
        const string runnerInstance = "skill-runner-instance";
        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runnerId, "skill-runner");
        clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("skill-runner", "host-a", runnerInstance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(
            runnerId, runnerInstance, CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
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
        foreach (var (cli, account) in new[] { (CliTypes.Claude, 'a'), (CliTypes.Codex, 'b') })
            services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(
                cli, new string(account, 64), "host-a", now, "2.1.293", "Max",
                [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));

        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var admitted = Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => new("ok", true, [runnerId], true)),
            row => row.State == TeamMemberOccurrenceStates.Admitted);
        Assert.Contains("cadence", admitted.TriggerRefs);

        // AGT-5416: a host without the walk, then a walk without pictures, leave the session admitted with the code.
        async Task AssertSkipped(bool supported, params string[] codes)
        {
            Assert.Null(await occurrences.ClaimAsync(new TeamMemberLeaseClaimRequest(
                runnerId, runnerInstance, RoutedProviderSupported: true, DesignWalkSupported: supported), now, default));
            var skipped = Assert.Single(scheduling.Receipts(workspace), row => row.Key == admitted.Key);
            Assert.Equal(TeamMemberOccurrenceStates.Admitted, skipped.State);
            Assert.Equal(codes, skipped.NoCalls.Select(attempt => attempt.Reason));
        }
        await AssertSkipped(false, "design-walk-not-supported");
        File.Move(Path.Combine(fixture, "walk-id"), Path.Combine(fixture, "walk-id.away"));
        await AssertSkipped(true, "design-walk-not-supported", "design-walk-material-missing");
        File.Move(Path.Combine(fixture, "walk-id.away"), Path.Combine(fixture, "walk-id"));
        var lease = Assert.IsType<TeamMemberLeaseV1>(await occurrences.ClaimAsync(new TeamMemberLeaseClaimRequest(
            runnerId, runnerInstance, RoutedProviderSupported: true, DesignWalkSupported: true), now, default));
        Assert.Equal(admitted.Key, lease.Key);
        Assert.NotNull(lease.Images);

        // The declared skill precedes the walk instructions and replaces the captured copy.
        var preface = "## Role skills\n\n" + text + "\n\n";
        var allowance = bySession ? TeamMemberLeaseProtocol.EstimateInputTokens(preface) : 0;
        Assert.Equal((12_000 + allowance, allowance), (lease.MaxInputTokens, lease.SessionSkillInputTokens));
        Assert.StartsWith(preface + (bySession ? preface : "") + "Review the weekly Design walk.", lease.Prompt, StringComparison.Ordinal);
        Assert.EndsWith("Studio design skill (studio/design)\n" + DesignWalkSession.DeliveredSkillNote, lease.Prompt);
        Assert.DoesNotContain("Captured design skill fixture", lease.Prompt);

        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var versions = services.GetRequiredService<StudioDecisionStore>().RunVersions(StudioRunIds.TeamMember(workspace, lease.Key));
        var entry = Assert.Single(versions, row => row.Kind == StudioVersionKinds.Skill);
        Assert.Equal((DesignWalkSession.DesignSkill, digest, skill.Sidecar!.Version), (entry.Id, entry.Version, entry.Number));
        Assert.Contains(versions, row => row.Kind == StudioVersionKinds.AgentRole && row.Id == DesignWalkCapture.Role);

        var stored = RunSkillSelection.Read(Path.Combine(_workspace, ".metadata", "team-member-grounds",
            lease.ClaimToken + TeamMemberSessionSkills.ReceiptSuffix))!;
        Assert.Equal((TaskModes.Concept, DesignWalkCapture.Role, activation.DescriptorRevision, StudioRunIds.TeamMember(workspace, lease.Key)),
            (stored.Receipt.Mode, stored.Receipt.RoleId, stored.Receipt.RoleRevision, stored.Receipt.AttemptId));
        var candidate = Assert.Single(stored.Receipt.Candidates);
        Assert.Equal((DesignWalkSession.DesignSkill, RunSkillSelection.Included, digest[7..]),
            (candidate.SkillId, candidate.Reason, candidate.ContentDigest));
        Assert.NotNull(stored.Receipt.RecordedAt);
    }
}
