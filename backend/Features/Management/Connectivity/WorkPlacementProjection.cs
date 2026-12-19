using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Management;

public sealed record WorkPlacementProject(string Id, string Name, string Location, bool ClaimedGate);
public sealed record WorkPlacementSettings(string GateMode, bool ClaimedGate, bool ClaimedBatchGate, int SshSlots,
    bool LocalOneShot, string? PlacementMode, string? GateAdmissionMode, bool SshConfigured = false, bool? AttemptCredentialCanary = null, int? SshBusy = null,
    IReadOnlyList<string>? PlacementCanaryHosts = null, IReadOnlyList<string>? GateCanaryHosts = null,
    bool? AccountAwareAdmission = null, string? PlacementCanaryProjectId = null);
public sealed record WorkPlacementEvidence(IReadOnlyList<ProviderAccountBindingDto>? Accounts,
    IReadOnlyList<PlacementShadowReceipt>? Claims, string? ClaimProjectId = null);
public sealed record WorkPlacementCell(string Work, string State, string Reason, int? Busy = null, int? Free = null,
    double? LoadPerCore = null, double? Limit = null, string? Subject = null, string? RunnerId = null, int? Slots = null);
public sealed record WorkPlacementHost(string Id, string Name, bool TaskServer, bool PublicWeb, double? Load,
    int? Cores, double? Cpu, DateTime? ObservedAt, string Pressure, IReadOnlyList<WorkPlacementCell> Cells);
public sealed record WorkPlacementBlock(string Id, string State, string Source, string? Mode = null,
    bool? Delivered = null, string? Explanation = null, string? Observation = null);
public sealed record WorkPlacementView(IReadOnlyList<WorkPlacementHost> Hosts, IReadOnlyList<WorkPlacementProject> Projects,
    string? Project, IReadOnlyList<WorkPlacementBlock> Blocks, string? EnrollOnHost,
    string? SshHost, bool UnevenLoad, string? Host = null);

/// <summary>Explains installation-level placement. Job-specific requirements remain with the claim authority.</summary>
public static class WorkPlacementProjection
{
    private static readonly TimeSpan TelemetryWindow = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RegistrationWindow = TimeSpan.FromMinutes(3);

    public static WorkPlacementView Build(StructureResponse structure, IReadOnlyList<RunnerCapabilitySnapshotDto> reports,
        string? studioMachineId, IReadOnlyList<WorkPlacementProject> projects, string? projectId, WorkPlacementSettings settings,
        DateTime now, string? hostId = null, WorkPlacementEvidence? evidence = null)
        => Prepare(structure, reports, studioMachineId, projects, projectId, settings, now, hostId).Build(settings, evidence);

    internal sealed record PlacementScope(WorkPlacementView View, WorkPlacementProject? Project, WorkPlacementHost? Selected,
        RunnerCapabilitySnapshotDto[] Active, RunnerCapabilitySnapshotDto[] Coding, bool Claimed, DateTime Now)
    {
        internal DateTime ClaimObservationStart => Now - TelemetryWindow;

        internal WorkPlacementView Build(WorkPlacementSettings settings, WorkPlacementEvidence? evidence) =>
            View with
            {
                Blocks = Blocks(Active, Coding, settings, Selected, Project, Claimed, evidence?.Accounts, Now, evidence?.ClaimProjectId,
                    ClaimObservation(Project, Coding, evidence?.Claims, evidence?.ClaimProjectId, ClaimObservationStart, Now)),
            };
    }

