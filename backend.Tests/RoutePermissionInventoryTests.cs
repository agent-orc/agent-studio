using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Route inventory for the rights model (IP-8): every mapped route must
/// declare a named permission, either as <see cref="RequiredPermissionMetadata"/>
/// or through one rule of <see cref="RoutePermissionCatalog"/>. A new route
/// without a declaration fails here, in every host profile that maps it.
/// </summary>
public sealed class RoutePermissionInventoryTests(RoutePermissionInventoryTests.Hosts hosts) : IClassFixture<RoutePermissionInventoryTests.Hosts>
{
    [Fact]
    public void Overlap_window_uses_project_settings_write_without_an_owner_floor()
    {
        var factory = hosts.For(SecurityProfiles.Local, null);
        var endpoint = Assert.Single(Routes(factory.Services).Where(route => route.RoutePattern.RawText
            == "/api/projects/{projectName}/dispatch/overlap-window" && RoutePermissionCatalog.Methods(route).Contains("PUT")));
        Assert.Equal(IamPermissions.ProjectSettingsWrite, RoutePermissionCatalog.Resolve(endpoint, "PUT")?.Permission);
        Assert.Null(endpoint.Metadata.GetMetadata<StudioRoleRequirement>());
        Assert.Contains(IamRoles.All, role => role.Id == IamRoles.Admin && role.Permissions.Contains(IamPermissions.ProjectSettingsWrite));
    }

    [Fact]
    public async Task Task_server_cpu_reads_the_installation_snapshot_with_operator_permission()
    {
        const string path = "/api/operator/task-server-cpu";
        var factory = hosts.For(SecurityProfiles.Local, null);
        var endpoint = Assert.Single(Routes(factory.Services).Where(route => route.RoutePattern.RawText == path));
        Assert.Equal(IamPermissions.WorkspaceOperate, RoutePermissionCatalog.Resolve(endpoint, "GET")?.Permission);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("task-server", json.RootElement.GetProperty("service").GetString());
        Assert.True(json.RootElement.TryGetProperty("sampleState", out _));
    }

    [Fact]
    public void ModelSelectionIngestionIsRunnerScoped()
    {
        Assert.Equal(IamPermissions.RunnerService,
            RoutePermissionCatalog.Resolve("POST", "/api/model-selection/events")?.Permission);
        Assert.Equal(IamPermissions.WorkspaceOperate,
            RoutePermissionCatalog.Resolve("GET", "/api/model-selection/events")?.Permission);
        Assert.Equal(IamPermissions.WorkspaceOperate,
            RoutePermissionCatalog.Resolve("GET", "/api/model-selection/active")?.Permission);
    }

    [Fact]
    public void Failed_test_ranking_route_is_project_read_scoped()
    {
        Assert.Equal(IamPermissions.ProjectRead,
            RoutePermissionCatalog.Resolve("GET", "/api/projects/{projectName}/batch-gate/failed-tests")?.Permission);
        var factory = hosts.For(SecurityProfiles.Local, null);
        Assert.Contains(Routes(factory.Services), route =>
            route.RoutePattern.RawText == "/api/projects/{projectName}/batch-gate/failed-tests");
    }

    [Fact]
    public async Task Failed_test_ranking_route_rejects_unknown_project()
    {
        var factory = hosts.For(SecurityProfiles.Local, null);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/projects/unknown-project/batch-gate/failed-tests");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Isolation_evidence_route_is_project_read_scoped_and_rejects_unknown_project()
    {
        Assert.Equal(IamPermissions.ProjectRead,
            RoutePermissionCatalog.Resolve("GET", "/api/projects/{projectName}/batch-gate/isolation-evidence")?.Permission);
        var factory = hosts.For(SecurityProfiles.Local, null);
        Assert.Contains(Routes(factory.Services), route =>
            route.RoutePattern.RawText == "/api/projects/{projectName}/batch-gate/isolation-evidence");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            "/api/projects/unknown-project/batch-gate/isolation-evidence?parentBatchId=batch-14&taskKey=AGT-2");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("run-evidence")]
    [InlineData("run-log")]
    public async Task Batch_run_artifact_routes_are_project_read_scoped(string artifact)
    {
        var route = $"/api/projects/{{projectName}}/batch-gate/{artifact}";
        Assert.Equal(IamPermissions.ProjectRead, RoutePermissionCatalog.Resolve("GET", route)?.Permission);
        var factory = hosts.For(SecurityProfiles.Local, null);
        Assert.Contains(Routes(factory.Services), entry => entry.RoutePattern.RawText == route);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            $"/api/projects/unknown-project/batch-gate/{artifact}?batchId=batch-1&runId=run-1");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    public static TheoryData<string, string?> Profiles => new()
    {
        { SecurityProfiles.Local, null },
        { SecurityProfiles.Networked, null },
        { SecurityProfiles.Networked, "http://127.0.0.1:5071" },
    };

