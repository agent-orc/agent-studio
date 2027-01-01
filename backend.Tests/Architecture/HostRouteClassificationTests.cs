using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// Verifies runner routes against the networked monolith and checks the refusal
/// behavior for the scoped Task Server client. Missing routes need an explicit reason.
/// </summary>
[Trait("Category", "Guard")]
public sealed class HostRouteClassificationTests : IDisposable
{
    /// <summary>Runner HTTP clients, including partial clients such as TaskServerClient.TeamMember.cs.</summary>
    private static IEnumerable<string> Sources()
        => Directory.EnumerateFiles(Path.Combine(RepoRoot(), "runner"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(Path.Combine(RepoRoot(), "runner"), file)
                .Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));

    private enum Monolith
    {
        /// <summary>Mapped here; a runner credential needs a named runner scope.</summary>
        RunnerScope,
        /// <summary>Deliberately unavailable in the monolith for the recorded reason.</summary>
        Optional,
        /// <summary>Mapped by Studio, with authorization verified by the feature's own tests.</summary>
        Mapped,
        /// <summary>Sent to a service other than Studio or Task Server.</summary>
        External,
        /// <summary>Health probe, open to every caller.</summary>
        Anonymous,
        /// <summary>The runner reads its own client identity without a scope.</summary>
        RunnerSelfRead,
        /// <summary>Open self-registration of the local profile; the networked profile answers 404.</summary>
        LocalProfileOnly,
    }

    private sealed record HostRoute(string Methods, string Template, Monolith Monolith, string? Reason = null);

    private const string ExecutionChoiceReason =
        "The executor choice is a field of standalone Task Server attempt records; without the route the host launches with its persisted choice (AGT-5038).";