    internal static PlacementScope Prepare(StructureResponse structure,
        IReadOnlyList<RunnerCapabilitySnapshotDto> reports, string? studioMachineId, IReadOnlyList<WorkPlacementProject> projects,
        string? projectId, WorkPlacementSettings settings, DateTime now, string? hostId)
    {
        var nodes = structure.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var studio = studioMachineId is null ? null : $"machine:{studioMachineId}";
        var sshNode = structure.Links.FirstOrDefault(link => link.Kind == "gate-ssh")?.To;
        var ssh = sshNode is null ? null : ExecutionMachine(sshNode, nodes);
        var project = projects.FirstOrDefault(item => item.Id == projectId);
        var claimed = project?.ClaimedGate ?? settings.ClaimedGate;
        var useSsh = !claimed || !settings.ClaimedBatchGate;
        var groups = reports.GroupBy(report => ExecutionMachine($"machine:{report.HostId}", nodes))
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var pullIntegration = reports.Any(report => Connected(report, now) && Registered(report, IntegrationCapabilities.Executor));
        var postOnGate = reports.Any(report => Connected(report, now) &&
            Registered(report, GateCapabilities.Executor) && Registered(report, GateCapabilities.PostMerge));
        var publicWebs = structure.Nodes.Where(node => node.Role == "web" && node.ParentId is not null)
            .Select(node => ExecutionMachine(node.ParentId!, nodes)).ToHashSet(StringComparer.Ordinal);
        var ids = groups.Keys.Concat(structure.Nodes.Where(node => node.Kind is "physical" or "vm" or "server" or "host")
                .Select(node => ExecutionMachine(node.Id, nodes)))
            .Concat(publicWebs)
            .Concat(new[] { studio, useSsh ? ssh : null }.OfType<string>())
            .Distinct(StringComparer.Ordinal).OrderBy(id => id != studio).ThenBy(id => nodes.GetValueOrDefault(id)?.Label ?? id, StringComparer.Ordinal);
        var hosts = ids.Select(id =>
        {
            var node = nodes.GetValueOrDefault(id);
            var registered = groups.GetValueOrDefault(id) ?? [];
            var current = node?.Facts?.Performance;
            var fresh = current is not null && now <= (current.Sample?.FreshUntil ?? current.ObservedAt + TelemetryWindow);
            var pressure = !fresh ? "unknown" : current!.CpuPercent >= 90 || (current.CpuCores > 0 && current.Load1 >= current.CpuCores)
                ? "full" : current.CpuPercent <= 10 && !(current.CpuCores > 0 && current.Load1 >= current.CpuCores)
                    ? "idle" : "normal";
            var coding = Role("coding", registered.Where(IsCoding), now, project, id == studio);
            var gate = Gate(registered, now, useSsh, claimed || settings.ClaimedBatchGate, useSsh && id == ssh && id != studio, settings);
            var post = postOnGate
                ? Role("post-merge", registered.Where(report => Registered(report, GateCapabilities.Executor)
                    && Registered(report, GateCapabilities.PostMerge)), now, null, false)
                : coding with { Work = "post-merge", Reason = coding.State is "runs" or "available" ? "coding-fallback" : coding.Reason,
                    State = coding.State == "runs" ? "available" : coding.State, Busy = null, Free = null };
            if (!postOnGate && structure.Nodes.Any(unit => unit.Role == "post-merge" &&
                    ExecutionMachine(unit.ParentId ?? unit.Id, nodes) == id && unit.Facts?.Sample?.FreshUntil >= now))
                post = new("post-merge", "runs", "post-merge-service");
            return new WorkPlacementHost(id, node?.Label ?? registered.FirstOrDefault()?.Name ?? id, id == studio,
                publicWebs.Contains(id), fresh ? current!.Load1 : null, fresh ? current!.CpuCores : null,
                fresh ? current!.CpuPercent : null, current?.ObservedAt, pressure,
                [coding, Role("review", registered.Where(report => ObservedStructureProjection.RoleOf(report) == "review"), now, null, false),
                    gate, pullIntegration && id != studio
                        ? Role("integration", registered.Where(report => Registered(report, IntegrationCapabilities.Executor)), now, null, false)
                        : Central("integration", id == studio), post,
                    settings.LocalOneShot ? Central("one-shot", id == studio)
                        : Role("one-shot", registered.Where(report => report.Capabilities.Any(cap => cap.Key.StartsWith("model-acceptance:", StringComparison.Ordinal))),
                            now, null, false)]);
        }).ToArray();
        var enroll = hosts.FirstOrDefault(host => host.Pressure == "idle" &&
            host.Cells[0].Reason == "role-missing" && groups.ContainsKey(host.Id));
        var sshLabel = useSsh ? hosts.FirstOrDefault(host => host.Id == ssh)?.Name : null;
        var selected = hosts.FirstOrDefault(host => host.Id == hostId) ?? hosts.FirstOrDefault();
        var selectedReports = selected is null ? [] : groups.GetValueOrDefault(selected.Id) ?? [];
        var active = selectedReports.Where(report => Connected(report, now)).ToArray();
        var location = project?.Location;
        var classCapability = ExecutionLocations.RequiredClassCapability(location);
        var codingReports = active.Where(report => IsCoding(report) && (project is null ||
            (location != ExecutionLocations.Local && MatchesLocation(report, project.Location, classCapability)
                && AllowsProject(report, project)))).ToArray();
        var view = new WorkPlacementView(hosts, projects, project?.Id, [],
            enroll?.Name, sshLabel, hosts.Any(host => host.Pressure == "full") && hosts.Any(host => host.Pressure == "idle"), selected?.Id);
        return new(view, project, selected, active, codingReports, claimed, now);
    }

