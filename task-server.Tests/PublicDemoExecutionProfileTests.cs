using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace TaskServer.Tests;

[Trait("Category", "Guard")]
public sealed class PublicDemoExecutionProfileTests
{
    [Fact]
    public void Unknown_task_server_profile_refuses_startup()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TASK_SERVER_PROFILE"] = "public-demo-typo",
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(
            () => new TaskServerStartupExecutionAdmission(configuration));

        Assert.Contains("Unsupported TASK_SERVER_PROFILE", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_task_server_profile_refuses_server_startup()
    {
        using var temp = new TempDirectory();
        using var factory = new TaskServerFactory(temp.Path, "public-demo-typo");

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Unsupported TASK_SERVER_PROFILE", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_inventory_rejects_executable_route_without_public_demo_expectation()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["TASK_SERVER_PROFILE"] = ExecutionAdmissionPolicy.PublicDemoProfile;
        var app = builder.Build();
        app.MapPost("/new-executable-route", () => Results.Ok())
            .WithMetadata(new TaskServerExecutionRouteMetadata(ExecutionAdmissionPath.Claim));

        var error = Assert.Throws<InvalidOperationException>(() =>
            TaskServerPublicDemoExecutionRouteInventory.ValidateStartup(
                app,
                new TaskServerStartupExecutionAdmission(builder.Configuration)));

        Assert.Contains("lack a public-demo expectation", error.Message, StringComparison.Ordinal);
        Assert.Contains("/new-executable-route", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_registered_task_server_execution_route_returns_the_same_typed_denial()
    {
        using var temp = new TempDirectory();
        await using var factory = new TaskServerFactory(temp.Path);
        using var client = factory.CreateClient();

        var admission = factory.Services.GetRequiredService<TaskServerStartupExecutionAdmission>();
        Assert.True(admission.IsPublicDemo);
        Assert.Equal(ExecutionAdmissionPolicy.PublicDemoProfile, admission.StartupProfile);
        var hostedServices = factory.Services.GetServices<IHostedService>();
        Assert.True(hostedServices.OfType<TaskServerInvariantReconciliationService>().Single().ExecutionSuppressed);
        var resultRefGc = hostedServices.OfType<ResultRefGcHostedService>().Single();
        Assert.True(resultRefGc.ExecutionSuppressed);
        Assert.Empty((await resultRefGc.RunOnceAsync()).Decisions);

        var routes = ExecutionRoutes(factory.Services);
        var allRoutes = factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToArray();
        Assert.Contains(allRoutes, route => route.RoutePattern.RawText == "/api/v1/studio/auth/invitations");
        Assert.Contains(allRoutes, route => route.RoutePattern.RawText == "/api/v1/studio/auth/invite/accept");
        Assert.Contains(allRoutes, route => route.RoutePattern.RawText == "/api/v1/studio/auth/users/{userId}/projects/{projectId}/production-approval");
        Assert.Contains(allRoutes, route => route.RoutePattern.RawText == "/api/v1/projects/{projectId}/tasks/{taskIdentity}/preview-comments");
        // Security inventory tripwire: adding, removing, or reclassifying an
        // executable endpoint requires an explicit update to this matrix.
        // AGT-3061 added the integration command plane: claims (Claim),
        // {integrationId}/lease/renew and {integrationId}/report (PostStep).
        // Integration executors publish through them, so all three are denied.
        // AGT-3181 preview feedback queues a same-card continuation (Continue).
        // AGT-3334 adds ten post-work command routes: one claim (Claim) and
        // nine subject, backend-pass, cohort, renewal and report steps (PostStep).
        // DP-S4 added the gate bundle upload (PostStep) and download (Continue).
        // DP-S5 credential lifecycle endpoints can issue and renew work material (Continue).
        // AGT-3332 records executor receipts for attempt visibility (Continue).
        // AGT-3426 adds package creation and attempt renewal/report (Review),
        // plus a review package claim (Claim); all four deny execution here.
        // AGT-3371 adds artifact chunk status, upload and completion (PostStep).
        // AGT-3505 adds one-shot creation (Start), claim (Claim), and completion
        // (Continue). The read route only observes an existing job.
        // AGT-4456 adds seven Author Check routes on PostStep.
        // AGT-4499 adds review capability blocker replanning on Review.
        // AGT-4404 adds post-work containment on PostStep.
        // AGT-4459 adds Author Check routing on PostStep.
        // AGT-5038 adds the executor choice of coding, review and verification attempts (Start).
        // AGT-5130 adds the one-shot capacity update on Continue.
        Assert.Equal(89, routes.Count);
        foreach (var path in new[]
        {
            "/api/v1/runs/{runId}/execution-choice",
            "/api/v1/reviews/attempts/{attemptId}/execution-choice",
            "/api/v1/gates/attempts/{attemptId}/execution-choice",
        })
        {
            var choiceRoute = Assert.Single(routes, route => route.RoutePattern.RawText == path);
            Assert.Equal(ExecutionAdmissionPath.Start,
                choiceRoute.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        }
        foreach (var suffix in new[]
        {
            "/profile",
            "/route",
            "/submit",
            "/{id}/receipt",
            "/attempts/{attemptId}/source",
            "/attempts/{attemptId}/settle",
            "/attempts/{attemptId}/contained",
            "/protected-work",
        })
        {
            var route = Assert.Single(routes, candidate =>
                candidate.RoutePattern.RawText == "/api/v1/author-checks" + suffix);
            Assert.Equal(ExecutionAdmissionPath.PostStep,
                route.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
            Assert.Contains("POST", route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
        }
        foreach (var (path, admissionPath) in new[]
        {
            ("/api/v1/one-shot-jobs", ExecutionAdmissionPath.Start),
            ("/api/v1/one-shot-jobs/claim", ExecutionAdmissionPath.Claim),
            ("/api/v1/one-shot-jobs/capacity", ExecutionAdmissionPath.Continue),
            ("/api/v1/one-shot-jobs/complete", ExecutionAdmissionPath.Continue),
        })
        {
            var jobRoute = Assert.Single(routes, route => route.RoutePattern.RawText == path);
            Assert.Equal(admissionPath,
                jobRoute.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        }
        foreach (var path in new[]
        {
            "/api/v1/runs/{runId}/artifact-chunks/{sha256}",
            "/api/v1/runs/{runId}/artifact-chunks",
            "/api/v1/runs/{runId}/artifact-chunks/complete",
        })
        {
            var chunkRoute = Assert.Single(routes, route => route.RoutePattern.RawText == path);
            Assert.Equal(ExecutionAdmissionPath.PostStep,
                chunkRoute.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        }
        foreach (var (path, admissionPath) in new[]
        {
            ("/api/v1/review-packages/", ExecutionAdmissionPath.Review),
            ("/api/v1/runners/{runnerId}/review-package-claims", ExecutionAdmissionPath.Claim),
            ("/api/v1/review-packages/attempts/{attemptId}/lease/renew", ExecutionAdmissionPath.Review),
            ("/api/v1/review-packages/attempts/{attemptId}/report", ExecutionAdmissionPath.Review),
        })
        {
            var packageRoute = Assert.Single(routes, route => route.RoutePattern.RawText == path);
            Assert.Equal(admissionPath,
                packageRoute.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        }
        foreach (var operation in new[] { "capability", "exchange", "renew", "revoke", "deletion" })
            Assert.Contains(routes, route => route.RoutePattern.RawText ==
                $"/api/v1/runs/{{runId}}/credentials/{operation}");
        var postWorkClaim = Assert.Single(routes, route => route.RoutePattern.RawText ==
            "/api/v1/post-work/claims");
        Assert.Equal(ExecutionAdmissionPath.Claim,
            postWorkClaim.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        var postWorkRenew = Assert.Single(routes, route => route.RoutePattern.RawText ==
            "/api/v1/post-work/attempts/{attemptId}/renew");
        Assert.Equal(ExecutionAdmissionPath.PostStep,
            postWorkRenew.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        var postWorkReport = Assert.Single(routes, route => route.RoutePattern.RawText ==
            "/api/v1/post-work/attempts/{attemptId}/report");
        Assert.Equal(ExecutionAdmissionPath.PostStep,
            postWorkReport.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        foreach (var (path, admissionPath) in new[]
        {
            ("/api/v1/projects/{project}/review-capability-blockers/{attemptId}/replan", ExecutionAdmissionPath.Review),
            ("/api/v1/post-work/attempts/{attemptId}/containment", ExecutionAdmissionPath.PostStep),
        })
        {
            var route = Assert.Single(routes, route => route.RoutePattern.RawText == path);
            Assert.Equal(admissionPath, route.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
            Assert.Contains("POST", route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
        }
        var revokedReference = Assert.Single(routes, route => route.RoutePattern.RawText ==
            "/api/v1/runs/{runId}/revoked-reference");
        Assert.Equal(ExecutionAdmissionPath.PostStep,
            revokedReference.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        var olderBriefDecision = Assert.Single(routes, route => route.RoutePattern.RawText ==
            "/api/v1/projects/{projectId}/tasks/{taskIdentity}/older-brief-delivery/decision");
        Assert.Equal(ExecutionAdmissionPath.Continue,
            olderBriefDecision.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        var executorReceipt = Assert.Single(routes, route => route.RoutePattern.RawText ==
            "/api/v1/runs/{runId}/executor-receipt");
        Assert.Equal(ExecutionAdmissionPath.Continue,
            executorReceipt.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path);
        using (var request = new HttpRequestMessage(HttpMethod.Post, Materialize(executorReceipt.RoutePattern))
               { Content = new StringContent("{}", Encoding.UTF8, "application/json") })
        using (var response = await client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(ExecutionAdmissionPolicy.ExecutionDisabledCode,
                body.RootElement.GetProperty("code").GetString());
            var detail = body.RootElement.GetProperty("detail");
            Assert.Equal(ExecutionAdmissionPolicy.PublicDemoProfile,
                detail.GetProperty("profile").GetString());
            Assert.Equal(ExecutionAdmissionPolicy.PathName(ExecutionAdmissionPath.Continue),
                detail.GetProperty("admissionPath").GetString());
        }
        Assert.Contains(routes, route => route.RoutePattern.RawText ==
            "/api/v1/steering/projects/{projectId}/tasks/{taskIdentity}/actions");
        Assert.Contains(routes, route => route.RoutePattern.RawText ==
            "/api/v1/steering/projects/{projectId}/tasks/{taskIdentity}/continuations");
        var requiredPaths = new[]
        {
            ExecutionAdmissionPath.Claim,
            ExecutionAdmissionPath.Start,
            ExecutionAdmissionPath.Continue,
            ExecutionAdmissionPath.Review,
            ExecutionAdmissionPath.Chat,
            ExecutionAdmissionPath.PostStep,
        };
        Assert.Equal(
            requiredPaths.OrderBy(path => path),
            routes.Select(route => route.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path)
                .Distinct()
                .OrderBy(path => path));
        Assert.Equal(
            new Dictionary<ExecutionAdmissionPath, int>
            {
                [ExecutionAdmissionPath.Claim] = 9,
                [ExecutionAdmissionPath.Start] = 11,
                [ExecutionAdmissionPath.Continue] = 22,
                [ExecutionAdmissionPath.Review] = 6,
                // Includes the Studio workbench orchestrator turn (AGT-2983).
                [ExecutionAdmissionPath.Chat] = 5,
                [ExecutionAdmissionPath.PostStep] = 36,
            },
            routes.GroupBy(route => route.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!.Path)
                .ToDictionary(group => group.Key, group => group.Count()));

        foreach (var route in routes)
        {
            var execution = route.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>()!;
            var expectation = route.Metadata.GetMetadata<TaskServerPublicDemoExpectationMetadata>();
            Assert.NotNull(expectation);
            Assert.Equal(execution.Path, expectation!.Path);
            Assert.Equal(ExecutionAdmissionPolicy.ExecutionDisabledCode, expectation.ExpectedCode);

            var methods = route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            foreach (var method in methods)
            {
                using var request = new HttpRequestMessage(
                    new HttpMethod(method),
                    Materialize(route.RoutePattern));
                if (method is not "GET" and not "HEAD")
                    request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(
                    ExecutionAdmissionPolicy.ExecutionDisabledCode,
                    body.RootElement.GetProperty("code").GetString());
                var detail = body.RootElement.GetProperty("detail");
                Assert.Equal(
                    ExecutionAdmissionPolicy.PublicDemoProfile,
                    detail.GetProperty("profile").GetString());
                Assert.Equal(
                    ExecutionAdmissionPolicy.PathName(execution.Path),
                    detail.GetProperty("admissionPath").GetString());
            }
        }
    }

    private static IReadOnlyList<RouteEndpoint> ExecutionRoutes(IServiceProvider services) =>
        services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<TaskServerExecutionRouteMetadata>() is not null)
            .Distinct()
            .OrderBy(endpoint => endpoint.RoutePattern.RawText, StringComparer.Ordinal)
            .ToList();

    private static string Materialize(RoutePattern pattern)
    {
        var path = pattern.RawText ?? throw new InvalidOperationException("Execution route has no raw pattern.");
        foreach (var parameter in pattern.Parameters)
        {
            path = Regex.Replace(
                path,
                @"\{(?:\*\*)?" + Regex.Escape(parameter.Name) + @"(?::[^{}]*)?\}",
                "x",
                RegexOptions.CultureInvariant);
        }
        Assert.DoesNotContain('{', path);
        return path.StartsWith('/') ? path : "/" + path;
    }

    private sealed class TaskServerFactory(
        string dataDirectory,
        string profile = ExecutionAdmissionPolicy.PublicDemoProfile)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = dataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TASK_SERVER_PROFILE"] = profile,
                }));
        }
    }
}
