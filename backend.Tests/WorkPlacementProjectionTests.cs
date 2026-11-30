using AgentStudio.Management;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class WorkPlacementProjectionTests
{
    // clock-independent: November telemetry is recorded fixture data passed to the projection as its clock.
    private static readonly DateTime Now = new(2026, 11, 28, 11, 50, 0, DateTimeKind.Utc);
    private static readonly WorkPlacementSettings Claimed = new("claimed", true, true, 5, false, "shadow", "slot");
    private static readonly WorkPlacementProject StudioProject = new("studio", "Agent Studio", "coding-main", false);

    [Fact]
    public void One_host_can_report_all_worker_roles_and_retains_its_server_role()
    {
        var view = Build([Machine("main", 4, 12, 45)],
            [Coding("coding-main", "main", busy: 2), Review("review-main", "main", 1),
             Report("gate-main", "main", 0, 5, GateCapabilities.Executor, GateCapabilities.PostMerge) with { ActiveGateCount = 1 },
             Report("integration-main", "main", 1, 2, IntegrationCapabilities.Executor)],
            settings: Claimed);

        var host = Assert.Single(view.Hosts);
        Assert.True(host.TaskServer);
        Assert.Equal("runs", Cell(host, "coding").State);
        Assert.Equal(4, Cell(host, "coding").Free);
        Assert.Equal("runs", Cell(host, "review").State);
        Assert.Equal("runs", Cell(host, "gate").State);
        Assert.Equal("runs", Cell(host, "post-merge").State);
        Assert.Equal("special", Cell(host, "integration").State);
        Assert.Contains(view.Blocks, block => block.Id == "pull-integration" && block.State == "in-use");
        Assert.Equal("available", Cell(host, "one-shot").State);
    }

    [Fact]
    public void November_two_host_fixture_projects_review_refusal_and_fixed_gate_to_the_enclosing_vm()
    {
        var main = Machine("main", 143, 12, 100);
        var kori = Machine("kori", 2, 24, 3, "vm");
        var review = Machine("review-container", 2, 24, 3) with { Kind = "container", ParentId = kori.Id };
        var gate = review with { Id = "machine:gate-container", Label = "gate-container" };
        var view = Build([main, kori, review, gate],
            [Coding("coding-main", "main", 14) with { RoleMaxParallelism = 14 },
             Review("review-main", "main", 0) with
             {
                 Telemetry = Telemetry(0) with { ClaimLoadGate = new("closed", 143d / 12, 4, 120, Now, 0) }
             },
             Review("review-kori", "review-container", 1) with { RoleMaxParallelism = 10 }],
            links: [new(main.Id, gate.Id, "gate-ssh", "Gate", "RemoteGate:SshHost")],
            settings: new("bridge", false, false, 5, true, "shadow", "slot", true, SshBusy: 1));

        Assert.Equal(2, view.Hosts.Count);
        Assert.True(view.UnevenLoad);
        var server = view.Hosts[0];
        var vm = view.Hosts[1];
        Assert.Equal("full", server.Pressure);
        Assert.Equal("idle", vm.Pressure);
        Assert.Equal("kori", view.SshHost);
        Assert.Equal("kori", view.EnrollOnHost);
        Assert.Equal(0, Cell(server, "coding").Free);
        Assert.Equal("waiting", Cell(server, "review").State);
        Assert.Equal("claim-load", Cell(server, "review").Reason);
        Assert.Equal(4d, Cell(server, "review").Limit);
        Assert.Equal(9, Cell(vm, "review").Free);
        Assert.Equal("role-missing", Cell(vm, "coding").Reason);
        Assert.Equal("fixed-elsewhere", Cell(server, "gate").Reason);
        Assert.Equal("fixed-ssh", Cell(vm, "gate").Reason);
        Assert.Equal(5, Cell(vm, "gate").Slots);
        Assert.Equal(4, Cell(vm, "gate").Free);
        Assert.Equal("coding-fallback", Cell(server, "post-merge").Reason);
        Assert.Equal("special", Cell(server, "one-shot").State);
        Assert.Contains(view.Blocks, block => block.Id == "pull-gate" && block.State == "off" && block.Mode == "bridge");
    }

    [Fact]
    public void A_project_pin_rules_out_an_otherwise_ready_coding_runner()
    {
        var view = Build([Machine("main"), Machine("kori")],
            [Coding("coding-main", "main"), Coding("coding-kori", "kori")], projects: [StudioProject], projectId: StudioProject.Id);
        Assert.Equal("available", Cell(view.Hosts[0], "coding").State);
        Assert.Equal("project-pinned", Cell(view.Hosts[1], "coding").Reason);
        Assert.Equal("coding-main", Cell(view.Hosts[1], "coding").Subject);
    }

    [Fact]
    public void A_coding_host_without_provider_sign_in_reports_the_first_owner_fix()
    {
        var view = Build([Machine("main")], [Report("coding-main", "main", 0, 6, CapabilityProtocol.CodingExecutor, CapabilityProtocol.GitPush)]);
        var coding = Cell(Assert.Single(view.Hosts), "coding");
        Assert.Equal("blocked", coding.State);
        Assert.Equal("provider", coding.Reason);
        Assert.Equal("coding-main", coding.RunnerId);
    }

    private static WorkPlacementView Build(StructureNode[] nodes, RunnerCapabilitySnapshotDto[] reports,
        WorkPlacementSettings? settings = null, StructureLink[]? links = null, WorkPlacementProject[]? projects = null,
        string? projectId = null) =>
        WorkPlacementProjection.Build(new(nodes, links ?? []), reports, "main", projects ?? [], projectId, settings ?? Claimed, Now);

    private static WorkPlacementCell Cell(WorkPlacementHost host, string work) => Assert.Single(host.Cells, cell => cell.Work == work);

    private static StructureNode Machine(string id, double load = 1, int cores = 12, double cpu = 25, string kind = "physical") =>
        new($"machine:{id}", kind, id, "installation", null, null, null, "observed", "test report",
            Facts: new(Performance: new(Now, cpu, cores, load)));

    private static RunnerCapabilitySnapshotDto Coding(string id, string host, int busy = 0) =>
        Report(id, host, busy, 6, CapabilityProtocol.CodingExecutor, CapabilityProtocol.GitPush,
            CapabilityProtocol.ProviderAuthentication("codex"), CapabilityProtocol.ModelAcceptance("codex", "model"));

    private static RunnerCapabilitySnapshotDto Review(string id, string host, int busy) =>
        Report(id, host, busy, 8, ReviewCapabilities.ReviewExecutor, CapabilityProtocol.ProviderAuthentication("codex"));

    private static RunnerCapabilitySnapshotDto Report(string id, string host, int busy, int slots, params string[] keys) =>
        new(id, id, host, id, "1", 2, "active", Now, Now, new(host, "open", null, null, null, null),
            keys.Select(key => new CapabilityHealthDto(key, "test", "ready", "healthy", null, Now, Now.AddMinutes(1),
                true, null, null, null, null, 0, null, null, null, [], [])).ToArray(), Telemetry(busy), RoleMaxParallelism: slots);

    private static HostTelemetrySnapshotDto Telemetry(int busy) =>
        new(Now, null, null, null, null, null, null, null, null, null, null, 12, busy);
}