    private static string ExecutionMachine(string id, IReadOnlyDictionary<string, StructureNode> nodes)
    {
        // Keep VM kernels separate. Collapse services and containers into the kernel that provides their capacity.
        var current = id;
        for (var remaining = nodes.Count; remaining > 0 && nodes.TryGetValue(current, out var node); remaining--)
        {
            if (node.Kind is "physical" or "vm" or "server" ||
                node.ParentId is not { } parent || !nodes.TryGetValue(parent, out var enclosing) ||
                parent == "installation" || enclosing.Kind is "boundary" or "system" or "environment" or "location" or "region")
                break;
            current = parent;
        }
        return current;
    }

    private static bool Connected(RunnerCapabilitySnapshotDto report, DateTime now) =>
        report.Status is "active" or "online" && now - report.LastSeenAt <= RegistrationWindow;

    private static bool IsCoding(RunnerCapabilitySnapshotDto report) =>
        report.Telemetry?.Structure?.Role == "coding" || Registered(report, CapabilityProtocol.CodingExecutor)
        || Registered(report, ReviewCapabilities.CodingExecutor);

    private static bool Registered(RunnerCapabilitySnapshotDto report, string key) =>
        report.Capabilities.Any(capability => capability.Key == key);

    private static bool Ready(CapabilityHealthDto capability, DateTime now) =>
        capability.IsFresh && capability.FreshUntil >= now && capability.AdvertisedStatus == "ready" &&
        capability.HealthState == CapabilityHealthStates.Healthy;

    private static bool HasReady(RunnerCapabilitySnapshotDto report, string key, DateTime now) =>
        report.Capabilities.Any(capability => capability.Key == key && Ready(capability, now));

    private static WorkPlacementCell Central(string work, bool studio) =>
        new(work, studio ? "special" : "blocked", "studio-only");

    private static WorkPlacementCell Gate(RunnerCapabilitySnapshotDto[] reports, DateTime now, bool useSsh,
        bool allowPull, bool sshHere, WorkPlacementSettings settings)
    {
        var pull = Role("gate", reports.Where(report => Registered(report, GateCapabilities.Executor)), now, null, false);
        if (sshHere)
        {
            var busy = settings.SshBusy;
            int? free = busy is null ? null : Math.Max(0, settings.SshSlots - busy.Value);
            if (allowPull && (pull.State is "runs" or "available"))
                return pull with { State = busy > 0 ? "runs" : pull.State, Reason = "ssh-and-claimed",
                    Busy = Add(busy, pull.Busy), Free = Add(free, pull.Free) };
            return new("gate", "runs", "fixed-ssh", busy, free, Slots: settings.SshSlots);
        }
        if (useSsh && pull.State == "blocked" && pull.Reason == "role-missing")
            return new("gate", "blocked", settings.SshConfigured ? "fixed-elsewhere" : "ssh-unconfigured");
        if (useSsh && !allowPull && (pull.State is "runs" or "available"))
            return pull with { State = "waiting", Reason = "gate-bridge" };
        return pull;
    }

    private static int? Add(int? left, int? right) => left is null && right is null
        ? null : left.GetValueOrDefault() + right.GetValueOrDefault();

    private static bool MatchesLocation(RunnerCapabilitySnapshotDto report, string location, string? classCapability) =>
        classCapability is null
            ? string.Equals(report.RunnerId, location, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(report.Name, location, StringComparison.OrdinalIgnoreCase)
            : Registered(report, classCapability);

    private static bool AllowsProject(RunnerCapabilitySnapshotDto report, WorkPlacementProject project) =>
        report.ProjectPolicy is not { AllowAllProjects: false } policy ||
        policy.AllowedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase);