    private static readonly HostRoute[] Classified =
    [
        new("GET", "/healthz", Monolith.Anonymous),
        new("POST", "/api/clients/register", Monolith.LocalProfileOnly),
        new("GET", "/api/clients/{}", Monolith.RunnerSelfRead),
        new("POST", "/api/clients/{}/runner-git-capability", Monolith.RunnerScope),
        new("POST", "/api/runner/artifacts", Monolith.RunnerScope),
        new("GET", "/api/runner/artifacts/limits", Monolith.RunnerScope),
        new("POST", "/api/runner/artifacts/outcome", Monolith.RunnerScope),
        new("POST", "/api/runner/claim", Monolith.RunnerScope),
        new("GET", "/api/runner/code-quality/projects/{}/coverage", Monolith.RunnerScope),
        new("GET", "/api/runner/code-quality/projects/{}/next", Monolith.RunnerScope),
        new("POST", "/api/runner/code-quality/projects/{}/coverage", Monolith.RunnerScope),
        new("POST", "/api/runner/code-quality/projects/{}/measurements", Monolith.RunnerScope),
        new("POST", "/api/runner/completion", Monolith.RunnerScope),
        new("POST", "/api/runner/events", Monolith.RunnerScope),
        new("POST", "/api/runner/lease/acquire", Monolith.RunnerScope),
        new("POST", "/api/runner/lease/release", Monolith.RunnerScope),
        new("POST", "/api/runner/lease/renew", Monolith.RunnerScope),
        new("POST", "/api/runner/lease/{}/revoked-reference", Monolith.RunnerScope),
        new("POST", "/api/runner/logs", Monolith.RunnerScope),
        new("POST", "/api/runner/model-calls/invocations", Monolith.RunnerScope),
        new("POST", "/api/runner/orchestrator-decisions/claim", Monolith.RunnerScope),
        new("POST", "/api/runner/orchestrator-decisions/complete", Monolith.RunnerScope),
        new("POST", "/api/runner/team-members/claim", Monolith.RunnerScope),
        new("POST", "/api/runner/team-members/complete", Monolith.RunnerScope),
        new("POST", "/api/runner/team-members/history", Monolith.RunnerScope),
        new("POST", "/api/runner/team-members/tool-use", Monolith.RunnerScope),
        new("GET", "/api/runner/post-merge/projects/{}", Monolith.RunnerScope),
        new("GET", "/api/runner/post-merge/projects", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/claim", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/grant", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/window", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/placement", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/close-window", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/runs", Monolith.RunnerScope),
        new("POST", "/api/runner/post-merge/projects/{}/escalation-check", Monolith.RunnerScope),
        new("POST", "/api/runner/project-chat/claim", Monolith.RunnerScope),
        new("POST", "/api/runner/project-chat/complete", Monolith.RunnerScope),
        new("POST", "/api/runner/project-chat/renew", Monolith.RunnerScope),
        new("POST", "/api/runner/project-chat/progress", Monolith.RunnerScope),
        new("GET", "/api/system/about", Monolith.RunnerScope),
        new("GET", "/api/tasks/{}/attachments/{}", Monolith.RunnerScope),
        new("GET", "/api/tasks/{}/files/{}", Monolith.RunnerScope),
        new("GET", "/api/v1/artifact-limits", Monolith.Optional, "The versioned artifact protocol depends on the standalone run ledger and resumable chunk storage."),
        new("POST", "/api/v1/author-checks/profile", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("POST", "/api/v1/author-checks/route", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("POST", "/api/v1/author-checks/submit", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("POST", "/api/v1/author-checks/{}/receipt", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("POST", "/api/v1/author-checks/attempts/{}/source", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("POST", "/api/v1/author-checks/attempts/{}/settle", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("POST", "/api/v1/author-checks/attempts/{}/contained", Monolith.Optional, "Remote author checks require the standalone authority for source staging and receipt settlement."),
        new("GET,POST", "/api/v1/failure-fingerprints", Monolith.RunnerScope),
        new("POST", "/api/v1/gates/attempts/{}/containment", Monolith.RunnerScope),
        new("POST", "/api/v1/gates/attempts/{}/execution-choice", Monolith.Optional, ExecutionChoiceReason),
        new("POST", "/api/v1/gates/attempts/{}/phase", Monolith.RunnerScope),
        new("POST", "/api/v1/gates/attempts/{}/renew", Monolith.RunnerScope),
        new("POST", "/api/v1/gates/attempts/{}/report", Monolith.RunnerScope),
        new("POST", "/api/v1/gates/claims", Monolith.RunnerScope),
        new("GET", "/api/v1/gates/subjects/{}", Monolith.RunnerScope),
        new("GET", "/api/v1/hosts/{}/runtime-capacity", Monolith.Optional, "Host placement advertisements and capacity versions require the standalone allocation store."),
        new("GET", "/api/v1/integrations/runtime-readers", Monolith.Optional, "Standalone publication workers require the fenced integration queue and registered reader cohort."),
        new("POST", "/api/v1/integrations/claims", Monolith.Optional, "Standalone publication workers require the fenced integration queue and registered reader cohort."),
        new("POST", "/api/v1/integrations/{}/lease/renew", Monolith.Optional, "Standalone publication workers require the fenced integration queue and registered reader cohort."),
        new("POST", "/api/v1/integrations/{}/report", Monolith.Optional, "Standalone publication workers require the fenced integration queue and registered reader cohort."),
        new("POST", "/api/v1/post-work/attempts/{}/containment", Monolith.Optional, "Standalone post-work claims and settlement use the separate fenced attempt queue."),
        new("POST", "/api/v1/post-work/attempts/{}/renew", Monolith.Optional, "Standalone post-work claims and settlement use the separate fenced attempt queue."),
        new("POST", "/api/v1/post-work/attempts/{}/report", Monolith.Optional, "Standalone post-work claims and settlement use the separate fenced attempt queue."),
        new("POST", "/api/v1/post-work/claims", Monolith.Optional, "Standalone post-work claims and settlement use the separate fenced attempt queue."),
        new("GET", "/api/v1/projects", Monolith.RunnerScope),
        new("GET", "/api/v1/projects/{}/repository", Monolith.Optional, "Repository origin probes require durable repository registrations and per-runner, per-instance admission receipts used by standalone placement."),
        new("GET", "/api/v1/projects/{}/tasks/{}", Monolith.RunnerScope),
        new("POST", "/api/v1/protocol/compatibility", Monolith.RunnerScope),
        new("GET", "/api/v1/reviews/attempts/{}", Monolith.RunnerScope),
        new("POST", "/api/v1/reviews/attempts/{}/cleanup", Monolith.RunnerScope),
        new("POST", "/api/v1/reviews/attempts/{}/execution-choice", Monolith.Optional, ExecutionChoiceReason),
        new("POST", "/api/v1/reviews/attempts/{}/lease/renew", Monolith.RunnerScope),
        new("POST", "/api/v1/reviews/attempts/{}/reclaim", Monolith.RunnerScope),
        new("POST", "/api/v1/reviews/attempts/{}/report", Monolith.RunnerScope),
        new("POST", "/api/v1/reviews/attempts/{}/verify-receipts", Monolith.RunnerScope),
        new("POST", "/api/v1/reviews/attempts/{}/verify-receipts/lookup", Monolith.RunnerScope),
        new("GET", "/api/v1/runner/tasks/{}/attachments/{}", Monolith.RunnerScope),
        new("PUT", "/api/v1/runners/{}", Monolith.RunnerScope),
        new("PUT", "/api/v1/runners/{}/capabilities", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/capability-failures", Monolith.RunnerScope),
        new("PUT", "/api/v1/runners/{}/checkout-read-probe", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/claims", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("GET", "/api/v1/runners/{}/cli-update", Monolith.Optional, "Standalone CLI update jobs require the host update queue and result store."),
        new("POST", "/api/v1/runners/{}/cli-update/result", Monolith.Optional, "Standalone CLI update jobs require the host update queue and result store."),
        new("POST", "/api/v1/runners/{}/device-login/claim", Monolith.RunnerScope),
        new("GET", "/api/v1/runners/{}/device-login/{}", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/device-login/{}/code", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/device-login/{}/completion", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/device-login/{}/instructions", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/git-setups/claim", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/git-setups/{}/key", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/git-setups/{}/{}", Monolith.RunnerScope),
        new("PUT", "/api/v1/runners/{}/outbox-status", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/model-calls/invocations", Monolith.Optional, "The versioned model-call ingestion routes require Task Server attribution and delivery receipts."),
        new("POST", "/api/v1/runners/{}/project-probes/{}", Monolith.Optional, "Repository origin probes require durable repository registrations and per-runner, per-instance admission receipts used by standalone placement."),
        new("POST", "/api/v1/runners/{}/provider-canary/{}", Monolith.Optional, "Provider comparison and canary reservation require fleet-wide observations and reservation state."),
        new("POST", "/api/v1/runners/{}/live-probe/{}", Monolith.Optional, "The DEV live-probe cap needs the Task Server's durable admission ledger; runners on a server without it stay uncapped."),
        new("GET", "/api/v1/runners/{}/provider-comparison", Monolith.Optional, "Provider comparison and canary reservation require fleet-wide observations and reservation state."),
        new("POST", "/api/v1/runners/{}/quota/claim", Monolith.RunnerScope),
        new("PUT", "/api/v1/runners/{}/quota/report", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/reports", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runners/{}/repository-credentials", Monolith.RunnerScope),
        new("POST", "/api/v1/runners/{}/review-claims", Monolith.RunnerScope),
        new("GET", "/api/v1/runs/{}/artifacts", Monolith.RunnerScope),
        new("POST", "/api/v1/runs/{}/artifacts", Monolith.Optional, "The versioned artifact protocol depends on the standalone run ledger and resumable chunk storage."),
        new("POST", "/api/v1/runs/{}/artifacts/package", Monolith.Optional, "The versioned artifact protocol depends on the standalone run ledger and resumable chunk storage."),
        new("GET", "/api/v1/runs/{}/artifact-chunks/{}", Monolith.Optional, "The versioned artifact protocol depends on the standalone run ledger and resumable chunk storage."),
        new("POST", "/api/v1/runs/{}/artifact-chunks", Monolith.Optional, "The versioned artifact protocol depends on the standalone run ledger and resumable chunk storage."),
        new("POST", "/api/v1/runs/{}/artifact-chunks/complete", Monolith.Optional, "The versioned artifact protocol depends on the standalone run ledger and resumable chunk storage."),
        new("GET", "/api/v1/runs/{}/artifacts/{}/content", Monolith.RunnerScope),
        new("POST", "/api/v1/runs/{}/completion", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/credentials/{}", Monolith.Optional, "The work-container canary requires the standalone attempt credential broker and executor receipt authority."),
        new("POST", "/api/v1/runs/{}/events", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runners/{}/clean-context/terminal", Monolith.RunnerScope),
        new("POST", "/api/v1/runs/{}/execution-choice", Monolith.Optional, ExecutionChoiceReason),
        new("POST", "/api/v1/runs/{}/executor-receipt", Monolith.Optional, "The work-container canary requires the standalone attempt credential broker and executor receipt authority."),
        new("POST", "/api/v1/runs/{}/lease/release", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/lease/renew", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/post-steps/{}/claim", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/post-steps/{}/complete", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/reconcile", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/result-finalization", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("PUT", "/api/v1/runs/{}/result-handoff", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/v1/runs/{}/revoked-reference", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("PUT", "/api/v1/source-facts/{}/blames", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("GET,POST", "/api/v1/source-facts/{}/demands", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("POST", "/api/v1/source-facts/{}/demands/{}/complete", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("GET,PUT", "/api/v1/source-facts/{}/diffs", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("PUT", "/api/v1/source-facts/{}/path-histories", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("POST", "/api/v1/source-facts/{}/producer/lease", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("PUT", "/api/v1/source-facts/{}/reachability", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("POST", "/api/v1/source-facts/{}/review-material/reads", Monolith.Optional, "Source fact producers require the standalone repository object and demand store."),
        new("POST", "/api/v1/work-permits/{}/accept", Monolith.Optional, "Host-owned orchestration requires the standalone permit and run ledger, including restart reconciliation."),
        new("POST", "/api/auth/runner-enroll", Monolith.Mapped),
        new("POST", "/api/auth/runner-enrollment-request", Monolith.Mapped),
        new("POST", "/api/auth/runner-enrollment-request/redeem", Monolith.Mapped),
        new("POST", "/api/auth/runner-enrollment-request/status", Monolith.Mapped),
        new("POST", "/api/auth/runner/renewal", Monolith.Mapped),
        new("GET", "/api/deploy/hosts/{}/containers", Monolith.Mapped),
        new("POST", "/api/deploy/hosts/{}/observed-state", Monolith.Mapped),
        new("POST", "/api/deploy/jobs/claim", Monolith.Mapped),
        new("GET", "/api/deploy/jobs/{}/{}/artifact", Monolith.Mapped),
        new("POST", "/api/deploy/jobs/{}/{}/log", Monolith.Mapped),
        new("POST", "/api/deploy/jobs/{}/{}/renew", Monolith.Mapped),
        new("POST", "/api/deploy/jobs/{}/{}/report", Monolith.Mapped),
        new("GET", "/api/deploy/run-targets/{}/desired-state", Monolith.Mapped),
        new("POST", "/api/deploy/run-targets/{}/observed-state", Monolith.Mapped),
        new("POST", "/api/model-selection/events", Monolith.Mapped),
        new("POST", "/api/runner/secrets/resolve", Monolith.Mapped),
        new("POST", "/api/runner/workload-identity/ssh-certificate", Monolith.Mapped),
        new("POST", HostedAppIdentityProtocol.IssuePath, Monolith.Mapped),
        new("POST", "/api/repos/{}/sensors/coverage/scan", Monolith.External, "Coverage scans target the configured Quality Studio service."),
        new("GET,PUT", "/api/v1/hosts/{}/placement-advertisement", Monolith.Optional, "Host placement advertisements and capacity versions require the standalone allocation store."),
        new("POST", "/api/v1/one-shot-jobs/capacity", Monolith.Mapped),
        new("POST", "/api/v1/one-shot-jobs/claim", Monolith.Mapped),
        new("POST", "/api/v1/one-shot-jobs/complete", Monolith.Mapped),
        new("POST", "/api/v1/one-shot-jobs/usage", Monolith.Optional, "The one-shot usage receipt requires the standalone model-call ledger and one-shot authority."),
        new("GET", "/api/v1/projects/{}/tasks/{}/attempts", Monolith.Optional, "Host-owned permit recovery reads the standalone fenced attempt timeline."),
        new("POST", "/api/v1/review-packages/attempts/{}/lease/renew", Monolith.Mapped),
        new("POST", "/api/v1/review-packages/attempts/{}/report", Monolith.Mapped),
        new("POST", "/api/v1/runners/{}/model-calls/codex", Monolith.Optional, "The versioned model-call ingestion routes require Task Server attribution and delivery receipts."),
        new("POST", "/api/v1/runners/{}/model-calls/review-codex", Monolith.Optional, "The versioned model-call ingestion routes require Task Server attribution and delivery receipts."),
        new("POST", "/api/v1/runners/{}/review-package-claims", Monolith.Mapped),
    ];

    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "host-routes-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Every_host_route_is_classified_for_the_monolith()
    {
        var called = HostRouteTemplates();
        var classified = Classified.Select(route => route.Template).ToHashSet(StringComparer.Ordinal);

        var unclassified = called.Where(template => !classified.Contains(template)).ToList();
        Assert.True(unclassified.Count == 0,
            "Host routes without a monolith classification (add each to Classified in this test, and map a runner scope "
            + "in AccessSecurityMiddleware or give a reason for an optional route):\n  " + string.Join("\n  ", unclassified));
        var stale = classified.Where(template => !called.Contains(template)).Order(StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0, "Classified routes the host no longer calls:\n  " + string.Join("\n  ", stale));
        // One template may have a row per method, but each method of a template has one row.
        var rows = Classified.SelectMany(route => route.Methods.Split(','), (route, method) => (method, route.Template)).ToList();
        Assert.Equal(rows.Count, rows.Distinct().Count());
    }

    [Fact]
    public async Task Each_host_route_answers_the_host_or_says_it_is_not_mapped()
    {
        await using var factory = Factory();
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var probe = factory.Services.GetRequiredService<EndpointProbe>();
        // Holds a scope no host route needs: a scoped route refuses it before any handler runs.
        var unscoped = Enroll(store, "host-route-unscoped", [RunnerScopes.Deploy]);
        // The host's own scopes, for routes no endpoint here can answer.
        var host = Enroll(store, "host-route-host", null);
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        var problems = new List<string>();
        foreach (var route in Classified)
        foreach (var method in route.Methods.Split(','))
        foreach (var template in ConcreteTemplates(route.Template))
        {
            var label = $"{method} {template} ({route.Monolith})";
            switch (route.Monolith)
            {
                case Monolith.RunnerScope:
                {
                    var answer = await SendAsync(http, probe, method, SamplePath(template, unscoped.Id), unscoped.Secret);
                    if (answer.Endpoint is null)
                        problems.Add($"{label}: the monolith maps no endpoint");
                    else if ((answer.Status, answer.Error) != (403, "runner-scope-denied"))
                        problems.Add($"{label}: a runner without the scope got {answer.Status} {answer.Error}, not 403 runner-scope-denied");
                    break;
                }
                case Monolith.Optional:
                {
                    Assert.False(string.IsNullOrWhiteSpace(route.Reason), label);
                    var path = SamplePath(template, host.Id);
                    var answer = await SendAsync(http, probe, method, path, host.Secret);
                    if (answer.Endpoint is not null)
                        problems.Add($"{label}: the monolith maps {answer.Endpoint}; classify it RunnerScope");
                    // 405 when the monolith maps the path for another method only.
                    else if (answer.Status != 405
                             && (answer.Status != 404 || answer.Error is not (null or RouteAbsenceContract.ErrorCode)))
                        problems.Add($"{label}: the host got {answer.Status} {answer.Error}, not 404 or 405");
                    var anonymous = await SendAsync(http, probe, method, path, null);
                    if (anonymous.Status != 401)
                        problems.Add($"{label}: an anonymous caller got {anonymous.Status}, not 401");
                    break;
                }
                case Monolith.Mapped:
                {
                    var answer = await SendAsync(http, probe, method, SamplePath(template, host.Id), null);
                    if (answer.Endpoint is null)
                        problems.Add($"{label}: the monolith maps no endpoint");
                    break;
                }
                case Monolith.External:
                    Assert.False(string.IsNullOrWhiteSpace(route.Reason), label);
                    break;
                case Monolith.Anonymous:
                {
                    var answer = await SendAsync(http, probe, method, SamplePath(template, host.Id), null);
                    if (answer.Endpoint is null || answer.Status is 401 or 403 or 404)
                        problems.Add($"{label}: an anonymous caller got {answer.Status} {answer.Error}");
                    break;
                }
                case Monolith.RunnerSelfRead:
                {
                    var answer = await SendAsync(http, probe, method, SamplePath(template, unscoped.Id), unscoped.Secret);
                    if (answer.Endpoint is null || answer.Status is 401 or 403)
                        problems.Add($"{label}: the runner got {answer.Status} {answer.Error} for its own identity");
                    break;
                }
                case Monolith.LocalProfileOnly:
                {
                    var answer = await SendAsync(http, probe, method, SamplePath(template, host.Id), host.Secret);
                    if (answer.Endpoint is null || (answer.Status, answer.Error) != (404, "registration-disabled"))
                        problems.Add($"{label}: the host got {answer.Status} {answer.Error}, not 404 registration-disabled");
                    break;
                }
            }
        }

        Assert.True(problems.Count == 0, "Host routes the networked monolith answers wrongly:\n  " + string.Join("\n  ", problems));
    }

    /// <summary>
    /// The route templates the host sources build: each URL literal, joined
    /// with the literals and expressions concatenated to it. An interpolation
    /// hole or a non-literal operand becomes <c>{}</c>; a query is dropped.
    /// </summary>
    internal static IReadOnlySet<string> HostRouteTemplates()
    {
        var templates = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Sources())
        {
            var source = File.ReadAllText(file);
            // Helpers such as SourceFactsRoot(id) => $"/api/v1/source-facts/{id}" are route prefixes.
            var helpers = HelperPrefix.Matches(source)
                .ToDictionary(match => match.Groups["name"].Value, match => match);
            foreach (Match literal in UrlLiteral.Matches(source))
            {
                // The deploy command passes the OTLP base URL to the deployed workload.
                if (literal.Groups["url"].Value == "api/telemetry/otlp") continue;
                if (helpers.Values.Any(helper => helper.Groups["url"].Index == literal.Groups["url"].Index)) continue;
                templates.Add(Normalize(literal.Groups["url"].Value + Concatenated(source, literal.Index + literal.Length)));
            }
            foreach (var (name, helper) in helpers)
            {
                var callPattern = helper.Groups["parameters"].Success ? $@"\b{name}\([^()]*\)" : $@"\b{name}\b";
                var prefix = helper.Groups["url"].Value + Concatenated(source, helper.Index + helper.Length);
                foreach (Match call in Regex.Matches(source, callPattern))
                {
                    if (call.Index == helper.Groups["name"].Index) continue;
                    templates.Add(Normalize(prefix + Concatenated(source, call.Index + call.Length)));
                }
            }
        }
        templates.UnionWith([
            RunnerEnrollmentRequestProtocol.StartPath,
            RunnerEnrollmentRequestProtocol.StatusPath,
            RunnerEnrollmentRequestProtocol.RedeemPath,
            RunnerCredentialRenewalProtocol.Path,
            SshDeployCredentials.IssuePath,
            HostedAppIdentityProtocol.IssuePath,
        ]);
        return templates;
    }

    private static readonly Regex UrlLiteral = new(@"\$?@?""(?<url>(?:/?api/|/healthz)[^""]*)""");
    private static readonly Regex HelperPrefix = new(@"(?<name>\w+)(?<parameters>\([^()]*\))?\s*=>\s*\$?""(?<url>/?api/[^""]*)""");
    private static readonly Regex StringOperand = new(@"\G\s*\+\s*\$?@?""(?<text>[^""]*)""");
    private static readonly Regex ExpressionOperand = new(@"\G\s*\+\s*(?<expression>[\w.]+(?:\([^()]*(?:\([^()]*\)[^()]*)*\))?)");

    /// <summary>The <c>+ operand</c> chain after <paramref name="index"/>.</summary>
    private static string Concatenated(string source, int index)
    {
        var tail = new System.Text.StringBuilder();
        while (true)
        {
            if (StringOperand.Match(source, index) is { Success: true } text)
            {
                tail.Append(text.Groups["text"].Value);
                index = text.Index + text.Length;
            }
            else if (ExpressionOperand.Match(source, index) is { Success: true } expression)
            {
                tail.Append("{}");
                index = expression.Index + expression.Length;
            }
            else
                return tail.ToString();
        }
    }

    private static string Normalize(string url)
    {
        var template = Regex.Replace(url, @"\{[^{}]*\}", "{}");
        var query = template.IndexOf('?');
        if (query >= 0) template = template[..query];
        return template.StartsWith('/') ? template : "/" + template;
    }

    private static IEnumerable<string> ConcreteTemplates(string template) => template switch
    {
        "/api/v1/runs/{}/credentials/{}" => new[] { "capability", "exchange", "renew", "revoke", "deletion" }
            .Select(operation => "/api/v1/runs/{}/credentials/" + operation),
        "/api/v1/runners/{}/git-setups/{}/{}" => [
            "/api/v1/runners/{}/git-setups/{}/configured",
            "/api/v1/runners/{}/git-setups/{}/proof",
        ],
        _ => [template],
    };

    private static string SamplePath(string template, string runnerId) => template.Replace("{}", runnerId);

    private sealed record Answer(int Status, string? Error, string? Endpoint);

    private static async Task<Answer> SendAsync(HttpClient http, EndpointProbe probe, string method, string path, string? bearer)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
        if (method is "POST" or "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        probe.Last = null;
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        string? error = null;
        if (body.StartsWith('{'))
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var code) && code.ValueKind == JsonValueKind.String)
                error = code.GetString();
        }
        var endpoint = probe.Last is { } matched && !RoutePermissionCatalog.IsMethodRejection(matched)
            ? matched.DisplayName : null;
        return new Answer((int)response.StatusCode, error, endpoint);
    }

    private static (string Id, string Secret) Enroll(AccessSecurityStore store, string name, IReadOnlyList<string>? scopes)
    {
        var enrolled = store.EnrollRunner(store.CreateEnrollment(new RunnerEnrollmentRequest(name, scopes, null, null)).Code);
        return (enrolled.Runner.Id, enrolled.Secret);
    }

    private WebApplicationFactory<Program> Factory()
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = SecurityProfiles.Networked,
                ["AllowedHosts"] = "studio.test",
            }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<EndpointProbe>();
                services.AddSingleton<IStartupFilter, EndpointProbeStartupFilter>();
            });
        });

    /// <summary>The endpoint routing selected for the last request; routing leaves it on the context.</summary>
    private sealed class EndpointProbe
    {
        public volatile Endpoint? Last;
    }

    private sealed class EndpointProbeStartupFilter(EndpointProbe probe) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                await nextMiddleware(context);
                probe.Last = context.GetEndpoint();
            });
            next(app);
        };
    }

    private static string RepoRoot([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory })
        {
            var current = start;
            while (!string.IsNullOrEmpty(current))
            {
                if (File.Exists(Path.Combine(current, "agent-taskboard.sln"))) return current;
                current = Path.GetDirectoryName(current);
            }
        }
        throw new InvalidOperationException("Repository root with agent-taskboard.sln not found.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
    }
}