    [Fact]
    public async Task Retired_cli_host_routes_return_not_found_while_usage_remains_mapped()
    {
        var factory = hosts.For(SecurityProfiles.Local, null);
        var routes = Routes(factory.Services);
        Assert.Contains(routes, route => route.RoutePattern.RawText == "/api/cli/usage");
        Assert.DoesNotContain(routes, route => route.RoutePattern.RawText?.Contains("working-memory", StringComparison.Ordinal) == true
            || route.RoutePattern.RawText?.Contains("session-detail", StringComparison.Ordinal) == true
            || route.RoutePattern.RawText == "/api/cli/{cliType}/session");

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        foreach (var path in new[] { "/api/cli/claude/working-memory", "/api/cli/claude/session-detail?id=missing" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        }
        foreach (var path in new[] { "/api/cli/claude/working-memory?path=missing", "/api/cli/claude/session?id=missing" })
        {
            using var response = await client.DeleteAsync(path);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Theory]
    [Trait("Category", "Guard")]
    [MemberData(nameof(Profiles))]
    public void Every_route_declares_a_known_permission(string profile, string? taskServer)
    {
        var factory = hosts.For(profile, taskServer);
        var undeclared = new List<string>();
        var unknown = new List<string>();
        var capture = Environment.GetEnvironmentVariable("ROUTE_PERMISSION_INVENTORY_DIR");
        var inventory = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var endpoint in Routes(factory.Services))
        foreach (var method in RoutePermissionCatalog.Methods(endpoint))
        {
            var required = RoutePermissionCatalog.Resolve(endpoint, method);
            var route = $"{method} {endpoint.RoutePattern.RawText}";
            if (!string.IsNullOrWhiteSpace(capture)) inventory[route] = required?.Permission;
            if (required is null) undeclared.Add(route);
            else if (!IamPermissions.IsKnown(required.Permission)) unknown.Add($"{route} -> {required.Permission}");
        }

        if (!string.IsNullOrWhiteSpace(capture))
        {
            Directory.CreateDirectory(capture);
            var topology = taskServer is null ? "monolith" : "proxy";
            File.WriteAllText(Path.Combine(capture, $"{profile}-{topology}.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    sensor = "route-permission-inventory",
                    profile,
                    topology,
                    status = undeclared.Count == 0 && unknown.Count == 0 ? "pass" : "fail",
                    findings = undeclared.Concat(unknown).Distinct().Order(StringComparer.Ordinal),
                    routes = inventory,
                }));
        }

        Assert.True(undeclared.Count == 0,
            "Routes without a declared permission (add RequirePermission or a RoutePermissionCatalog rule):\n  "
            + string.Join("\n  ", undeclared.Distinct().Order(StringComparer.Ordinal)));
        Assert.Empty(unknown);
    }