    private static WorkPlacementCell Role(string work, IEnumerable<RunnerCapabilitySnapshotDto> candidates, DateTime now,
        WorkPlacementProject? project, bool studio)
    {
        var reports = candidates.ToArray();
        if (project?.Location == ExecutionLocations.Local)
            return studio ? new(work, "runs", "project-local") : new(work, "blocked", "project-local");
        var location = project?.Location;
        var classCapability = ExecutionLocations.RequiredClassCapability(location);
        if (location is not null)
        {
            var matched = reports.Where(report => MatchesLocation(report, location, classCapability)).ToArray();
            if (matched.Length == 0)
                return new(work, "blocked", classCapability is null ? "project-pinned" : "project-class", Subject: location);
            reports = matched;
        }
        if (reports.Length == 0) return new(work, "blocked", "role-missing");
        if (project is not null)
        {
            reports = reports.Where(report => AllowsProject(report, project)).ToArray();
            if (reports.Length == 0) return new(work, "blocked", "project-policy", Subject: project.Name);
        }
        var cells = reports.Select(report => RunnerCell(work, report, now)).ToArray();
        var best = cells.OrderBy(cell => cell.State switch { "runs" => 0, "available" => 1, "waiting" => 2, _ => 3 }).First();
        var current = cells.Where(cell => cell.Busy is not null).ToArray();
        return best with
        {
            Busy = current.Length == 0 ? null : current.Sum(cell => cell.Busy),
            Free = current.Any(cell => cell.Free is not null) ? current.Sum(cell => cell.Free) : null,
        };
    }

    private static WorkPlacementCell RunnerCell(string work, RunnerCapabilitySnapshotDto report, DateTime now)
    {
        WorkPlacementCell Cell(string state, string reason) => new(work, state, reason, RunnerId: report.RunnerId);
        if (!Connected(report, now)) return Cell("blocked", "offline");

        var telemetry = report.Telemetry is { } sample && now - sample.ObservedAt <= TelemetryWindow ? sample : null;
        var gate = work is "coding" or "review" ? telemetry?.ClaimLoadGate : null;
        int? busy = work is "gate" or "post-merge" ? report.ActiveGateCount : work == "one-shot" ? null : telemetry?.ActiveSlots;
        var slots = work == "one-shot" ? null : telemetry?.ReviewPlane?.CurrentCeiling ??
            telemetry?.Structure?.EffectiveSlotLimit ?? report.RoleMaxParallelism ?? report.EffectiveMaxParallelism
            ?? telemetry?.Structure?.SlotLimit;
        int? free = busy is null || slots is null ? null : Math.Max(0, slots.Value - busy.Value);

        var cell = Assess() with { Busy = busy, Free = free };
        if (busy > 0 && cell.State == "available")
            cell = cell with { State = "runs" };
        return cell;

        WorkPlacementCell Assess()
        {
            if (work is "coding" or "review" && !report.Capabilities.Any(capability =>
                capability.Key.StartsWith("provider-auth:", StringComparison.Ordinal) && Ready(capability, now)))
                return Cell("blocked", report.Capabilities.Count == 0 ? "capabilities-unknown" : "provider");
            if (work == "coding" && !HasReady(report, CapabilityProtocol.GitPush, now))
                return Cell("blocked", "push");
            if (work == "one-shot" && !report.Capabilities.Any(capability =>
                capability.Key.StartsWith("model-acceptance:", StringComparison.Ordinal) && Ready(capability, now)))
                return Cell("blocked", "provider");
            var containment = report.Capabilities.FirstOrDefault(capability => capability.Key == CapabilityProtocol.AttemptContainment);
            if (containment?.Identity == "refuse") return Cell("blocked", "containment");
            // AGT-4234: memory closes claims next to load and is named as such.
            if (gate is { State: "closed", Reason: ClaimGateReasons.MemoryAvailable or ClaimGateReasons.MemoryPressure })
                return Cell("waiting", "claim-memory");
            if (gate?.State == "closed")
                return Cell("waiting", "claim-load") with { LoadPerCore = gate.LoadPerCore, Limit = gate.Threshold };
            if (work != "one-shot" && report.HostAdmission.AdmissionState != "open")
                return Cell("waiting", "draining");
            if (free == 0) return Cell(busy > 0 ? "runs" : "waiting", "slots-full");
            return Cell("available", work == "review" && gate is null && busy is not > 0 ? "review-load-unreported" : "eligible");
        }
    }

