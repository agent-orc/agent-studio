using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Personas;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Workspace persona activation (persona team PT-1, decision PT-D1 option B):
/// activation needs the Owner and a fresh, single-use step-up and records the
/// descriptor revision and digest in shadow state for one report period;
/// pause, resume and deactivation need no step-up; every change lands in the
/// IAM audit; and a fork keeps its own revision chain, untouched by later
/// catalogue revisions until the Owner adopts one.
/// </summary>
public sealed class PersonaActivationStoreTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private const string Workspace = "main";
    private const string Warden = "operations-warden";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "persona-activation-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly AccessSecurityStore _security;
    private readonly string _ownerId;
    private readonly string _ownerSession;
    private readonly string _totpSecret;

    public PersonaActivationStoreTests()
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
    [InlineData("balanced", "Balanced")]
    [InlineData("frontier", "Frontier")]
    public void Stored_categories_are_migrated_once_without_reactivating_the_persona(string legacy, string category)
    {
        var directory = Path.Combine(_root, "persona-migration");
        var catalogue = new PersonaCatalogue();
        PersonaActivationStore Open() => new(directory, catalogue, _security, id => id == Workspace ? id : null, _clock);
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
            DescriptorDigest = PersonaDescriptorDigest.Compute(priorDescriptor),
        };
        var path = Path.Combine(directory, Workspace + ".json");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(path, JsonSerializer.Serialize(new PersonaWorkspaceStateV1(1, Workspace, [snapshot], []), json));

        var migrated = Entry(Open(), Warden).Activation!;
        Assert.Equal(activation.InstanceId, migrated.InstanceId);
        Assert.Equal(activation.Place, migrated.Place);
        Assert.Equal(category, migrated.Descriptor.Model.CapabilityClass);
        Assert.Equal(PersonaDescriptorDigest.Compute(migrated.Descriptor), migrated.DescriptorDigest);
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
    public void Installation_only_roles_refuse_project_creation()
    {
        var role = new PersonaCatalogue().Find("quality-lead")!.Descriptor with { Places = [PersonaPlaces.Installation] };
        var store = Store(new PersonaCatalogue([role]));
        var refusal = Refused(() => store.Create(Workspace,
            new(role.Id, new(PersonaPlaces.Project, "PROJ-001")), Owner()));
        Assert.Equal("persona-place-not-allowed", refusal.Code);
        Assert.Empty(store.List(Workspace).Instances);
    }

    [Fact]
    public void An_agent_role_can_allow_several_instances_at_one_place()
    {
        var role = new PersonaCatalogue().Find("quality-lead")!.Descriptor with { MaxPerPlace = 2 };
        var store = Store(new PersonaCatalogue([role]));
        var request = new PersonaCreateRequest(role.Id, new(PersonaPlaces.Workspace, Workspace));
        var first = store.Create(Workspace, request, SteppedUpOwner());
        var second = store.Create(Workspace, request, SteppedUpOwner());
        Assert.NotEqual(first.InstanceId, second.InstanceId);
        Assert.NotEqual(first.Handle, second.Handle);
        Assert.Equal(first.InstanceId, Entry(store, role.Id).Activation!.InstanceId);
        Assert.Equal("persona-place-limit", Refused(() => store.Create(Workspace, request, Owner())).Code);

        store.Deactivate(Workspace, first.InstanceId!, new(), Owner());
        Assert.Equal("persona-place-limit", Refused(() => store.Create(Workspace, request, Owner())).Code);
        var reactivated = store.Reactivate(Workspace, first.InstanceId!, new(), SteppedUpOwner());
        Assert.Equal(first.InstanceId, reactivated.InstanceId);
        Assert.Equal(first.Handle, reactivated.Handle);
        store.Retire(Workspace, first.InstanceId!, new(), Owner());

        var replacement = store.Create(Workspace, request, SteppedUpOwner());
        Assert.NotEqual(first.InstanceId, replacement.InstanceId);
        Assert.Equal(second.InstanceId, Entry(store, role.Id).Activation!.InstanceId);
        var restarted = Store(new PersonaCatalogue([role])).List(Workspace);
        Assert.Equal(3, restarted.Instances.Count);
        Assert.Equal(PersonaStates.Retired, restarted.Instances.Single(instance => instance.InstanceId == first.InstanceId).State);
    }

    [Fact]
    public void Legacy_workspace_state_migrates_all_activations_and_retains_history_and_record_keys()
    {
        var catalogue = new PersonaCatalogue();
        var wardenRole = catalogue.Find(Warden)!.Descriptor with { Places = null!, Revision = "2026.11.1" };
        var steeringRole = catalogue.Find(SteeringPolicy.Id)!.Descriptor with { Places = null!, Revision = "2026.12.1" };
        var binding = new SteeringBinding(Workspace, "PROJ-008", "repository", "build.gates", ["tests"],
            ["evidence"], steeringRole.Budget, steeringRole.Revision, PersonaDescriptorDigest.Compute(steeringRole),
            "2026.12.1", "2026.12.1", "policy");
        PersonaActivationV1 Legacy(PersonaDescriptorV1 role, string state, SteeringBinding? steering = null)
        {
            var digest = PersonaDescriptorDigest.Compute(role);
            return new(role.Id, PersonaSources.Catalogue, state, 1, role.Revision, digest, role,
                new(null, null, null), role.Attributes, role.Budget, role.Scope, [],
                Now.AddDays(-2), _ownerId, Now.AddDays(-1), state == PersonaStates.Paused ? Now : null, null,
                [new(Now.AddDays(-2), _ownerId, "activate", PersonaStates.Shadow, 1, role.Revision, digest, "first activation"),
                    new(Now, _ownerId, "pause", state, 1, role.Revision, digest, "keep history")]) { Steering = steering };
        }

        PersonaActivationV1[] old = [Legacy(wardenRole, PersonaStates.Paused), Legacy(steeringRole, PersonaStates.Paused, binding)];
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var folder = Path.Combine(_root, ".metadata", "personas");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Workspace + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new PersonaWorkspaceStateV1(1, Workspace, old, []),
            new JsonSerializerOptions(json) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        var principal = _security.ActivatePersonaPrincipal(Workspace, old[0], _ownerId);
        var itemStore = new PersonaItemStore(null as string);
        var reportStore = new PersonaReportStore(null as string);
        const string occurrenceKey = "legacy-occurrence";
        var item = itemStore.Upsert(Workspace, Warden, Warden, occurrenceKey,
            new(PersonaItemKinds.Finding, "Backup gap", "Evidence", null, [], 2, 3, 0.7, "backup-gap"), 0, Now);
        var receipt = new PersonaOccurrenceReceipt(occurrenceKey, Workspace, Warden, Warden, wardenRole.Revision,
            Now, Now, PersonaOccurrenceStates.Waiting, "grant-not-live", [], null);
        var report = reportStore.SaveStub(Workspace, receipt, wardenRole, [item], [receipt], Now);
        var before = PersonaStatsProjection.Build(old[0], [item], [receipt], [report], Now);

        var migrated = Store().List(Workspace);
        Assert.Equal(old.Length, migrated.Instances.Count);
        Assert.Equal(old.Length, migrated.Instances.Select(value => value.InstanceId).Distinct().Count());
        foreach (var legacy in old)
        {
            var next = Assert.Single(migrated.Instances, value => value.PersonaId == legacy.PersonaId);
            Assert.StartsWith("prs_", next.InstanceId);
            Assert.Equal(legacy.History, next.History);
            Assert.Equal(legacy.DescriptorDigest, next.DescriptorDigest);
            Assert.Equal(legacy.DescriptorRevision, next.DescriptorRevision);
            Assert.Equal(next.InstanceId, migrated.Personas.Single(value => value.Id == legacy.PersonaId).Activation!.InstanceId);
        }
        var migratedWarden = migrated.Instances.Single(value => value.RoleId == Warden);
        Assert.Equal(new(PersonaPlaces.Workspace, Workspace), migratedWarden.Place);
        Assert.Equal(new(PersonaPlaces.Project, binding.ProjectId),
            migrated.Instances.Single(value => value.RoleId == SteeringPolicy.Id).Place);
        Assert.Equal(principal.Id, _security.FindPersonaPrincipal(Workspace, migratedWarden.InstanceId!)!.Id);
        var after = PersonaStatsProjection.Build(migratedWarden, itemStore.List(Workspace), [receipt], reportStore.List(Workspace), Now);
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
        var catalogue = new PersonaCatalogue();
        var legacyCatalogue = new PersonaCatalogue(catalogue.Entries.Select(entry => entry.Descriptor)
            .Where(descriptor => descriptor.Id != SteeringPolicy.Id));
        var directory = Path.Combine(_root, "persona-catalogue-upgrade");
        PersonaActivationStore Store(PersonaCatalogue source) =>
            new(directory, source, _security, id => id == Workspace ? id : null, _clock);
        var legacy = Store(legacyCatalogue);
        legacy.Fork(Workspace, Warden, new PersonaForkRequest(SteeringPolicy.Id, "Custom warden"), Owner());
        var original = legacy.Activate(Workspace, SteeringPolicy.Id, new(), SteppedUpOwner());
        var principal = _security.FindPersonaPrincipal(Workspace, SteeringPolicy.Id)!;

        var upgraded = Store(catalogue);
        var entry = Assert.Single(upgraded.List(Workspace).Personas, row => row.Id == SteeringPolicy.Id);
        Assert.Equal(PersonaSources.Fork, entry.Source);
        Assert.Equal(original.DescriptorDigest, entry.Activation!.DescriptorDigest);
        Assert.Null(upgraded.PreviewSteering(Workspace, Owner()).Confirmation);
        Assert.Equal(principal.Id, _security.MintPersonaOccurrenceSession(Workspace, SteeringPolicy.Id, "custom").Principal.Id);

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
        var activations = new PersonaActivationStore(Path.Combine(_root, "fleet-personas"), new PersonaCatalogue(),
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

        Assert.False(activations.List(workspace).Personas.Single(row => row.Id == FleetOperatorPolicy.RoleId).StartsActive);
        await subscriber.ReconcileAsync(default);
        Assert.Empty(facts.ReadProjects);
        Assert.Empty(store.List(alpha.Id, null, null));
        Assert.Equal("step-up-required", Refused(() => activations.Activate(workspace, FleetOperatorPolicy.RoleId,
            new PersonaActivateRequest(), Owner())).Code);

        var activation = activations.Activate(workspace, FleetOperatorPolicy.RoleId, new PersonaActivateRequest(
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

        Assert.Equal(PersonaStates.Active,
            activations.List(workspace).Personas.Single(row => row.Id == FleetOperatorPolicy.RoleId).Activation!.State);
        Assert.Equal(["observe", "persona.report.publish"], activation.Operations);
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

        public Task<IReadOnlyList<FleetFact>> ReadAsync(ProjectRecord project, PersonaActivationV1 activation,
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

        var refused = Refused(() => store.Activate(Workspace, Warden, new PersonaActivateRequest(), Owner()));

        Assert.Equal((403, "step-up-required"), (refused.Status, refused.Code));
        Assert.Null(Entry(store, Warden).Activation);
        Assert.Empty(PersonaAudit(auditStart));
        Assert.Equal("owner-required", Refused(() => store.Activate(Workspace, Warden, new PersonaActivateRequest(), Admin())).Code);
    }

    [Fact]
    public void Activation_with_a_step_up_records_revision_digest_and_warden_shadow_for_two_weeks()
    {
        var store = Store();
        var catalogue = new PersonaCatalogue().Find(Warden)!;
        var auditStart = _security.ControlPlaneAudit.HeadSequence;
        var owner = SteppedUpOwner();

        var activation = store.Activate(Workspace, Warden, new PersonaActivateRequest(
            new PersonaAttributesOverrideV1(Thoroughness: 5, SignalThreshold: 20),
            new PersonaAllowanceOverrideV1(TokensPerWeek: 100_000),
            new PersonaScopeNarrowingV1(Projects: ["alpha"], Areas: ["operations.backups", "audit.chain"], ExcludedPaths: ["docs/"]),
            "Start the warden in shadow"), owner);

        Assert.Equal((PersonaStates.Shadow, PersonaSources.Catalogue, 1), (activation.State, activation.Source, activation.ActivationRevision));
        Assert.Equal((catalogue.Descriptor.Revision, catalogue.Digest), (activation.DescriptorRevision, activation.DescriptorDigest));
        Assert.Equal(catalogue.Digest, PersonaDescriptorDigest.Compute(activation.Descriptor));
        Assert.Equal((Now, Now.AddDays(14), _ownerId), (activation.ActivatedAt, activation.ShadowUntil, activation.ActivatedBy));
        Assert.Equal((5, 20, "A1"), (activation.Attributes.Thoroughness, activation.Attributes.SignalThreshold, activation.Attributes.Autonomy));
        Assert.Equal((100_000, 10), (activation.Allowance.TokensPerWeek, activation.Allowance.SessionsPerWeek));
        Assert.Equal(new PersonaScopeV1(["alpha"], ["operations.backups", "audit.chain"], ["docs/"]), activation.Scope,
            new ScopeComparer());
        Assert.Equal(["observe", "persona.item.publish", "persona.report.publish", "goal.draft", "persona.proposal.draft", "persona.decision.request"],
            activation.Operations);
        Assert.Equal(Warden, activation.RoleId);
        var principal = _security.FindPersonaPrincipal(Workspace, Warden)!;
        Assert.Equal(Warden, principal.PersonaRoleId);
        Assert.Equal(["alpha"], Assert.Single(_security.ListStandingGrants(principal.Id)).Scope.Projects);
        // The step-up is single use.
        Assert.Equal("step-up-required", Refused(() =>
            store.Activate(Workspace, "cost-controller", new PersonaActivateRequest(), owner)).Code);

        var audit = Assert.Single(PersonaAudit(auditStart));
        Assert.Equal(("persona.activate", $"persona:{Workspace}/{Warden}", $"human:{_ownerId}"), (audit.Operation, audit.Target, audit.Actor));
        Assert.True(_security.ControlPlaneAudit.VerifyChain().Ok);

        // The record survives a restart, and the warden shadow period ends after two weeks.
        var restarted = Store();
        _clock.Advance(TimeSpan.FromDays(14) - TimeSpan.FromSeconds(1));
        Assert.Equal(PersonaStates.Shadow, Entry(restarted, Warden).Activation!.State);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(PersonaStates.Active, Entry(restarted, Warden).Activation!.State);
        Assert.Equal("persona-active", Refused(() =>
            restarted.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner())).Code);
    }

    [Fact]
    public void Pause_resume_and_deactivation_need_no_step_up_and_are_audited()
    {
        var store = Store();
        store.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner());
        var auditStart = _security.ControlPlaneAudit.HeadSequence;
        var owner = Owner();

        Assert.Equal(PersonaStates.Paused, store.Pause(Workspace, Warden, new PersonaChangeRequest("Noisy week"), owner).State);
        Assert.Equal(PersonaStates.Shadow, store.Resume(Workspace, Warden, new PersonaChangeRequest(), owner).State);
        store.Pause(Workspace, Warden, new PersonaChangeRequest(), owner);
        var deactivated = store.Deactivate(Workspace, Warden, new PersonaChangeRequest("Retune the charter"), owner);

        Assert.Equal((PersonaStates.Inactive, Now), (deactivated.State, deactivated.DeactivatedAt!.Value));
        Assert.Equal(["activate", "pause", "resume", "pause", "deactivate"], deactivated.History.Select(item => item.Action));
        // Repeating a change that already holds is not a change and writes nothing.
        store.Deactivate(Workspace, Warden, new PersonaChangeRequest(), owner);
        Assert.Equal(
            ["persona.pause", "persona.resume", "persona.pause", "persona.deactivate"],
            PersonaAudit(auditStart).Select(entry => entry.Operation));
        Assert.All(PersonaAudit(auditStart), entry => Assert.Equal($"human:{_ownerId}", entry.Actor));
        Assert.Equal("persona-not-active", Refused(() => store.Pause(Workspace, Warden, new PersonaChangeRequest(), owner)).Code);
        Assert.Equal("persona-not-active", Refused(() =>
            store.Deactivate(Workspace, "cost-controller", new PersonaChangeRequest(), owner)).Code);
        Assert.Equal("owner-required", Refused(() => store.Deactivate(Workspace, Warden, new PersonaChangeRequest(), Admin())).Code);

        // Activating again needs a fresh step-up, starts a new shadow period and keeps the history.
        Assert.Equal("step-up-required", Refused(() => store.Activate(Workspace, Warden, new PersonaActivateRequest(), owner)).Code);
        var again = store.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner());
        Assert.Equal((PersonaStates.Shadow, 2, 6), (again.State, again.ActivationRevision, again.History.Count));
    }

    [Fact]
    public void Retire_revokes_principal_and_keeps_the_archive_readable()
    {
        var store = Store();
        store.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner());
        Assert.True(_security.HasLivePersonaGrant(Workspace, Warden));

        var retired = store.Retire(Workspace, Warden, new PersonaChangeRequest("Charter closed"), Owner());

        Assert.Equal(PersonaStates.Retired, retired.State);
        Assert.Equal(PersonaStates.Retired, Entry(store, Warden).Activation!.State);
        Assert.False(_security.HasLivePersonaGrant(Workspace, Warden));
        Assert.Equal("persona-not-active", Refused(() =>
            store.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner())).Code);
        Assert.Equal("persona-not-active", Refused(() =>
            store.Resume(Workspace, Warden, new PersonaChangeRequest(), Owner())).Code);
    }

    [Fact]
    public void A_fork_is_independent_of_later_catalogue_revisions_until_the_owner_adopts_one()
    {
        var store = Store();
        var fork = store.Fork(Workspace, Warden, new PersonaForkRequest("night-warden", "Night warden",
            "Watch backups and credentials overnight. Report gaps with evidence. Never change a setting yourself.",
            Scope: new PersonaScopeNarrowingV1(Areas: ["operations.backups", "access.credentials"])), Owner());
        Assert.Equal(("2026.11.1", "2026.12.4", Warden), (fork.Revisions[0].Revision, fork.Revisions[0].BasedOnRevision, fork.ForkOf));
        store.Activate(Workspace, "night-warden", new PersonaActivateRequest(), SteppedUpOwner());
        store.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner());

        // The catalogue ships a new warden revision; the workspace state is read back after the restart.
        var current = new PersonaCatalogue();
        var next = current.Find(Warden)!.Descriptor with
        {
            Revision = "2026.12.5", Floors = [.. current.Find(Warden)!.Descriptor.Floors, "backup.destination-unset:95"],
        };
        var upgraded = Store(new PersonaCatalogue(current.Entries.Select(entry => entry.Descriptor.Id == Warden ? next : entry.Descriptor)));

        var forked = Entry(upgraded, "night-warden");
        Assert.Equal((PersonaSources.Fork, "2026.11.1", "2026.12.5"), (forked.Source, forked.Revision, forked.AdoptableRevision));
        Assert.Equal(fork.Revisions[0].Digest, forked.Digest);
        Assert.Equal(fork.Revisions[0].Digest, forked.Activation!.DescriptorDigest);
        Assert.DoesNotContain("backup.destination-unset:95", forked.Activation.Descriptor.Floors);
        var catalogueActivation = Entry(upgraded, Warden);
        Assert.Equal(("2026.12.5", "2026.12.4", "2026.12.5"),
            (catalogueActivation.Revision, catalogueActivation.Activation!.DescriptorRevision, catalogueActivation.AdoptableRevision));

        // Adopting into a live activation changes what runs, so it needs a fresh step-up.
        var auditStart = _security.ControlPlaneAudit.HeadSequence;
        Assert.Equal("step-up-required", Refused(() => upgraded.Adopt(Workspace, "night-warden", new PersonaChangeRequest(), Owner())).Code);
        var adopted = upgraded.Adopt(Workspace, "night-warden", new PersonaChangeRequest("Take the new floor"), SteppedUpOwner());

        Assert.Equal(("2026.11.2", null, "Night warden"), (adopted.Revision, adopted.AdoptableRevision, adopted.Title));
        Assert.Contains("backup.destination-unset:95", adopted.Descriptor.Floors);
        Assert.Equal(["operations.backups", "access.credentials"], adopted.Descriptor.Scope.Areas);
        Assert.StartsWith("Watch backups and credentials overnight.", adopted.Descriptor.Charter);
        Assert.Equal((2, "2026.11.2", adopted.Digest),
            (adopted.Activation!.ActivationRevision, adopted.Activation.DescriptorRevision, adopted.Activation.DescriptorDigest));
        Assert.Equal("persona-current", Refused(() =>
            upgraded.Adopt(Workspace, "night-warden", new PersonaChangeRequest(), SteppedUpOwner())).Code);
        // The catalogue activation still runs 2026.12.4 until the Owner adopts it as well.
        Assert.Equal("2026.12.4", Entry(upgraded, Warden).Activation!.DescriptorRevision);
        Assert.Equal("2026.12.5", upgraded.Adopt(Workspace, Warden, new PersonaChangeRequest(), SteppedUpOwner()).Activation!.DescriptorRevision);
        Assert.Equal(["persona.adopt", "persona.adopt"], PersonaAudit(auditStart).Select(entry => entry.Operation));
    }

    [Fact]
    public void A_fork_needs_the_owner_a_new_id_and_a_valid_descriptor()
    {
        var store = Store();
        var auditStart = _security.ControlPlaneAudit.HeadSequence;

        Assert.Equal("owner-required", Refused(() => store.Fork(Workspace, Warden, new PersonaForkRequest("mine"), Admin())).Code);
        Assert.Equal("persona-exists", Refused(() => store.Fork(Workspace, Warden, new PersonaForkRequest("cost-controller"), Owner())).Code);
        Assert.Equal("invalid-fork", Refused(() => store.Fork(Workspace, Warden, new PersonaForkRequest("Bad Id"), Owner())).Code);
        Assert.Equal("invalid-fork", Refused(() =>
            store.Fork(Workspace, Warden, new PersonaForkRequest("long", Charter: new string('x', 601)), Owner())).Code);
        Assert.Equal("persona-not-found", Refused(() => store.Fork(Workspace, "nobody", new PersonaForkRequest("x"), Owner())).Code);

        store.Fork(Workspace, Warden, new PersonaForkRequest("mine"), Owner());
        Assert.Equal("persona-exists", Refused(() => store.Fork(Workspace, Warden, new PersonaForkRequest("mine"), Owner())).Code);
        Assert.Equal("fork-source-not-catalogue", Refused(() =>
            store.Fork(Workspace, "mine", new PersonaForkRequest("mine-too"), Owner())).Code);
        Assert.Equal("persona.fork", Assert.Single(PersonaAudit(auditStart)).Operation);
        Assert.Equal(new PersonaCatalogue().Entries.Count + 1, store.List(Workspace).Personas.Count);
    }

    [Fact]
    public void Activation_settings_only_narrow_the_descriptor_and_keep_its_rules()
    {
        var store = Store();
        var owner = SteppedUpOwner();
        PersonaActivateRequest[] invalid =
        [
            new(new PersonaAttributesOverrideV1(Autonomy: "A2")),
            new(new PersonaAttributesOverrideV1(Focus: new Dictionary<string, int> { ["weather"] = 100 })),
            new(new PersonaAttributesOverrideV1(Focus: new Dictionary<string, int> { ["backups"] = 50, ["credentials"] = 40 })),
            new(new PersonaAttributesOverrideV1(Thoroughness: 6)),
            new(Allowance: new PersonaAllowanceOverrideV1(TokensPerWeek: 2_000_000)),
            new(Allowance: new PersonaAllowanceOverrideV1(MinutesPerSession: 30)),
            new(Scope: new PersonaScopeNarrowingV1(Areas: ["frontend.visual"])),
            new(Scope: new PersonaScopeNarrowingV1(Areas: [])),
        ];
        foreach (var request in invalid)
            Assert.Equal("invalid-activation", Refused(() => store.Activate(Workspace, Warden, request, owner)).Code);
        Assert.Equal("persona-not-found", Refused(() => store.Activate(Workspace, "nobody", new PersonaActivateRequest(), owner)).Code);
        Assert.Equal("workspace-not-found", Refused(() => store.List("elsewhere")).Code);

        // A refused request consumes no step-up. A0 keeps the descriptor's evidence and goal draft grants.
        var observing = store.Activate(Workspace, Warden, new PersonaActivateRequest(new PersonaAttributesOverrideV1(Autonomy: "A0")), owner);
        Assert.Equal(["observe", "persona.item.publish", "persona.report.publish", "goal.draft"], observing.Operations);
        var manager = store.Activate(Workspace, "chief-of-staff", new PersonaActivateRequest(), SteppedUpOwner());
        Assert.Contains("card.requeue", manager.Operations);
    }

    [Fact]
    public void Attribute_edit_validates_focus_and_autonomy_and_only_changes_activation_revision()
    {
        var store = Store();
        var original = store.Activate(Workspace, Warden, new PersonaActivateRequest(), SteppedUpOwner());
        var focus = original.Attributes.Focus!;
        var invalidFocus = focus.ToDictionary(pair => pair.Key, pair => pair.Value);
        invalidFocus[focus.Keys.First()]++;
        Assert.Equal("invalid-persona-attributes", Refused(() => store.ChangeAttributes(Workspace, Warden,
            new PersonaAttributeChangeRequest(new PersonaAttributesOverrideV1(Focus: invalidFocus)), Owner())).Code);
        Assert.Equal("invalid-persona-attributes", Refused(() => store.ChangeAttributes(Workspace, Warden,
            new PersonaAttributeChangeRequest(new PersonaAttributesOverrideV1(Autonomy: "A2")), Owner())).Code);
        var changed = store.ChangeAttributes(Workspace, Warden,
            new PersonaAttributeChangeRequest(new PersonaAttributesOverrideV1(Focus: focus,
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
    public void Dispatcher_activation_keeps_dispatch_authority_in_the_narrow_allow_list(string persona)
    {
        var activation = Store().Activate(Workspace, persona, new PersonaActivateRequest(), SteppedUpOwner());
        Assert.Equal(PersonaStates.Shadow, activation.State);
        Assert.Contains("dispatch.shadow.record", activation.Operations);
        Assert.DoesNotContain("dispatch.plan.write", activation.Operations);
        Assert.NotNull(_security.FindPersonaPrincipal(Workspace, persona));
        Assert.False(_security.HasLivePersonaGrant(Workspace, persona));
        Assert.Equal(new[] { "observe", "dispatch.shadow.record" }, activation.Operations);
    }

    private PersonaActivationStore Store(PersonaCatalogue? catalogue = null)
        => new(Path.Combine(_root, ".metadata", "personas"), catalogue ?? new PersonaCatalogue(), _security,
            id => string.Equals(id, Workspace, StringComparison.OrdinalIgnoreCase) ? Workspace : null, _clock);

    private static PersonaEntryV1 Entry(PersonaActivationStore store, string id)
        => store.List(Workspace).Personas.Single(entry => entry.Id == id);

    private List<ControlPlaneAuditEntry> PersonaAudit(long after)
        => _security.ControlPlaneAudit.Read(after + 1, 100)
            .Where(entry => entry.Stream == ControlPlaneAuditStreams.Iam && entry.Target?.StartsWith("persona:") == true).ToList();

    private HumanPrincipal Owner() => _security.AuthenticateSession(_ownerSession)!;

    /// <summary>A fresh Owner session right after a second-factor step-up; the fake clock may have outrun older sessions.</summary>
    private HumanPrincipal SteppedUpOwner()
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        var session = _security.Login("first.owner", Password, "persona-tests", SecondFactorCodes.CurrentTotp(_totpSecret, Now)).SessionToken;
        var owner = _security.AuthenticateSession(session)!;
        _clock.Advance(TimeSpan.FromSeconds(30));
        _security.VerifyStepUp(owner, SecondFactorCodes.CurrentTotp(_totpSecret, Now));
        return owner;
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

    private sealed class ScopeComparer : IEqualityComparer<PersonaScopeV1>
    {
        public bool Equals(PersonaScopeV1? x, PersonaScopeV1? y)
            => x is not null && y is not null && x.Projects.SequenceEqual(y.Projects) && x.Areas.SequenceEqual(y.Areas)
               && (x.ExcludedPaths ?? []).SequenceEqual(y.ExcludedPaths ?? []);

        public int GetHashCode(PersonaScopeV1 obj) => obj.Projects.Count;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        File.Delete(_root + ".kek");
    }
}