    [Theory]
    [InlineData("GET", "/api/system/readiness", IamPermissions.WorkspaceOperate)]
    [InlineData("POST", "/api/system/readiness/refresh", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/healthz/readiness", IamPermissions.Anonymous)]
    public void Readiness_routes_use_their_intended_permissions(string method, string path, string permission)
        => Assert.Equal(permission, RoutePermissionCatalog.Resolve(method, path)?.Permission);

    [Theory]
    [InlineData("GET", "/api/tasks/{jobId}", IamPermissions.ProjectRead)]
    [InlineData("PUT", "/api/tasks/{jobId}/short-version", IamPermissions.ProjectCardsWrite)]
    [InlineData("PUT", "/api/tasks/{jobId}/title", IamPermissions.ProjectCardsWrite)]
    [InlineData("PUT", "/api/tasks/{jobId}/quick", IamPermissions.ProjectCardsWrite)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/quick-changes", IamPermissions.ProjectCardsWrite)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/quick-changes/{id}/undo", IamPermissions.ProjectCardsWrite)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/quick-wishes", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/quick-changes", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/beta-release", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/beta-release", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/quick-changes/{cardKey}", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/quick-changes/missing", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/quick-changes/figure", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/quick-changes/{cardKey}/pictures/{name}", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/tasks/{jobId}/move", IamPermissions.ProjectCardsWrite)]
    [InlineData("POST", "/api/tasks/{jobId}/preview-comments", IamPermissions.ProjectCardsWrite)]
    [InlineData("POST", "/api/tasks/{jobId}/start", IamPermissions.ProjectRunsOperate)]
    [InlineData("POST", "/api/tasks/reference-status", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/tasks/acceptance-readiness", IamPermissions.ProjectRead)]
    [InlineData("PUT", "/api/tasks/{jobId}/release", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("GET", "/api/projects/{projectName}/voice-conversation", IamPermissions.ProjectRead)]
    [InlineData("PUT", "/api/projects/{projectName}/voice-conversation", IamPermissions.WorkspaceAdminister)]
    [InlineData("POST", "/api/projects/{projectName}/morning-round/voice-session", IamPermissions.WorkspaceAdminister)]
    [InlineData("POST", "/api/projects/{projectName}/environments/promotions/approve", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("POST", "/api/projects/{projectName}/environments/releases", IamPermissions.EnvironmentDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/environments/{environmentId}/rollback", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("GET", "/api/deploy/matrix", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/deploy/cards", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/deploy/run-targets/{hostId}/desired-state", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/deploy/run-targets/{hostId}/observed-state", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/projects/{projectName}/environments/{environmentId}/stop", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/environments/{environmentId}/run-target-removal/confirm", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/environments", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/status", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/releases", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/releases/page", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/releases/{releaseId}", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/deployments", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/deployments/page", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/deployments/{deploymentId}", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/deployments/{deploymentId}/log", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/deployments/{deploymentId}/release-checks/{kind}", IamPermissions.ProjectRunsOperate)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/audit", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/runbooks", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/runbooks/runs", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/runbooks/runs/{runId}", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/deploy/runbooks/runs/{runId}/log", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/environments/{environmentId}/runbooks/{name}/runs", IamPermissions.EnvironmentDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/runbooks/runs/{runId}/approve", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/runbooks/runs/{runId}/reject", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/releases/{releaseId}/deployments", IamPermissions.EnvironmentDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/deployments/{deploymentId}/approve", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/deployments/{deploymentId}/reject", IamPermissions.EnvironmentProductionDeployApprove)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/deployments/{deploymentId}/cancel", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/environments/{environmentId}/redeploy", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/environments/{environmentId}/rollback", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("GET", "/api/projects/{projectName}/testing", IamPermissions.ProjectRead)]
    [InlineData("PUT", "/api/projects/{projectName}/testing", IamPermissions.ProjectSettingsWrite)]
    [InlineData("PUT", "/api/projects/{projectName}/auto-commit", IamPermissions.ProjectSettingsWrite)]
    [InlineData("PUT", "/api/projects/{projectName}/wiki/files/{**relPath}", IamPermissions.ProjectDocsWrite)]
    [InlineData("POST", "/api/runner/{projectName}/orchestrator-chat", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/project:{projectId}/orchestrator-chat/proposals/{proposalId}/approve", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/task:{projectId}/{scopeKey}/orchestrator-chat/proposals/{proposalId}/undo", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/workbench:{projectId}/{scopeKey}/orchestrator-chat/actions", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/project:{projectId}/orchestrator-chat/opinions/ask", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/task:{projectId}/{scopeKey}/orchestrator-chat/opinions/{decisionId}/override", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/project:{projectId}/orchestrator-chat/lookups", IamPermissions.ProjectChatWrite)]
    [InlineData("GET", "/api/runner/project:{projectId}/orchestrator-chat/lookups/{id}/events", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/project:{projectId}/orchestrator-chat/lookups/{id}/stop", IamPermissions.ProjectChatWrite)]
    [InlineData("POST", "/api/runner/claim", IamPermissions.RunnerService)]
    [InlineData("GET", "/api/projects/{projectName}/bugs", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/develop-states", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/gate-economics/lane-hours", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/runner/post-merge/projects", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/runner/post-merge/projects/{project}/window", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/runner/post-merge/projects/{project}/escalation-check", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/projects/{project}/operator-candidate-verifications", IamPermissions.WorkspaceOperate)]
    [InlineData("POST", "/api/projects/{projectName}/batch-gate/queue-stalls/release", IamPermissions.ProjectRunsOperate)]
    [InlineData("POST", "/api/projects/{projectName}/deploy/deployments/{deploymentId}/intervention", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("POST", "/api/tasks/{jobId}/review-observations", IamPermissions.ProjectRunsOperate)]
    [InlineData("POST", "/api/tasks/{jobId}/review-observations/{reviewId}/later-evidence", IamPermissions.ProjectRunsOperate)]
    [InlineData("POST", "/api/tasks/{jobId}/review-observations/{reviewId}/finding-outcomes", IamPermissions.ProjectRunsOperate)]
    [InlineData("GET", "/api/v1/management/status", IamPermissions.WorkspaceOperate)]
    [InlineData("PUT", "/api/workspaces/{id}/usage-calendar", IamPermissions.WorkspaceAdminister)]
    [InlineData("GET", "/api/model-selection/policy/pace", IamPermissions.WorkspaceSettingsWrite)]
    [InlineData("PUT", "/api/model-selection/policy/pace/{cliType}/{windowLabel}", IamPermissions.WorkspaceSettingsWrite)]
    [InlineData("PUT", "/api/workspaces/{id}/autonomy", IamPermissions.WorkspaceSettingsWrite)]
    [InlineData("POST", "/api/auth/invitations", IamPermissions.AccessManage)]
    [InlineData("GET", "/api/auth/users", IamPermissions.AccessRead)]
    [InlineData("POST", "/api/auth/logout", IamPermissions.SelfSession)]
    [InlineData("POST", "/api/auth/login", IamPermissions.Anonymous)]
    [InlineData("GET", "/healthz", IamPermissions.Anonymous)]
    [InlineData("GET", "/hubs/jobs", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/auth/api-tokens", IamPermissions.AccessRead)]
    [InlineData("POST", "/api/auth/api-tokens", IamPermissions.AccessManage)]
    [InlineData("DELETE", "/api/auth/api-tokens/{id}", IamPermissions.AccessManage)]
    [InlineData("GET", "/api/auth/runner-enrollments", IamPermissions.AccessRead)]
    [InlineData("DELETE", "/api/auth/runner-enrollments/{id}", IamPermissions.AccessManage)]
    [InlineData("GET", "/api/first-run/projects/{projectId}/repository", IamPermissions.WorkspaceAdminister)]
    [InlineData("POST", "/api/first-run/git-setups", IamPermissions.WorkspaceAdminister)]
    [InlineData("GET", "/api/v1/management/credential-inventory", IamPermissions.WorkspaceAdminister)]
    [InlineData("GET", "/api/v1/management/github-app", IamPermissions.WorkspaceAdminister)]
    [InlineData("POST", "/api/v1/management/github-app/flow", IamPermissions.WorkspaceAdminister)]
    [InlineData("PUT", "/api/v1/management/github-app/credentials", IamPermissions.WorkspaceAdminister)]
    [InlineData("DELETE", "/api/v1/management/github-app", IamPermissions.WorkspaceAdminister)]
    [InlineData("POST", "/api/v1/runners/{runnerId}/repository-credentials", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/pull-gates/claim", IamPermissions.RunnerService)]
    [InlineData("PUT", "/api/pull-gates/runs/{runId}/artifacts/{name}", IamPermissions.RunnerService)]
    [InlineData("GET", "/api/gate-artifacts/{runId}/{name}", IamPermissions.RunnerService)]
    [InlineData("GET", "/api/deploy/jobs/{project}/{jobId}/artifact", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/tasks", IamPermissions.ProjectCardsWrite)]
    [InlineData("GET", "/api/filesystem-layer/snapshot", IamPermissions.WorkspaceAdminister)]
    [InlineData("GET", "/api/cli/types", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/cli/usage", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/cli/quota", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/cli/quota/outlook", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/model-selection", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/model-selection/effective", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/cli/{cliType}/models", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/cli/maintenance-model", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/cli/{name}/effective-mode", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/admin/prompts", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/admin/prompts/{name}", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/clients", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/clients/{id}", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/watcher/cases", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/watcher/proposals", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/crash-recovery/pending", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/cause-breakers", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/parked-cards", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/pickup-holds", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/workspace/screenshots", IamPermissions.WorkspaceRead)]
    [InlineData("GET", "/api/workspace/summary", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/workspaces/{workspaceId}/quota", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/workspaces/{workspaceId}/projects/{projectId}/quota", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/auto-review/status", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/system/execution-infrastructure", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/cli/quota/claude-parallel-limit", IamPermissions.WorkspaceRead)]
    [InlineData("PUT", "/api/cli/quota/claude-parallel-limit", IamPermissions.WorkspaceSettingsWrite)]
    [InlineData("GET", "/api/cli/quota/codex-runs-per-sign-in", IamPermissions.WorkspaceRead)]
    [InlineData("PUT", "/api/cli/quota/codex-runs-per-sign-in", IamPermissions.WorkspaceSettingsWrite)]
    [InlineData("GET", "/api/system/gate-capacity", IamPermissions.WorkspaceOperate)]
    [InlineData("PUT", "/api/system/gate-capacity", IamPermissions.WorkspaceAdminister)]
    [InlineData("GET", "/api/agent-rules", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/adhoc-usage", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/admin/config/orchestrator", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/admin/git-telemetry", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/admin/git-telemetry/maintenance", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/projects/{projectName}/environments/{environmentId}/volumes", IamPermissions.ProjectRead)]
    [InlineData("PUT", "/api/projects/{projectName}/environments/{environmentId}/volumes/{volume}/schedule", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/environments/{environmentId}/volumes/{volume}/backups", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("POST", "/api/projects/{projectName}/environments/{environmentId}/volumes/{volume}/backups/{backupId}/restore", IamPermissions.EnvironmentProductionDeploy)]
    [InlineData("GET", "/api/attempts/reviews/{attemptId}", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/attempts/runs/{attemptId}", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/attempts/tasks/{taskKey}", IamPermissions.WorkspaceOperate)]
    [InlineData("GET", "/api/secrets", IamPermissions.SecretsRead)]
    [InlineData("PUT", "/api/secrets/backends", IamPermissions.WorkspaceAdminister)]
    [InlineData("POST", "/api/secrets/workspace", IamPermissions.SecretsWrite)]
    [InlineData("POST", "/api/workspace/gemini/test", IamPermissions.WorkspaceAdminister)]
    [InlineData("GET", "/api/projects/{project}/secrets/{name}", IamPermissions.SecretsRead)]
    [InlineData("DELETE", "/api/projects/{project}/secrets/{name}", IamPermissions.SecretsWrite)]
    [InlineData("POST", "/api/projects/{project}/environments/{environment}/secrets/{name}/rotate", IamPermissions.SecretsWrite)]
    [InlineData("POST", "/api/runner/secrets/resolve", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/projects/{projectName}/pipeline-definition/migration", IamPermissions.ProjectSettingsWrite)]
    [InlineData("POST", "/api/projects/{projectName}/pipeline-definition/deploy-steps", IamPermissions.ProjectSettingsWrite)]
    [InlineData("POST", "/api/projects/{projectName}/pipeline-definition/deploy-steps/preview", IamPermissions.ProjectSettingsWrite)]
    [InlineData("GET", "/api/bus/{project}/messages", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/telemetry/otlp/v1/metrics", IamPermissions.Anonymous)]
    [InlineData("POST", "/api/telemetry/otlp/v1/logs", IamPermissions.Anonymous)]
    [InlineData("POST", "/api/telemetry/otlp/v1/traces", IamPermissions.Anonymous)]
    [InlineData("GET", "/api/projects/{projectName}/environments/{environmentId}/telemetry/logs", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/environments/{environmentId}/telemetry/tokens", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/projects/{projectName}/environments/{environmentId}/telemetry/tokens", IamPermissions.ProjectSettingsWrite)]
    [InlineData("DELETE", "/api/projects/{projectName}/environments/{environmentId}/telemetry/tokens/{tokenId}", IamPermissions.ProjectSettingsWrite)]
    [InlineData("GET", "/api/orchestration/decision-receipts/{receiptId}", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/impacted-tests/cards", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/impacted-tests/cards/{cardKey}", IamPermissions.ProjectRead)]
    [InlineData("POST", "/api/orchestration/decision-receipts/{receiptId}/operator-intent", IamPermissions.ProjectRunsOperate)]
    [InlineData("GET", "/api/quota/admission/{project}", IamPermissions.RunnerService)]
    [InlineData("GET", "/api/projects/{projectName}/code-quality/latest", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/code-quality/files", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/code-quality/coverage", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/code-quality/dependencies", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/projects/{projectName}/code-quality/findings", IamPermissions.ProjectRead)]
    [InlineData("GET", "/api/runner/code-quality/projects/{project}/coverage", IamPermissions.RunnerService)]
    [InlineData("GET", "/api/runner/code-quality/projects/{project}/next", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/runner/code-quality/projects/{project}/coverage", IamPermissions.RunnerService)]
    [InlineData("POST", "/api/runner/code-quality/projects/{project}/measurements", IamPermissions.RunnerService)]
    public void Representative_routes_resolve_to_their_permission(string method, string pattern, string permission)
    {
        var resolved = RoutePermissionCatalog.Resolve(method,
            Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(pattern));

        Assert.Equal(permission, resolved?.Permission);
    }

    [Fact]
    public void Environment_routes_carry_their_environment()
    {
        var approve = RoutePermissionCatalog.Resolve("PUT", "/api/tasks/{}/release");
        var rollback = RoutePermissionCatalog.Resolve("POST", "/api/projects/{}/environments/{}/rollback");

        Assert.Equal("production", approve?.Environment);
        Assert.Equal("environmentId", rollback?.EnvironmentRouteValue);
        Assert.Equal("environmentId", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/environments/{}/stop")?.EnvironmentRouteValue);
        Assert.Equal("environmentId", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/environments/{}/run-target-removal/confirm")?.EnvironmentRouteValue);
        Assert.Equal("environmentId", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/deploy/releases/{}/deployments")?.EnvironmentBodyField);
        Assert.Equal("environmentId", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/deploy/environments/{}/runbooks/{}/runs")?.EnvironmentRouteValue);
        Assert.Equal("production", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/deploy/runbooks/runs/{}/approve")?.Environment);
        Assert.Equal("production", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/deploy/runbooks/runs/{}/reject")?.Environment);
        Assert.Equal("environment", RoutePermissionCatalog.Resolve("GET", "/api/projects/{}/environments/{}/secrets")?.EnvironmentRouteValue);
        Assert.Equal("environmentId", RoutePermissionCatalog.Resolve("POST",
            "/api/projects/{}/environments/{}/volumes/{}/backups")?.EnvironmentRouteValue);
    }

    [Fact]
    public void Owner_role_routes_resolve_to_a_permission_only_the_owner_holds()
    {
        var factory = hosts.For(SecurityProfiles.Networked, null);
        var ownerRoutes = Routes(factory.Services)
            .Where(endpoint => endpoint.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole == StudioRoles.Owner)
            .ToList();

        var accessRead = RoutePermissionCatalog.Resolve("GET", "/api/auth/iam")?.Permission;
        Assert.Equal(IamPermissions.AccessRead, accessRead);
        Assert.Equal([IamRoles.Owner], IamRoles.All.Where(role => role.Permissions.Contains(accessRead!)).Select(role => role.Id));
        foreach (var endpoint in ownerRoutes)
        foreach (var method in RoutePermissionCatalog.Methods(endpoint))
        {
            var permission = RoutePermissionCatalog.Resolve(endpoint, method)?.Permission;
            Assert.NotNull(permission);
            var holders = IamRoles.All.Where(role => role.Permissions.Contains(permission!)).Select(role => role.Id).ToArray();
            Assert.True(holders.SequenceEqual([IamRoles.Owner]),
                $"{method} {endpoint.RoutePattern.RawText} -> {permission} is granted to {string.Join(", ", holders)}.");
        }
    }

    [Fact]
    public void The_task_server_proxy_declares_read_and_operate_and_the_old_catch_all_is_gone()
    {
        var factory = hosts.For(SecurityProfiles.Networked, "http://127.0.0.1:5071");
        var proxy = Assert.Single(Routes(factory.Services), endpoint => endpoint.RoutePattern.RawText == "/api/v1/{**path}");

        Assert.Equal(IamPermissions.WorkspaceRead, RoutePermissionCatalog.Resolve(proxy, "GET")?.Permission);
        Assert.Equal(IamPermissions.WorkspaceOperate, RoutePermissionCatalog.Resolve(proxy, "POST")?.Permission);
        Assert.Equal(IamPermissions.WorkspaceOperate, RoutePermissionCatalog.Resolve(proxy, "DELETE")?.Permission);
        Assert.Null(RoutePermissionCatalog.Resolve("POST", "/api/v1/{}"));
        Assert.Null(RoutePermissionCatalog.Resolve("GET", "/api/v1/{}"));
    }

    [Fact]
    public void Only_handler_checked_unaddressed_writes_accept_project_bindings()
    {
        Assert.True(RoutePermissionCatalog.Resolve("POST", "/api/tasks")?.ProjectBindingsSuffice);
        Assert.True(RoutePermissionCatalog.Resolve("POST", "/api/tasks/batch-move")?.ProjectBindingsSuffice);
        Assert.True(RoutePermissionCatalog.Resolve("POST", "/api/tasks/reorder")?.ProjectBindingsSuffice);
        Assert.True(RoutePermissionCatalog.Resolve("POST", "/api/tasks/acceptance-readiness")?.ProjectBindingsSuffice);
        Assert.True(RoutePermissionCatalog.Resolve("POST", "/api/orchestration/decision-receipts/{}/operator-intent")?.ProjectBindingsSuffice);
        Assert.False(RoutePermissionCatalog.Resolve("POST", "/api/supervisor/{}")?.ProjectBindingsSuffice);
        Assert.False(RoutePermissionCatalog.Resolve("PUT", "/api/workspaces/{}/autonomy")?.ProjectBindingsSuffice);
    }

    [Fact]
    public void Arbitrary_method_tokens_resolve_without_caching()
    {
        var endpoint = new RouteEndpoint(_ => Task.CompletedTask,
            Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse("/api/tasks/{jobId}"), 0, Microsoft.AspNetCore.Http.EndpointMetadataCollection.Empty, null);

        Assert.Null(RoutePermissionCatalog.Resolve(endpoint, "X-" + Guid.NewGuid().ToString("N")));
        Assert.Equal(IamPermissions.ProjectRead, RoutePermissionCatalog.Resolve(endpoint, "get")?.Permission);
    }

    [Fact]
    public void An_unlisted_write_route_resolves_to_nothing()
    {
        Assert.Null(RoutePermissionCatalog.Resolve("POST", "/api/tasks/{}/brand-new-mutation"));
        Assert.Null(RoutePermissionCatalog.Resolve("POST", "/api/runner/epic-planning-prompt"));
        Assert.Null(RoutePermissionCatalog.Resolve("POST", "/api/brand-new-area/{}"));
        Assert.Null(RoutePermissionCatalog.Resolve("GET", "/api/brand-new-area"));
    }

    [Fact]
    public void Iam_routes_declare_their_permission_explicitly()
    {
        var factory = hosts.For(SecurityProfiles.Networked, null);
        var iam = Routes(factory.Services)
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/auth/iam", StringComparison.Ordinal) == true)
            .ToList();

        Assert.NotEmpty(iam);
        Assert.All(iam, endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>()));
    }

    private static IReadOnlyList<RouteEndpoint> Routes(IServiceProvider services)
        => services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Distinct()
            .ToList();

    // Route metadata is immutable. The only HTTP calls here are reads with
    // fresh clients. Keep the three different routing tables on separate hosts.
    public sealed class Hosts : IAsyncLifetime
    {
        private readonly Dictionary<(string Profile, string? Server), ProfileHost> _profiles = new();

        public async Task InitializeAsync()
        {
            foreach (var row in Profiles)
            {
                var key = (Profile: (string)row[0], Server: (string?)row[1]);
                var host = new ProfileHost(key.Profile, key.Server);
                _profiles.Add(key, host);
                await host.InitializeAsync();
            }
        }

        public WebApplicationFactory<Program> For(string profile, string? taskServer)
            => _profiles[(profile, taskServer)].Factory;

        public async Task DisposeAsync()
        {
            foreach (var host in _profiles.Values) await host.DisposeAsync();
        }

        private sealed class ProfileHost(string profile, string? taskServer) : SharedTestHost("route-permissions-")
        {
            protected override void ConfigureHost(IWebHostBuilder builder)
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = Root,
                    ["Security:Profile"] = profile,
                    ["AllowedHosts"] = "*",
                    ["TaskServer:BaseUrl"] = taskServer,
                }));
            }
        }
    }
}