    private static WorkPlacementBlock[] Blocks(RunnerCapabilitySnapshotDto[] active, RunnerCapabilitySnapshotDto[] coding,
        WorkPlacementSettings settings, WorkPlacementHost? host, WorkPlacementProject? project, bool claimed,
        IReadOnlyList<ProviderAccountBindingDto>? accounts, DateTime now, string? claimProjectId, string claimObservation)
    {
        var readyCoding = coding.Where(report => HasReady(report, CapabilityProtocol.CodingExecutor, now)
            || HasReady(report, ReviewCapabilities.CodingExecutor, now)).ToArray();
        var scoped = project is null ? active : active.Where(report => AllowsProject(report, project)).ToArray();
        var gate = active.Where(report => HasReady(report, GateCapabilities.Executor, now)).ToArray();
        var pullsGate = claimed || settings.ClaimedBatchGate;
        var containment = scoped.SelectMany(report => report.Capabilities)
            .Where(capability => capability.Key == CapabilityProtocol.AttemptContainment && capability.IsFresh && capability.FreshUntil >= now)
            .ToArray();
        var containerMode = containment.Any(cap => cap.Detail?.Contains("contained-default", StringComparison.Ordinal) == true) ? "contained"
            : containment.Any(cap => cap.Detail?.Contains("shadow", StringComparison.Ordinal) == true) ? "shadow"
            : containment.Any(cap => cap.Detail?.Contains("canary", StringComparison.Ordinal) == true) ? "canary"
            : containment.Any(cap => cap.Detail?.Contains("mode-off", StringComparison.Ordinal) == true) ? "off" : null;

        string Observed(bool found) => found ? "in-use" : "unknown";
        var adapter = scoped.SelectMany(report => report.Capabilities)
            .FirstOrDefault(cap => cap.Key == CapabilityProtocol.HostAgentAdapter && Ready(cap, now));
        var canonical = accounts?.Any(account =>
            (account.Confidence is "observed" or "owner-confirmed") && !account.RequiresReconfirmation &&
            HostQuotaCoordinator.Valid(account.Provider, account.SubscriptionKey) &&
            account.SubscriptionKey != ProviderAccountDigest.Create(account.Provider, null) &&
            account.ObservedAt <= now && now - account.ObservedAt <= TimeSpan.FromSeconds(HostQuotaCoordinator.DefaultTtlSeconds) &&
            scoped.Any(report => report.HostId == account.HostId && report.RunnerId == account.RunnerId
                && report.RegisteredAt <= account.ObservedAt && HasReady(report, CapabilityProtocol.ProviderAuthentication(account.Provider), now))) == true;
        return
        [
            new("pull-coding", project?.Location == ExecutionLocations.Local ? "off" : Observed(readyCoding.Length > 0),
                "executor:coding"),
            new("pull-review", Observed(active.Any(report => HasReady(report, ReviewCapabilities.ReviewExecutor, now)
                || HasReady(report, CapabilityProtocol.ReviewExecutor, now))), "executor:review"),
            new("pull-gate", pullsGate ? Observed(gate.Length > 0) : "off", "RemoteGate:Transport / BatchGate:Execution",
                settings.ClaimedBatchGate ? $"{settings.GateMode} / claimed" : settings.GateMode),
            new("pull-integration", Observed(active.Any(report => HasReady(report, IntegrationCapabilities.Executor, now))), IntegrationCapabilities.Executor),
            new("pull-post-merge", Observed(gate.Any(report => HasReady(report, GateCapabilities.PostMerge, now))), GateCapabilities.PostMerge),
            new("pull-one-shot", settings.LocalOneShot ? "off" : Observed(active.Any(report => report.Capabilities.Any(cap =>
                cap.Key.StartsWith("model-acceptance:", StringComparison.Ordinal) && Ready(cap, now)))), "Security:Profile"),
            new("host-agent", Observed(adapter is not null), CapabilityProtocol.HostAgentAdapter, Delivered: true,
                Observation: adapter?.Identity == "gate" ? "gate-adapter-observed" : adapter is not null ? "host-adapter-observed" : "adapter-unreported"),
            new("machine-budget", "missing", "AGT-4403 / AGT-4404"),
            new("gate-admission", GateGrantState(settings, gate, pullsGate),
                "TaskServer:GateAdmissionMode", settings.GateAdmissionMode),
            new("work-container", containment.Any(cap => cap.Identity == "container") ? "in-use"
                : containerMode is null ? "unknown" : "off", "RUNNER_WORK_CONTAINER_MODE", containerMode),
            new("job-access", settings.AttemptCredentialCanary == false ? "off" : "unknown",
                "TaskServer:AttemptCredentialCanaryEnabled", settings.AttemptCredentialCanary == true ? "canary" : null),
            new("account-access", settings.AccountAwareAdmission == false ? "off" : "unknown", "Provider account bindings",
                Delivered: settings.AccountAwareAdmission, Explanation: settings.AccountAwareAdmission == false ? "account-admission-unavailable" : null,
                Observation: canonical ? "account-binding-observed" : "account-binding-unreported"),
            new("enroll", "unknown", "Runner enrollments", Delivered: true,
                Observation: scoped.Length > 0 ? "registration-observed" : "registration-unreported"),
            new("drain", "missing", "AGT-4405"),
            CodingPlacement(settings, host, project, claimProjectId, coding, readyCoding, claimObservation),
        ];
    }

