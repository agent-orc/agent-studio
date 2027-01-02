using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Workspace team member activation (team member team PT-1, decision PT-D1 option B):
/// activation needs the Owner and a fresh, single-use step-up and records the
/// descriptor revision and digest in shadow state for one report period;
/// pause, resume and deactivation need no step-up; every change lands in the
/// IAM audit; and a fork keeps its own revision chain, untouched by later
/// catalogue revisions until the Owner adopts one.
/// </summary>
public sealed class TeamMemberActivationStoreTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private const string Workspace = "main";
    private const string Warden = "operations-warden";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-activation-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly AccessSecurityStore _security;
    private readonly string _ownerId;
    private readonly string _ownerSession;
    private readonly string _totpSecret;

    public TeamMemberActivationStoreTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Secrets:KeyFile"] = _root + ".kek",
            ["Security:Profile"] = "networked",
        }).Build();
        _security = new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance, _clock);
        var bootstrap = _security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        (_ownerId, _ownerSession) = (bootstrap.User.Id, bootstrap.SessionToken);
        var owner = _security.AuthenticateSession(_ownerSession)!;
        _totpSecret = _security.BeginTotpEnrollment(owner);
        _security.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(_totpSecret, Now));
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    [Theory]
    [InlineData("personaId", "persona")]
    [InlineData("teamMemberId", "team-member")]
    public void Reads_both_record_names_and_writes_the_team_member_name(string storedId, string storedKind)
    {
        var directory = Path.Combine(_root, "stored");
        TeamMemberActivationStore Open() => new(directory, new TeamMemberCatalogue(), _security,
            id => id == Workspace ? id : null, _clock);
        var activation = Open().Activate(Workspace, Warden, new(), SteppedUpOwner());
        var path = Path.Combine(directory, Workspace + ".json");
        var written = File.ReadAllText(path);
        Assert.Contains("\"teamMemberId\"", written);
        Assert.Contains("\"kind\": \"team-member\"", written);
        Assert.DoesNotContain("\"personaId\"", written);
        File.WriteAllText(path, written.Replace("\"teamMemberId\"", $"\"{storedId}\"", StringComparison.Ordinal)
            .Replace("\"kind\": \"team-member\"", $"\"kind\": \"{storedKind}\"", StringComparison.Ordinal));

        var store = Open();
        var loaded = store.List(Workspace).TeamMembers.Single(row => row.Id == Warden).Activation!;
        Assert.Equal(activation.TeamMemberId, loaded.TeamMemberId);
        Assert.Equal(activation.Descriptor.Kind, loaded.Descriptor.Kind);
        Assert.Equal(activation.InstanceId, loaded.InstanceId);
        Assert.Equal(activation.DescriptorDigest, TeamMemberDescriptorDigest.Compute(loaded.Descriptor));

        // The next write of the record uses the team member names.
        store.Pause(Workspace, Warden, new TeamMemberChangeRequest("Rename check"), Owner());
        var rewritten = File.ReadAllText(path);
        Assert.Contains("\"teamMemberId\"", rewritten);
        Assert.DoesNotContain("\"personaId\"", rewritten);
    }

    [Theory]
    [InlineData("balanced", "Balanced")]
    [InlineData("frontier", "Frontier")]
    public void Stored_categories_are_migrated_once_without_reactivating_the_teamMember(string legacy, string category)
    {
        var directory = Path.Combine(_root, "team-member-migration");
        var catalogue = new TeamMemberCatalogue();
        TeamMemberActivationStore Open() => new(directory, catalogue, _security, id => id == Workspace ? id : null, _clock);
        var activation = Open().Activate(Workspace, Warden, new(), SteppedUpOwner());
        var priorDescriptor = activation.Descriptor with
        {
            Revision = "2026.11.1", Places = null!,
            Model = activation.Descriptor.Model with { CapabilityClass = legacy },
        };
        var snapshot = activation with
        {
            InstanceId = null, Place = null, DisplayName = null, Handle = null,
            DescriptorRevision = priorDescriptor.Revision, Descriptor = priorDescriptor,
            DescriptorDigest = TeamMemberDescriptorDigest.Compute(priorDescriptor),
        };
        var path = Path.Combine(directory, Workspace + ".json");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(path, JsonSerializer.Serialize(new TeamMemberWorkspaceStateV1(1, Workspace, [snapshot], []), json));

        var migrated = Entry(Open(), Warden).Activation!;
        Assert.Equal(activation.InstanceId, migrated.InstanceId);
        Assert.Equal(activation.Place, migrated.Place);
        Assert.Equal(category, migrated.Descriptor.Model.CapabilityClass);
        Assert.Equal(TeamMemberDescriptorDigest.Compute(migrated.Descriptor), migrated.DescriptorDigest);
        Assert.Equal(snapshot.DescriptorRevision, migrated.DescriptorRevision);
        Assert.Equal(snapshot.ActivationRevision, migrated.ActivationRevision);
        Assert.Equal(snapshot.History.ToArray(), migrated.History.ToArray());
        var saved = File.ReadAllText(path);
        using var persisted = JsonDocument.Parse(saved);
        Assert.Equal(category, persisted.RootElement.GetProperty("activations")[0].GetProperty("descriptor")
            .GetProperty("model").GetProperty("capabilityClass").GetString());
        Assert.Equal(category, Entry(Open(), Warden).Activation!.Descriptor.Model.CapabilityClass);
        Assert.Equal(saved, File.ReadAllText(path));
    }

    [Fact]
    public void First_read_backfills_a_name_and_rename_replays_after_restart()
    {
        var folder = Path.Combine(_root, "stored");
        TeamMemberActivationStore Open() => new(folder, new TeamMemberCatalogue(), _security,
            id => id == Workspace ? id : null, _clock);
        var original = Open().Activate(Workspace, Warden, new(), SteppedUpOwner());
        var old = original with { Name = null, DisplayName = "Operations warden · main", Handle = "@operations-warden-main" };
        var snapshot = new TeamMemberWorkspaceStateV1(1, Workspace, [old], []);
        var path = Path.Combine(folder, Workspace + ".json");
        var serialized = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(path, serialized);

        var upgraded = Open();
        var migrated = Assert.Single(upgraded.List(Workspace).Instances);
        Assert.Equal(("Quinn", "@quinn-main"), (migrated.Name, migrated.Handle));
        var backfill = Assert.Single(migrated.NameHistory);
        Assert.Equal(("backfill", old.DisplayName), (backfill.Action, backfill.OldName));
        Assert.Equal(original.InstanceId, upgraded.RequireInstance(Workspace, old.Handle!).InstanceId);

        upgraded.Rename(Workspace, migrated.Handle!, new("Harper"), Owner());
        var restarted = Open();
        var renamed = restarted.RequireInstance(Workspace, migrated.Handle!);
        Assert.Equal(("Harper", "@harper-main"), (renamed.Name, renamed.Handle));
        Assert.Equal(["backfill", "rename"], renamed.NameHistory.Select(change => change.Action));
        Assert.True(TeamMemberActivationStore.MatchesName(renamed, "Operations warden"));
        Assert.Equal("team-member-name-taken",
            Refused(() => restarted.Rename(Workspace, renamed.Handle!, new("Quinn"), Owner())).Code);
        Assert.Equal(serialized, File.ReadAllText(path));

        restarted.Pause(Workspace, renamed.InstanceId!, new(), Owner());
        Assert.Equal(2, Open().RequireInstance(Workspace, renamed.Handle!).NameHistory.Count);
    }

    [Fact]
    public void Names_without_latin_characters_still_produce_name_based_handles()
    {
        var store = Store();
        var original = store.Activate(Workspace, Warden, new(), SteppedUpOwner());
        var renamed = store.Rename(Workspace, original.InstanceId!, new("小宇"), Owner());
        Assert.Equal("@u5c0f-u5b87-main", renamed.Handle);
        Assert.Equal(original.InstanceId, store.RequireInstance(Workspace, original.Handle!).InstanceId);
    }

    [Fact]
    public void Installation_only_roles_refuse_project_creation()
    {
        var role = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor with { Places = [TeamMemberPlaces.Installation] };
        var store = Store(new TeamMemberCatalogue([role]));
        var refusal = Refused(() => store.Create(Workspace,
            new(role.Id, new(TeamMemberPlaces.Project, "PROJ-001")), Owner()));
        Assert.Equal("team-member-place-not-allowed", refusal.Code);
        Assert.Empty(store.List(Workspace).Instances);
    }

    [Fact]
    public void An_agent_role_can_allow_several_instances_at_one_place()
    {
        var role = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor with { MaxPerPlace = 2 };
        var store = Store(new TeamMemberCatalogue([role]));
        var request = new TeamMemberCreateRequest(role.Id, new(TeamMemberPlaces.Workspace, Workspace));
        var first = store.Create(Workspace, request, SteppedUpOwner());
        var second = store.Create(Workspace, request, SteppedUpOwner());
        Assert.NotEqual(first.InstanceId, second.InstanceId);
        Assert.NotEqual(first.Handle, second.Handle);
        Assert.Equal(first.InstanceId, Entry(store, role.Id).Activation!.InstanceId);
        Assert.Equal("team-member-place-limit", Refused(() => store.Create(Workspace, request, Owner())).Code);

        store.Deactivate(Workspace, first.InstanceId!, new(), Owner());
        Assert.Equal("team-member-place-limit", Refused(() => store.Create(Workspace, request, Owner())).Code);
        var reactivated = store.Reactivate(Workspace, first.InstanceId!, new(), SteppedUpOwner());
        Assert.Equal(first.InstanceId, reactivated.InstanceId);
        Assert.Equal(first.Handle, reactivated.Handle);
        store.Retire(Workspace, first.InstanceId!, new(), Owner());

        var replacement = store.Create(Workspace, request, SteppedUpOwner());
        Assert.NotEqual(first.InstanceId, replacement.InstanceId);
        Assert.Equal(second.InstanceId, Entry(store, role.Id).Activation!.InstanceId);
        var restarted = Store(new TeamMemberCatalogue([role])).List(Workspace);
        Assert.Equal(3, restarted.Instances.Count);
        Assert.Equal(TeamMemberStates.Retired, restarted.Instances.Single(instance => instance.InstanceId == first.InstanceId).State);
    }

    [Fact]
    public void Legacy_workspace_state_migrates_all_activations_and_retains_history_and_record_keys()
    {
        var catalogue = new TeamMemberCatalogue();
        var wardenRole = catalogue.Find(Warden)!.Descriptor with { Places = null!, Revision = "2026.11.1" };
        var steeringRole = catalogue.Find(SteeringPolicy.Id)!.Descriptor with { Places = null!, Revision = "2026.12.1" };
        var binding = new SteeringBinding(Workspace, "PROJ-008", "repository", "build.gates", ["tests"],
            ["evidence"], steeringRole.Budget, steeringRole.Revision, TeamMemberDescriptorDigest.Compute(steeringRole),
            "2026.12.1", "2026.12.1", "policy");
        TeamMemberActivationV1 Legacy(TeamMemberDescriptorV1 role, string state, SteeringBinding? steering = null)
        {
            var digest = TeamMemberDescriptorDigest.Compute(role);
            return new(role.Id, TeamMemberSources.Catalogue, state, 1, role.Revision, digest, role,
                new(null, null, null), role.Attributes, role.Budget, role.Scope, [],
                Now.AddDays(-2), _ownerId, Now.AddDays(-1), state == TeamMemberStates.Paused ? Now : null, null,
                [new(Now.AddDays(-2), _ownerId, "activate", TeamMemberStates.Shadow, 1, role.Revision, digest, "first activation"),
                    new(Now, _ownerId, "pause", state, 1, role.Revision, digest, "keep history")]) { Steering = steering };
        }

        TeamMemberActivationV1[] old = [Legacy(wardenRole, TeamMemberStates.Paused), Legacy(steeringRole, TeamMemberStates.Paused, binding)];
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var folder = Path.Combine(_root, ".metadata", "team-members");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Workspace + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new TeamMemberWorkspaceStateV1(1, Workspace, old, []),
            new JsonSerializerOptions(json) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        var principal = _security.ActivateTeamMemberPrincipal(Workspace, old[0], _ownerId);
        var itemStore = new TeamMemberItemStore(null as string);
        var reportStore = new TeamMemberReportStore(null as string);
        const string occurrenceKey = "legacy-occurrence";
        var item = itemStore.Upsert(Workspace, Warden, Warden, occurrenceKey,
            new(TeamMemberItemKinds.Finding, "Backup gap", "Evidence", null, [], 2, 3, 0.7, "backup-gap"), 0, Now);
        var receipt = new TeamMemberOccurrenceReceipt(occurrenceKey, Workspace, Warden, Warden, wardenRole.Revision,
            Now, Now, TeamMemberOccurrenceStates.Waiting, "grant-not-live", [], null);
        var report = reportStore.SaveStub(Workspace, receipt, wardenRole, [item], [receipt], Now);
        var before = TeamMemberStatsProjection.Build(old[0], [item], [receipt], [report], Now);

        var migrated = Store().List(Workspace);
        Assert.Equal(old.Length, migrated.Instances.Count);
        Assert.Equal(old.Length, migrated.Instances.Select(value => value.InstanceId).Distinct().Count());
        foreach (var legacy in old)
        {
            var next = Assert.Single(migrated.Instances, value => value.TeamMemberId == legacy.TeamMemberId);
            Assert.StartsWith("prs_", next.InstanceId);
            Assert.Equal(legacy.History, next.History);
            Assert.Equal(legacy.DescriptorDigest, next.DescriptorDigest);
            Assert.Equal(legacy.DescriptorRevision, next.DescriptorRevision);
            Assert.Equal(next.InstanceId, migrated.TeamMembers.Single(value => value.Id == legacy.TeamMemberId).Activation!.InstanceId);
        }
        var migratedWarden = migrated.Instances.Single(value => value.RoleId == Warden);
        Assert.Equal(new(TeamMemberPlaces.Workspace, Workspace), migratedWarden.Place);
        Assert.Equal(new(TeamMemberPlaces.Project, binding.ProjectId),
            migrated.Instances.Single(value => value.RoleId == SteeringPolicy.Id).Place);
        Assert.Equal(principal.Id, _security.FindTeamMemberPrincipal(Workspace, migratedWarden.InstanceId!)!.Id);
        var after = TeamMemberStatsProjection.Build(migratedWarden, itemStore.List(Workspace), [receipt], reportStore.List(Workspace), Now);
        Assert.Equal(JsonSerializer.Serialize(before, json), JsonSerializer.Serialize(after, json));
        Assert.Equal(item.Id, Assert.Single(itemStore.List(Workspace)).Id);
        Assert.Equal(report.Id, Assert.Single(reportStore.List(Workspace)).Id);
        var saved = File.ReadAllText(path);
        Assert.Equal(migrated.Instances.Select(value => value.InstanceId),
            Store().List(Workspace).Instances.Select(value => value.InstanceId));
        Assert.Equal(saved, File.ReadAllText(path));
    }

    [Fact]
    public void A_preexisting_steering_id_fork_keeps_its_identity_across_catalogue_upgrade()
    {
        var catalogue = new TeamMemberCatalogue();
        var legacyCatalogue = new TeamMemberCatalogue(catalogue.Entries.Select(entry => entry.Descriptor)
            .Where(descriptor => descriptor.Id != SteeringPolicy.Id), fromPolicy: true);
        var directory = Path.Combine(_root, "team-member-catalogue-upgrade");
        TeamMemberActivationStore Store(TeamMemberCatalogue source) =>
            new(directory, source, _security, id => id == Workspace ? id : null, _clock);
        var legacy = Store(legacyCatalogue);
        legacy.Fork(Workspace, Warden, new TeamMemberForkRequest(SteeringPolicy.Id, "Custom warden"), Owner());
        var original = legacy.Activate(Workspace, SteeringPolicy.Id, new(), SteppedUpOwner());
        var principal = _security.FindTeamMemberPrincipal(Workspace, SteeringPolicy.Id)!;

        var upgraded = Store(catalogue);
        var entry = Assert.Single(upgraded.List(Workspace).TeamMembers, row => row.Id == SteeringPolicy.Id);
        Assert.Equal(TeamMemberSources.Fork, entry.Source);
        Assert.Equal(original.DescriptorDigest, entry.Activation!.DescriptorDigest);
        Assert.Null(upgraded.PreviewSteering(Workspace, Owner()).Confirmation);
        Assert.Equal(principal.Id, _security.MintTeamMemberOccurrenceSession(Workspace, SteeringPolicy.Id, "custom").Principal.Id);

        upgraded.Deactivate(Workspace, SteeringPolicy.Id, new(), Owner());
        var reactivated = upgraded.Activate(Workspace, SteeringPolicy.Id, new(), SteppedUpOwner());
        Assert.Null(reactivated.Steering);
        Assert.Equal(original.Operations, reactivated.Operations);
    }

    [Fact]
    public async Task Fleet_subscriber_records_scoped_facts_reconciles_gaps_and_reminds_once()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build();
        var workspaces = new WorkspaceRegistry(config, NullLogger<WorkspaceRegistry>.Instance);
        var workspace = workspaces.EnsureDefaultWorkspace(_clock).Id;
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance, clock: _clock);
        var alpha = projects.EnsureProjectForStorage(Path.Combine(_root, "alpha"), "alpha", workspace, _clock);
        var beta = projects.EnsureProjectForStorage(Path.Combine(_root, "beta"), "beta", workspace, _clock);
        var activations = new TeamMemberActivationStore(Path.Combine(_root, "fleet-team-members"), new TeamMemberCatalogue(),
            _security, id => workspaces.Find(id)?.Id, _clock);
        var scope = new FleetOperatorScope(workspaces, projects, activations, _security);
        var decisionLog = new OperatorDecisionLog(null, TimeSpan.FromHours(24), _clock);
        var caseAuthority = new OperatorCoordinationStore(config, _clock);
        var journal = new FleetOperatorJournal(caseAuthority, _clock);
        var grounds = new FleetDiagnosisGrounds(_clock);
        var facts = new ShadowFacts();
        FleetOperatorSubscriber Subscriber() => new(decisionLog, facts, journal, scope, grounds, _clock,
            NullLogger<FleetOperatorSubscriber>.Instance);
        var subscriber = Subscriber();
        var store = caseAuthority.LocalOperatorCases!;

        Assert.False(activations.List(workspace).TeamMembers.Single(row => row.Id == FleetOperatorPolicy.RoleId).StartsActive);
        await subscriber.ReconcileAsync(default);
        Assert.Empty(facts.ReadProjects);
        Assert.Empty(store.List(alpha.Id, null, null));
        Assert.Equal("step-up-required", Refused(() => activations.Activate(workspace, FleetOperatorPolicy.RoleId,
            new TeamMemberActivateRequest(), Owner())).Code);

        var activation = activations.Activate(workspace, FleetOperatorPolicy.RoleId, new TeamMemberActivateRequest(
            Scope: new(Projects: [alpha.Id], Areas: [FleetOperatorPolicy.Pressure, FleetOperatorPolicy.Cursor],
                Hosts: ["host-alpha"])), SteppedUpOwner());
        await subscriber.ReconcileAsync(default);
        Assert.Equal([alpha.Id], facts.ReadProjects);
        Assert.Empty(store.List(alpha.Id, null, null));

        facts.Pressure = "warning";
        var observed = _clock.GetUtcNow();
        decisionLog.Append([Signal()]);
        _clock.Advance(TimeSpan.FromSeconds(9));
        await subscriber.ReconcileAsync(default);
        var summary = Assert.Single(store.List(alpha.Id, null, null));
        var first = store.Read(alpha.Id, summary.CaseId);
        Assert.Equal(2, first.Revisions.Count);
        Assert.InRange(first.Revisions[1].Receipt.RecordedAtUtc - observed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal("owner-request", first.Revisions[1].Payload!.Value.GetProperty("detail").GetProperty("disposition").GetString());
        Assert.Contains("host-alpha", first.Revisions[0].Payload!.Value.GetRawText());
        Assert.DoesNotContain("host-beta", first.Revisions[0].Payload!.Value.GetRawText());
        Assert.Empty(store.List(beta.Id, null, null));
        Assert.Empty(grounds.Read(workspace, activation, [beta]));
        Assert.Single(grounds.Read(workspace, activation, [alpha, beta]));

        decisionLog.Append([Signal(), Signal()]);
        await subscriber.ReconcileAsync(default);
        subscriber = Subscriber();
        await subscriber.ReconcileAsync(default);
        Assert.Single(store.List(alpha.Id, null, null));
        Assert.Equal(2, store.Read(alpha.Id, summary.CaseId).Case.Revision);

        facts.Unavailable = true;
        _clock.Advance(TimeSpan.FromMinutes(29));
        await Assert.ThrowsAsync<IOException>(() => subscriber.ReconcileAsync(default));
        await subscriber.ReconcileRemindersAsync(default);
        Assert.Equal(2, store.Read(alpha.Id, summary.CaseId).Case.Revision);
        subscriber = Subscriber();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await subscriber.ReconcileRemindersAsync(default);
        var reminded = store.Read(alpha.Id, summary.CaseId);
        Assert.Equal(3, reminded.Case.Revision);
        var reminder = reminded.Revisions[2].Payload!.Value.GetProperty("detail");
        Assert.Equal("owner-reminder", reminder.GetProperty("annotationType").GetString());
        Assert.Contains(_ownerId, reminder.GetProperty("text").GetString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await subscriber.ReconcileRemindersAsync(default);
        Assert.Equal(3, store.Read(alpha.Id, summary.CaseId).Case.Revision);

        facts.Unavailable = false;
        facts.Pressure = "critical";
        _clock.Advance(TimeSpan.FromMinutes(1));
        await subscriber.ReconcileAsync(default);
        var changed = Assert.Single(store.List(alpha.Id, FleetOperatorPolicy.Pressure, null), row => row.CaseId != summary.CaseId);
        store.Append(alpha.Id, changed.CaseId, "human:operator", JsonSerializer.SerializeToElement(new
        {
            idempotencyKey = "ack-1", expectedRevision = 2, kind = "annotation",
            detail = new { targetRevision = 2, annotationType = "acknowledgement", text = "Acknowledged." },
        }), "reviews");
        decisionLog.Append([Signal()]);
        _clock.Advance(TimeSpan.FromHours(25));
        decisionLog.Append([Signal()]);
        await subscriber.ReconcileRemindersAsync(default);
        await subscriber.ReconcileAsync(default);
        Assert.Single(store.List(alpha.Id, FleetOperatorPolicy.Cursor, null));
        Assert.Equal(3, store.Read(alpha.Id, changed.CaseId).Case.Revision);

        Assert.Equal(TeamMemberStates.Active,
            activations.List(workspace).TeamMembers.Single(row => row.Id == FleetOperatorPolicy.RoleId).Activation!.State);
        Assert.Equal(["observe", "team-member.report.publish"], activation.Operations);
        activations.StopAll(workspace, SteppedUpOwner());
        facts.Pressure = "new-refusal";
        decisionLog.Append([Signal()]);
        await subscriber.ReconcileAsync(default);
        Assert.Equal(2, store.List(alpha.Id, FleetOperatorPolicy.Pressure, null).Count);
        Assert.Empty(grounds.Read(workspace, activation, [alpha]));

        OperatorDecisionFact Signal() => new(OperatorDecisionTypes.HostDiskPressure,
            "host.disk-pressure|host-alpha", alpha.Id, null, "fixture", Now, []);
    }

    private sealed class ShadowFacts : IFleetOperatorFacts
    {
        public bool Unavailable { get; set; }
        public string? Pressure { get; set; }
        public List<string> ReadProjects { get; } = [];

        public Task<IReadOnlyList<FleetFact>> ReadAsync(ProjectRecord project, TeamMemberActivationV1 activation,
            DateTime now, CancellationToken ct)
        {
            ReadProjects.Add(project.Id);
            if (Unavailable) throw new IOException("Fixture fact source unavailable.");
            return Task.FromResult<IReadOnlyList<FleetFact>>(Pressure is not { } pressure ? [] :
            [
                Host("host-alpha", FleetOperatorPolicy.Pressure),
                Host("host-beta", FleetOperatorPolicy.Pressure),
                Host("host-alpha", FleetOperatorPolicy.Guardian),
            ]);

            FleetFact Host(string id, string area) => FleetFact.From(area, id, "fake-hosts", now,
                Pressure!, FleetAdviceKind.OwnerRequest, "owner", "Review current disk pressure.",
                new { level = Pressure }, id);
        }
    }

    [Fact]
    public void Activation_without_a_step_up_answers_step_up_required_and_records_nothing()
    {
        var store = Store();
        var auditStart = _security.ControlPlaneAudit.HeadSequence;

        var refused = Refused(() => store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), Owner()));

        Assert.Equal((403, "step-up-required"), (refused.Status, refused.Code));
        Assert.Null(Entry(store, Warden).Activation);
        Assert.Empty(TeamMemberAudit(auditStart));
        Assert.Equal("owner-required", Refused(() => store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), Admin())).Code);
    }

    [Fact]
    public void Activation_with_a_step_up_records_revision_digest_and_warden_shadow_for_two_weeks()
    {
        var store = Store();
        var catalogue = new TeamMemberCatalogue().Find(Warden)!;
        var auditStart = _security.ControlPlaneAudit.HeadSequence;
        var owner = SteppedUpOwner();

        var activation = store.Activate(Workspace, Warden, new TeamMemberActivateRequest(
            new TeamMemberAttributesOverrideV1(Thoroughness: 5, SignalThreshold: 20),
            new TeamMemberAllowanceOverrideV1(TokensPerWeek: 100_000),
            new TeamMemberScopeNarrowingV1(Projects: ["alpha"], Areas: ["operations.backups", "audit.chain"], ExcludedPaths: ["docs/"]),
            "Start the warden in shadow"), owner);

        Assert.Equal((TeamMemberStates.Shadow, TeamMemberSources.Catalogue, 1), (activation.State, activation.Source, activation.ActivationRevision));
        Assert.Equal((catalogue.Descriptor.Revision, catalogue.Digest), (activation.DescriptorRevision, activation.DescriptorDigest));
        Assert.Equal(catalogue.Digest, TeamMemberDescriptorDigest.Compute(activation.Descriptor));
        Assert.Equal((Now, Now.AddDays(14), _ownerId), (activation.ActivatedAt, activation.ShadowUntil, activation.ActivatedBy));
        Assert.Equal((5, 20, "A1"), (activation.Attributes.Thoroughness, activation.Attributes.SignalThreshold, activation.Attributes.Autonomy));
        Assert.Equal((100_000, 13), (activation.Allowance.TokensPerWeek, activation.Allowance.SessionsPerWeek));
        Assert.Equal(new TeamMemberScopeV1(["alpha"], ["operations.backups", "audit.chain"], ["docs/"]), activation.Scope,
            new ScopeComparer());
        Assert.Equal(["observe", "team-member.item.publish", "team-member.report.publish", "goal.draft", "team-member.proposal.draft", "team-member.decision.request", "tool-use.read"],
            activation.Operations);
        Assert.Equal(Warden, activation.RoleId);
        var principal = _security.FindTeamMemberPrincipal(Workspace, Warden)!;
        Assert.Equal(Warden, principal.TeamMemberRoleId);
        Assert.Equal(["alpha"], Assert.Single(_security.ListStandingGrants(principal.Id)).Scope.Projects);
        // The step-up is single use.
        Assert.Equal("step-up-required", Refused(() =>
            store.Activate(Workspace, "cost-controller", new TeamMemberActivateRequest(), owner)).Code);

        var audit = Assert.Single(TeamMemberAudit(auditStart));
        Assert.Equal(("team-member.activate", $"team-member:{Workspace}/{Warden}", $"human:{_ownerId}"), (audit.Operation, audit.Target, audit.Actor));
        Assert.True(_security.ControlPlaneAudit.VerifyChain().Ok);

        // The record survives a restart, and the warden shadow period ends after two weeks.
        var restarted = Store();
        _clock.Advance(TimeSpan.FromDays(14) - TimeSpan.FromSeconds(1));
        Assert.Equal(TeamMemberStates.Shadow, Entry(restarted, Warden).Activation!.State);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TeamMemberStates.Active, Entry(restarted, Warden).Activation!.State);
        Assert.Equal("team-member-active", Refused(() =>
            restarted.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner())).Code);
    }

    [Fact]
    public void Pause_resume_and_deactivation_need_no_step_up_and_are_audited()
    {
        var store = Store();
        store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner());
        var auditStart = _security.ControlPlaneAudit.HeadSequence;
        var owner = Owner();

        Assert.Equal(TeamMemberStates.Paused, store.Pause(Workspace, Warden, new TeamMemberChangeRequest("Noisy week"), owner).State);
        Assert.Equal(TeamMemberStates.Shadow, store.Resume(Workspace, Warden, new TeamMemberChangeRequest(), owner).State);
        store.Pause(Workspace, Warden, new TeamMemberChangeRequest(), owner);
        var deactivated = store.Deactivate(Workspace, Warden, new TeamMemberChangeRequest("Retune the charter"), owner);

        Assert.Equal((TeamMemberStates.Inactive, Now), (deactivated.State, deactivated.DeactivatedAt!.Value));
        Assert.Equal(["activate", "pause", "resume", "pause", "deactivate"], deactivated.History.Select(item => item.Action));
        // Repeating a change that already holds is not a change and writes nothing.
        store.Deactivate(Workspace, Warden, new TeamMemberChangeRequest(), owner);
        Assert.Equal(
            ["team-member.pause", "team-member.resume", "team-member.pause", "team-member.deactivate"],
            TeamMemberAudit(auditStart).Select(entry => entry.Operation));
        Assert.All(TeamMemberAudit(auditStart), entry => Assert.Equal($"human:{_ownerId}", entry.Actor));
        Assert.Equal("team-member-not-active", Refused(() => store.Pause(Workspace, Warden, new TeamMemberChangeRequest(), owner)).Code);
        Assert.Equal("team-member-not-active", Refused(() =>
            store.Deactivate(Workspace, "cost-controller", new TeamMemberChangeRequest(), owner)).Code);
        Assert.Equal("owner-required", Refused(() => store.Deactivate(Workspace, Warden, new TeamMemberChangeRequest(), Admin())).Code);

        // Activating again needs a fresh step-up, starts a new shadow period and keeps the history.
        Assert.Equal("step-up-required", Refused(() => store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), owner)).Code);
        var again = store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner());
        Assert.Equal((TeamMemberStates.Shadow, 2, 6), (again.State, again.ActivationRevision, again.History.Count));
    }

    [Fact]
    public void Retire_revokes_principal_and_keeps_the_archive_readable()
    {
        var store = Store();
        store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner());
        Assert.True(_security.HasLiveTeamMemberGrant(Workspace, Warden));

        var retired = store.Retire(Workspace, Warden, new TeamMemberChangeRequest("Charter closed"), Owner());

        Assert.Equal(TeamMemberStates.Retired, retired.State);
        Assert.Equal(TeamMemberStates.Retired, Entry(store, Warden).Activation!.State);
        Assert.False(_security.HasLiveTeamMemberGrant(Workspace, Warden));
        Assert.Equal("team-member-not-active", Refused(() =>
            store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner())).Code);
        Assert.Equal("team-member-not-active", Refused(() =>
            store.Resume(Workspace, Warden, new TeamMemberChangeRequest(), Owner())).Code);
    }

    [Fact]
    public void Fork_and_hire_inherit_every_skill_of_the_shipped_role()
    {
        RoleSkillDeclaration[] skills =
        [
            new("role-knowledge", "studio/example", "^1.0.0", Required: true),
            new("task-procedure", "studio/optional", "^2.0.0"),
        ];
        var basis = new TeamMemberCatalogue().Find(Warden)!.Descriptor with { Skills = skills };
        var catalogue = new TeamMemberCatalogue([basis], fromPolicy: true);
        var fork = Store(catalogue).Fork(Workspace, Warden, new TeamMemberForkRequest("night-warden"), Owner());
        Assert.Equal(skills, Assert.Single(fork.Revisions).Descriptor.Skills);
        Assert.Equal(skills, Store(catalogue).List(Workspace).TeamMembers.Single(row => row.Id == fork.Id).Descriptor.Skills);

        var hire = new TeamMemberHiring("list", "balanced", "Focus", "Limits", "model", "medium",
            14, 10, "owner", "A1", null, _clock.GetUtcNow().UtcDateTime);
        Assert.Equal(skills, hire.Apply(basis).Skills);
    }

    [Fact]
    public void A_fork_is_independent_of_later_catalogue_revisions_until_the_owner_adopts_one()
    {
        var current = new TeamMemberCatalogue();
        var warden = current.Find(Warden)!.Descriptor;
        var store = Store();
        var fork = store.Fork(Workspace, Warden, new TeamMemberForkRequest("night-warden", "Night warden",
            "Watch backups and credentials overnight. Report gaps with evidence. Never change a setting yourself.",
            Scope: new TeamMemberScopeNarrowingV1(Areas: ["operations.backups", "access.credentials"])), Owner());
        Assert.Equal(("2026.11.1", warden.Revision, Warden), (fork.Revisions[0].Revision, fork.Revisions[0].BasedOnRevision, fork.ForkOf));
        store.Activate(Workspace, "night-warden", new TeamMemberActivateRequest(), SteppedUpOwner());
        store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner());

        // The catalogue ships a new warden revision; the workspace state is read back after the restart.
        var next = warden with
        {
            Revision = "2099.1.1", Floors = [.. warden.Floors, "backup.destination-unset:95"],
        };
        var upgraded = Store(new TeamMemberCatalogue(current.Entries.Select(entry =>
            entry.Descriptor.Id == Warden ? next : entry.Descriptor), fromPolicy: true));

        var forked = Entry(upgraded, "night-warden");
        Assert.Equal((TeamMemberSources.Fork, "2026.11.1", next.Revision), (forked.Source, forked.Revision, forked.AdoptableRevision));
        Assert.Equal(fork.Revisions[0].Digest, forked.Digest);
        Assert.Equal(fork.Revisions[0].Digest, forked.Activation!.DescriptorDigest);
        Assert.DoesNotContain("backup.destination-unset:95", forked.Activation.Descriptor.Floors);
        var catalogueActivation = Entry(upgraded, Warden);
        Assert.Equal((next.Revision, warden.Revision, next.Revision),
            (catalogueActivation.Revision, catalogueActivation.Activation!.DescriptorRevision, catalogueActivation.AdoptableRevision));

        // Adopting into a live activation changes what runs, so it needs a fresh step-up.
        var auditStart = _security.ControlPlaneAudit.HeadSequence;
        Assert.Equal("step-up-required", Refused(() => upgraded.Adopt(Workspace, "night-warden", new TeamMemberChangeRequest(), Owner())).Code);
        var adopted = upgraded.Adopt(Workspace, "night-warden", new TeamMemberChangeRequest("Take the new floor"), SteppedUpOwner());

        Assert.Equal(("2026.11.2", null, "Night warden"), (adopted.Revision, adopted.AdoptableRevision, adopted.Title));
        Assert.Contains("backup.destination-unset:95", adopted.Descriptor.Floors);
        Assert.Equal(["operations.backups", "access.credentials"], adopted.Descriptor.Scope.Areas);
        Assert.StartsWith("Watch backups and credentials overnight.", adopted.Descriptor.Charter);
        Assert.Equal((2, "2026.11.2", adopted.Digest),
            (adopted.Activation!.ActivationRevision, adopted.Activation.DescriptorRevision, adopted.Activation.DescriptorDigest));
        Assert.Equal("team-member-current", Refused(() =>
            upgraded.Adopt(Workspace, "night-warden", new TeamMemberChangeRequest(), SteppedUpOwner())).Code);
        Assert.Equal(warden.Revision, Entry(upgraded, Warden).Activation!.DescriptorRevision);
        Assert.Equal(next.Revision, upgraded.Adopt(Workspace, Warden, new TeamMemberChangeRequest(), SteppedUpOwner()).Activation!.DescriptorRevision);
        Assert.Equal(["team-member.adopt", "team-member.adopt"], TeamMemberAudit(auditStart).Select(entry => entry.Operation));
    }

    [Fact]
    public void A_fork_needs_the_owner_a_new_id_and_a_valid_descriptor()
    {
        var store = Store();
        var auditStart = _security.ControlPlaneAudit.HeadSequence;

        Assert.Equal("owner-required", Refused(() => store.Fork(Workspace, Warden, new TeamMemberForkRequest("mine"), Admin())).Code);
        Assert.Equal("team-member-exists", Refused(() => store.Fork(Workspace, Warden, new TeamMemberForkRequest("cost-controller"), Owner())).Code);
        Assert.Equal("invalid-fork", Refused(() => store.Fork(Workspace, Warden, new TeamMemberForkRequest("Bad Id"), Owner())).Code);
        Assert.Equal("invalid-fork", Refused(() =>
            store.Fork(Workspace, Warden, new TeamMemberForkRequest("long", Charter: new string('x', 601)), Owner())).Code);
        Assert.Equal("team-member-not-found", Refused(() => store.Fork(Workspace, "nobody", new TeamMemberForkRequest("x"), Owner())).Code);

        var fork = store.Fork(Workspace, Warden, new TeamMemberForkRequest("mine"), Owner());
        Assert.DoesNotContain("tool-use.read", Assert.Single(fork.Revisions).Descriptor.Operations);
        Assert.Equal("team-member-exists", Refused(() => store.Fork(Workspace, Warden, new TeamMemberForkRequest("mine"), Owner())).Code);
        Assert.Equal("fork-source-not-catalogue", Refused(() =>
            store.Fork(Workspace, "mine", new TeamMemberForkRequest("mine-too"), Owner())).Code);
        Assert.Equal("team-member.fork", Assert.Single(TeamMemberAudit(auditStart)).Operation);
        Assert.Equal(new TeamMemberCatalogue().Entries.Count + 1, store.List(Workspace).TeamMembers.Count);
    }

    [Fact]
    public void Activation_settings_only_narrow_the_descriptor_and_keep_its_rules()
    {
        var store = Store();
        var owner = SteppedUpOwner();
        TeamMemberActivateRequest[] invalid =
        [
            new(new TeamMemberAttributesOverrideV1(Autonomy: "A2")),
            new(new TeamMemberAttributesOverrideV1(Focus: new Dictionary<string, int> { ["weather"] = 100 })),
            new(new TeamMemberAttributesOverrideV1(Focus: new Dictionary<string, int> { ["backups"] = 50, ["credentials"] = 40 })),
            new(new TeamMemberAttributesOverrideV1(Thoroughness: 6)),
            new(Allowance: new TeamMemberAllowanceOverrideV1(TokensPerWeek: TeamMemberDescriptorValidator.MaxTokensPerWeek + 1)),
            new(Allowance: new TeamMemberAllowanceOverrideV1(MinutesPerSession: 30)),
            new(Scope: new TeamMemberScopeNarrowingV1(Areas: ["frontend.visual"])),
            new(Scope: new TeamMemberScopeNarrowingV1(Areas: [])),
        ];
        foreach (var request in invalid)
            Assert.Equal("invalid-activation", Refused(() => store.Activate(Workspace, Warden, request, owner)).Code);
        Assert.Equal("team-member-not-found", Refused(() => store.Activate(Workspace, "nobody", new TeamMemberActivateRequest(), owner)).Code);
        Assert.Equal("workspace-not-found", Refused(() => store.List("elsewhere")).Code);

        // A refused request consumes no step-up. A0 keeps the descriptor's evidence and goal draft grants.
        var observing = store.Activate(Workspace, Warden, new TeamMemberActivateRequest(new TeamMemberAttributesOverrideV1(Autonomy: "A0")), owner);
        Assert.Equal(["observe", "team-member.item.publish", "team-member.report.publish", "goal.draft", "tool-use.read"], observing.Operations);
        var manager = store.Activate(Workspace, "chief-of-staff", new TeamMemberActivateRequest(), SteppedUpOwner());
        Assert.Contains("card.requeue", manager.Operations);
    }

    [Fact]
    public void Attribute_edit_validates_focus_and_autonomy_and_only_changes_activation_revision()
    {
        var store = Store();
        var original = store.Activate(Workspace, Warden, new TeamMemberActivateRequest(), SteppedUpOwner());
        var focus = original.Attributes.Focus!;
        var invalidFocus = focus.ToDictionary(pair => pair.Key, pair => pair.Value);
        invalidFocus[focus.Keys.First()]++;
        Assert.Equal("invalid-team-member-attributes", Refused(() => store.ChangeAttributes(Workspace, Warden,
            new TeamMemberAttributeChangeRequest(new TeamMemberAttributesOverrideV1(Focus: invalidFocus)), Owner())).Code);
        Assert.Equal("invalid-team-member-attributes", Refused(() => store.ChangeAttributes(Workspace, Warden,
            new TeamMemberAttributeChangeRequest(new TeamMemberAttributesOverrideV1(Autonomy: "A2")), Owner())).Code);
        var changed = store.ChangeAttributes(Workspace, Warden,
            new TeamMemberAttributeChangeRequest(new TeamMemberAttributesOverrideV1(Focus: focus,
                Autonomy: "A0", RiskAppetite: "low", Thoroughness: 4, SignalThreshold: 55)), SteppedUpOwner());
        Assert.Equal(original.ActivationRevision + 1, changed.ActivationRevision);
        Assert.Equal(original.Allowance, changed.Allowance);
        Assert.Equal(original.Scope, changed.Scope);
        Assert.Equal("A0", changed.Attributes.Autonomy);
        Assert.Equal("attributes", changed.History[^1].Action);
    }

    [Theory]
    [InlineData("queue-keeper")]
    [InlineData("area-warden")]
    [InlineData("surveyor")]
    [InlineData("historian")]
    [InlineData("packer")]
    public void Dispatcher_activation_keeps_dispatch_authority_in_the_narrow_allow_list(string teamMember)
    {
        var activation = Store().Activate(Workspace, teamMember, new TeamMemberActivateRequest(), SteppedUpOwner());
        Assert.Equal(TeamMemberStates.Shadow, activation.State);
        Assert.Contains("dispatch.shadow.record", activation.Operations);
        Assert.DoesNotContain("dispatch.plan.write", activation.Operations);
        Assert.NotNull(_security.FindTeamMemberPrincipal(Workspace, teamMember));
        Assert.False(_security.HasLiveTeamMemberGrant(Workspace, teamMember));
        Assert.Equal(new[] { "observe", "dispatch.shadow.record" }, activation.Operations);
    }

    private TeamMemberActivationStore Store(TeamMemberCatalogue? catalogue = null)
        => new(Path.Combine(_root, ".metadata", "team-members"), catalogue ?? new TeamMemberCatalogue(), _security,
            id => string.Equals(id, Workspace, StringComparison.OrdinalIgnoreCase) ? Workspace : null, _clock);

    private static TeamMemberEntryV1 Entry(TeamMemberActivationStore store, string id)
        => store.List(Workspace).TeamMembers.Single(entry => entry.Id == id);

    private List<ControlPlaneAuditEntry> TeamMemberAudit(long after)
        => _security.ControlPlaneAudit.Read(after + 1, 100)
            .Where(entry => entry.Stream == ControlPlaneAuditStreams.Iam && entry.Target?.StartsWith("team-member:") == true).ToList();

    private HumanPrincipal Owner() => _security.AuthenticateSession(_ownerSession)!;

    /// <summary>A fresh Owner session right after a second-factor step-up; the fake clock may have outrun older sessions.</summary>
    private HumanPrincipal SteppedUpOwner()
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        var session = _security.Login("first.owner", Password, "team-member-tests", SecondFactorCodes.CurrentTotp(_totpSecret, Now)).SessionToken;
        var owner = _security.AuthenticateSession(session)!;
        _clock.Advance(TimeSpan.FromSeconds(30));
        return _security.ConfirmStepUp(owner, StepUpActions.TeamMemberChange, SecondFactorCodes.CurrentTotp(_totpSecret, Now));
    }

    private HumanPrincipal Admin()
    {
        var admin = _security.InviteUser(new InviteUserRequest("workspace.admin." + Guid.NewGuid().ToString("N")[..6], "Admin", "", null,
            [new IamGrantRequest(IamRoles.Admin, IamScope.Workspace)]), _ownerId).User;
        return new HumanPrincipal(admin, new StudioSession
        {
            Id = "ses_admin", UserId = admin.Id, TokenHash = "", CsrfHash = "", CreatedAt = Now, LastSeenAt = Now,
            ExpiresAt = Now.AddHours(1), AbsoluteExpiresAt = Now.AddHours(1),
        });
    }

    private static SecurityOperationException Refused<T>(Func<T> action) => Assert.Throws<SecurityOperationException>(() => action());

    private sealed class ScopeComparer : IEqualityComparer<TeamMemberScopeV1>
    {
        public bool Equals(TeamMemberScopeV1? x, TeamMemberScopeV1? y)
            => x is not null && y is not null && x.Projects.SequenceEqual(y.Projects) && x.Areas.SequenceEqual(y.Areas)
               && (x.ExcludedPaths ?? []).SequenceEqual(y.ExcludedPaths ?? []);

        public int GetHashCode(TeamMemberScopeV1 obj) => obj.Projects.Count;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        File.Delete(_root + ".kek");
    }
}