    private static string GateGrantState(WorkPlacementSettings settings, RunnerCapabilitySnapshotDto[] gate, bool pullsGate) =>
        settings.GateAdmissionMode switch
        {
            "slot" => "off",
            "grant" or "canary" when !pullsGate => "off",
            "grant" when gate.Length > 0 => "in-use",
            "canary" when gate.Length > 0 && settings.GateCanaryHosts is { } cohort =>
                gate.Any(report => cohort.Contains(report.HostId, StringComparer.Ordinal)) ? "in-use" : "off",
            _ => "unknown",
        };

    private static string ClaimObservation(WorkPlacementProject? project, RunnerCapabilitySnapshotDto[] coding,
        IReadOnlyList<PlacementShadowReceipt>? claims, string? claimProjectId, DateTime since, DateTime now)
    {
        claimProjectId ??= project?.Id;
        var receipt = project is null ? null : claims?
            .Where(item => item.ProjectId == claimProjectId && item.ObservedAt <= now && item.ObservedAt >= since
                && coding.Any(report => report.HostId == item.HostId && report.RunnerId == item.RunnerId
                    && report.RegisteredAt <= item.ObservedAt))
            .MaxBy(item => item.Id);
        return receipt?.ActualStatus switch
        {
            "claimed" when receipt.ShadowStatus != "eligible" => "claim-shadow-difference",
            "claimed" => "claim-observed",
            "empty" when receipt.CodingEvaluation?.Reason is SelectionRules.AccountQuota or "model-route-wait" =>
                "claim-model-route-wait",
            "empty" when receipt.ShadowStatus == "warm-preference" => "claim-warm-preference",
            "empty" when receipt.ShadowStatus == "eligible" => "claim-unreported",
            "empty" => "claim-placement-refused",
            _ => "claim-unreported",
        };
    }

    private static WorkPlacementBlock CodingPlacement(WorkPlacementSettings settings, WorkPlacementHost? host,
        WorkPlacementProject? project, string? claimProjectId,
        RunnerCapabilitySnapshotDto[] coding, RunnerCapabilitySnapshotDto[] readyCoding, string observation)
    {
        bool Enforces(RunnerCapabilitySnapshotDto report) => WorkPlacementModesDto.EnforcesCodingPlacement(
            settings.PlacementMode, settings.PlacementCanaryHosts!, report.HostId);
        WorkPlacementBlock Block(string state, string explanation) => new("load-placement", state,
            "TaskServer:DynamicPlacementMode", settings.PlacementMode, Delivered: settings.PlacementMode is null ? null : true,
            Explanation: explanation, Observation: observation);
        return settings.PlacementMode switch
        {
            null => Block("unknown", "placement-mode-unreported"),
            "off" => Block("off", "placement-off"),
            "shadow" => Block("off", "placement-shadow"),
            "canary" when host?.Cells[0].Reason is "project-local" or "project-pinned" or "project-class" or "project-policy" =>
                Block("off", "placement-project-excluded"),
            "canary" when settings.PlacementCanaryHosts is null || settings.PlacementCanaryProjectId is null =>
                Block("unknown", "placement-cohort-unreported"),
            "canary" when !WorkPlacementModesDto.HasCodingPlacementCohort(settings.PlacementCanaryProjectId, settings.PlacementCanaryHosts) =>
                Block("off", "placement-outside-canary"),
            "canary" when coding.Length == 0 => Block("unknown", "placement-cohort-unreported"),
            "canary" when !coding.Any(Enforces) => Block("off", "placement-outside-canary"),
            "canary" when claimProjectId is not null && claimProjectId != settings.PlacementCanaryProjectId =>
                Block("off", "placement-outside-canary"),
            "canary" when (claimProjectId ?? project?.Id) != settings.PlacementCanaryProjectId =>
                Block("unknown", "placement-cohort-unreported"),
            "canary" when readyCoding.Any(Enforces) => Block("in-use", "placement-canary"),
            "canary" => Block("unknown", "placement-cohort-unreported"),
            _ => Block("off", "placement-unsupported"),
        };
    }
}
