using System.Text.RegularExpressions;
using AgentStudio.Diagnostics;
using AgentStudio.Operations.Contracts;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Inventory of the operator operation catalogue (security model SM-4). Every
/// operation has exactly one tier; every mapped route an operator session can
/// reach resolves to one tier or to a refusal, never to two rules; no rule
/// points at a route that no longer exists; and every typed host operation is
/// catalogued. A new operator-reachable write without a deliberate rule is
/// refused at runtime, and a rule that overlaps or goes stale fails here.
/// </summary>
[Trait("Category", "Guard")]
public sealed class OperatorOperationCatalogInventoryTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "operator-catalogue-" + Guid.NewGuid().ToString("N"));

    /// <summary>The Dossier's tier table (AGT-3353), seeded into the catalogue.</summary>
    public static TheoryData<string, OperatorTier> Seed => new()
    {
        { OperatorOperationIds.ToolUseRead, OperatorTier.T0 },
        { OperatorOperationIds.Observe, OperatorTier.T0 },
        { OperatorOperationIds.RouteRequestPreview, OperatorTier.T0 },
        { OperatorOperationIds.RouteRequestApply, OperatorTier.T2 },
        { OperatorOperationIds.HostInspect, OperatorTier.T0 },
        { "steering.evidence.read", OperatorTier.T1 },
        { "steering.finding.publish", OperatorTier.T1 },
        { "steering.card.create", OperatorTier.T1 },
        { "steering.card.steer", OperatorTier.T1 },
        { OperatorOperationIds.CardRequeue, OperatorTier.T1 },
        { OperatorOperationIds.CardSteer, OperatorTier.T1 },
        { OperatorOperationIds.CardAttention, OperatorTier.T1 },
        { OperatorOperationIds.CardArchive, OperatorTier.T1 },
        { OperatorOperationIds.CardAccept, OperatorTier.T1 },
        { OperatorOperationIds.CardAcceptance, OperatorTier.T1 },
        { OperatorOperationIds.CardRoute, OperatorTier.T1 },
        { OperatorOperationIds.CardExclusive, OperatorTier.T1 },
        { OperatorOperationIds.CardImprovement, OperatorTier.T1 },
        { OperatorOperationIds.CardPromptAppend, OperatorTier.T1 },
        { OperatorOperationIds.StepRouteSet, OperatorTier.T1 },
        { OperatorOperationIds.ProviderPreferenceSet, OperatorTier.T1 },
        { OperatorOperationIds.DistributionApply, OperatorTier.T1 },
        { OperatorOperationIds.DistributionEscalate, OperatorTier.T2 },
        { OperatorOperationIds.GoalChange, OperatorTier.T1 },
        { OperatorOperationIds.GoalPursue, OperatorTier.T1 },
        { OperatorOperationIds.GoalDraft, OperatorTier.T1 },
        { OperatorOperationIds.CardPlan, OperatorTier.T1 },
        { OperatorOperationIds.DesignRuleChange, OperatorTier.T1 },
        { OperatorOperationIds.DesignReviewUi, OperatorTier.T1 },
        { OperatorOperationIds.AttentionDismiss, OperatorTier.T1 },
        { OperatorOperationIds.OperatorArtifactRetry, OperatorTier.T1 },
        { OperatorOperationIds.OperatorLogAppend, OperatorTier.T1 },
        { OperatorOperationIds.DossierCreate, OperatorTier.T1 },
        { OperatorOperationIds.DossierPublish, OperatorTier.T1 },
        { OperatorOperationIds.DossierSet, OperatorTier.T1 },
        { OperatorOperationIds.DossierMove, OperatorTier.T1 },
        { OperatorOperationIds.DossierDecision, OperatorTier.T1 },
        { OperatorOperationIds.MilestonePropose, OperatorTier.T1 },
        { OperatorOperationIds.MilestoneDecide, OperatorTier.T1 },
        { OperatorOperationIds.MilestoneSeen, OperatorTier.T1 },
        { OperatorOperationIds.MilestoneCourseCorrect, OperatorTier.T1 },
        { OperatorOperationIds.ServiceRestart, OperatorTier.T1 },
        { OperatorOperationIds.HostDrain, OperatorTier.T1 },
        { OperatorOperationIds.HostResume, OperatorTier.T1 },
        { OperatorOperationIds.HostLogsCollect, OperatorTier.T0 },
        { OperatorOperationIds.HostConfigurationApply, OperatorTier.T1 },
        { OperatorOperationIds.HostCertificateIssue, OperatorTier.T1 },
        { OperatorOperationIds.HostCertificateRevoke, OperatorTier.T1 },
        { OperatorOperationIds.GateRerun, OperatorTier.T1 },
        { OperatorOperationIds.StageDeploy, OperatorTier.T1 },
        { OperatorOperationIds.DeployRecord, OperatorTier.T1 },
        { OperatorOperationIds.ProductionPromote, OperatorTier.T1 },
        { OperatorOperationIds.HostedGitCreate, OperatorTier.T1 },
        { "project.testing.set", OperatorTier.T2 },
        { OperatorOperationIds.RunnerCapacityTrial, OperatorTier.T2 },
        { OperatorOperationIds.SecretsChange, OperatorTier.T2 },
        { OperatorOperationIds.ExposureChange, OperatorTier.T2 },
        { OperatorOperationIds.DataDelete, OperatorTier.T2 },
        { OperatorOperationIds.HistoryRewrite, OperatorTier.T2 },
        { OperatorOperationIds.GateBypass, OperatorTier.T2 },
        { OperatorOperationIds.CardAcceptOverride, OperatorTier.T2 },
        { OperatorOperationIds.CardArchiveOverride, OperatorTier.T2 },
        { OperatorOperationIds.KeysRotate, OperatorTier.T2 },
        { OperatorOperationIds.HostEnrollment, OperatorTier.T2 },
        { OperatorOperationIds.AccessChange, OperatorTier.T2 },
        { OperatorOperationIds.GrantChange, OperatorTier.T2 },
        { OperatorOperationIds.CatalogueChange, OperatorTier.T2 },
        { OperatorOperationIds.DeployBlockerOverride, OperatorTier.T2 },
        { OperatorOperationIds.PostMergeStopLift, OperatorTier.T2 },
        { OperatorOperationIds.CardObject, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberChangeRequest, OperatorTier.T2 },
        { OperatorOperationIds.TeamMemberItemPublish, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberReportPublish, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberProposalDraft, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberDecisionRequest, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberProposalAccept, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberImportanceAdjust, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberBudgetRebalance, OperatorTier.T1 },
        { OperatorOperationIds.TeamMemberPause, OperatorTier.T1 },
    };

    [Fact]
    public void No_elevated_class_names_a_hard_refused_operation_or_route()
    {
        Assert.Equal(3, ElevatedActionClasses.All.Select(entry => entry.Id).Distinct().Count());
        foreach (var actionClass in ElevatedActionClasses.All)
        foreach (var id in actionClass.Operations)
        {
            Assert.NotNull(OperatorOperationCatalog.Find(id));
            Assert.DoesNotContain(id, OperatorHardRefusals.Operations);
            var rules = OperatorOperationCatalog.Routes.Where(rule => OperatorOperationCatalog.PossibleOperations(rule).Contains(id));
            Assert.NotEmpty(rules);
            Assert.All(rules, rule =>
            {
                Assert.DoesNotContain("/api/auth/", rule.Pattern, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("/api/v1/", rule.Pattern, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("secrets", rule.Pattern, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("audit", rule.Pattern, StringComparison.OrdinalIgnoreCase);
            });
        }
        using var factory = Factory(null);
        foreach (var endpoint in Routes(factory.Services))
        foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
        {
            var permission = RoutePermissionCatalog.Resolve(endpoint, method);
            if (permission is null || !AccessSecurityMiddleware.OperatorDeniedPermission(permission.Permission)) continue;
            var route = RoutePermissionCatalog.Normalize(endpoint.RoutePattern);
            var rule = OperatorOperationCatalog.ResolveWrite(method, route);
            if (rule is null) continue;
            var operations = OperatorOperationCatalog.PossibleOperations(rule);
            Assert.DoesNotContain(ElevatedActionClasses.All, actionClass => actionClass.Operations.Any(operations.Contains));
        }
        Assert.Equal(OperatorTier.T2, OperatorOperationCatalog.Find(OperatorOperationIds.CatalogueChange)!.Tier);
    }

    [Theory]
    [MemberData(nameof(Seed))]
    public void The_tier_table_is_seeded_with_one_tier_per_operation(string id, OperatorTier tier)
    {
        var operation = Assert.Single(OperatorOperationCatalog.Operations, candidate => candidate.Id == id);
        Assert.Equal(tier, operation.Tier);
        Assert.Contains(operation.ScopeKind, OperatorScopeKinds.All);
    }

    [Fact]
    public void Every_operation_and_rule_is_known_and_unique()
    {
        Assert.Equal(OperatorOperationCatalog.Operations.Count,
            OperatorOperationCatalog.Operations.Select(operation => operation.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Seed.Count, OperatorOperationCatalog.Operations.Count);
        foreach (var rule in OperatorOperationCatalog.Routes)
        foreach (var id in OperatorOperationCatalog.PossibleOperations(rule))
            Assert.True(OperatorOperationCatalog.Find(id) is not null, $"{rule.Methods} {rule.Pattern} names unknown '{id}'.");
        // Reads are observe; a write rule never catalogues a read method.
        Assert.DoesNotContain(OperatorOperationCatalog.Routes, rule => rule.Methods is "GET" or "HEAD" or "OPTIONS" or "R" or "*");
    }

    /// <summary>
    /// ES-2: a card move resolves by its target lane and its override flags.
    /// An override acceptance and an archive override are their own T2
    /// operations; a plain move into Completed is the acceptance the
    /// completion check admits only with green evidence (AGT-4747), other
    /// moves into a delivered lane stay a gate bypass, and a plain move into
    /// Archive is the routine T1 archive (AGT-4743).
    /// </summary>
    [Theory]
    [InlineData(TaskStates.Ready, false, false, OperatorOperationIds.CardRequeue)]
    [InlineData(TaskStates.Ready, true, true, OperatorOperationIds.CardRequeue)]
    [InlineData(TaskStates.HumanReview, false, false, OperatorOperationIds.GateBypass)]
    [InlineData(TaskStates.HumanReview, true, false, OperatorOperationIds.GateBypass)]
    [InlineData(TaskStates.Completed, false, false, OperatorOperationIds.CardAccept)]
    [InlineData(TaskStates.Completed, false, true, OperatorOperationIds.GateBypass)]
    [InlineData(TaskStates.Completed, true, false, OperatorOperationIds.CardAcceptOverride)]
    [InlineData(TaskStates.Archive, false, true, OperatorOperationIds.CardArchiveOverride)]
    [InlineData(TaskStates.Archive, false, false, OperatorOperationIds.CardArchive)]
    [InlineData(TaskStates.Archive, true, false, null)]
    public void A_card_move_resolves_by_lane_and_override(string lane, bool operatorOverride, bool archiveOverride, string? expected)
    {
        var rule = OperatorOperationCatalog.ResolveWrite("POST", "/api/tasks/{}/move")!;
        var operation = OperatorOperationCatalog.Refine(rule,
            new OperatorRequestFacts(TargetLane: lane, OperatorOverride: operatorOverride, ArchiveOverride: archiveOverride));
        Assert.Equal(expected, operation?.Id);
        if (operation is not null && OperatorOperationIds.CardOverride.Contains(operation.Id))
            Assert.Equal((OperatorTier.T2, OperatorScopeKinds.Project), (operation.Tier, operation.ScopeKind));
    }

    [Fact]
    public void Every_typed_host_operation_is_catalogued()
    {
        foreach (var definition in OperationCatalogue.All)
            Assert.True(OperatorOperationCatalog.ForTypedOperation(definition.Id) is not null,
                $"Typed operation '{definition.Id}' has no catalogue entry and tier.");
        Assert.Equal(OperatorTier.T0, OperatorOperationCatalog.ForTypedOperation(OperationCatalogue.HostInspect.Id)!.Tier);
        Assert.Equal(OperatorTier.T1, OperatorOperationCatalog.ForTypedOperation(OperationCatalogue.ServiceRestart.Id)!.Tier);
    }

    [Fact]
    public void No_routine_operation_reaches_git_history_or_a_protected_branch()
    {
        // D3: the operator agent has no direct push; a change reaches a
        // protected branch as a card through the gate.
        Assert.DoesNotContain(OperatorOperationCatalog.Routes, rule =>
            OperatorOperationCatalog.PossibleOperations(rule).Any(id => OperatorOperationCatalog.Find(id)!.Tier != OperatorTier.T2)
            && (rule.Pattern.Contains("/git", StringComparison.OrdinalIgnoreCase)
                || rule.Pattern.Contains("push", StringComparison.OrdinalIgnoreCase)
                || rule.Pattern.Contains("merge", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Every_operator_reachable_route_resolves_to_exactly_one_tier_or_a_refusal_and_no_rule_is_stale()
    {
        var matched = new HashSet<OperatorOperationCatalog.RouteRule>();
        var overlapping = new List<string>();
        var untiered = new List<string>();
        foreach (var taskServer in new string?[] { null, "http://127.0.0.1:5071" })
        {
            using var factory = Factory(taskServer);
            foreach (var endpoint in Routes(factory.Services))
            foreach (var method in RoutePermissionCatalog.Methods(endpoint))
            {
                var pattern = RoutePermissionCatalog.Normalize(endpoint.RoutePattern);
                var route = $"{method} {endpoint.RoutePattern.RawText}";
                var rules = OperatorOperationCatalog.MatchingWrites(method, pattern);
                matched.UnionWith(rules);
                if (rules.Count > 1)
                {
                    overlapping.Add($"{route} -> {string.Join(", ", rules.Select(rule => rule.Pattern))}");
                    continue;
                }
                if (!OperatorReachable(endpoint, method)) continue;
                var tiers = IsRead(method)
                    ? [OperatorOperationCatalog.Find(OperatorOperationIds.Observe)!.Tier]
                    : rules.SelectMany(OperatorOperationCatalog.PossibleOperations)
                        .Select(id => OperatorOperationCatalog.Find(id)?.Tier).ToList();
                if (tiers.Any(tier => tier is null)) untiered.Add(route);
            }
        }

        Assert.True(overlapping.Count == 0,
            "Routes matched by more than one operator catalogue rule (one route, one tier):\n  "
            + string.Join("\n  ", overlapping.Distinct().Order(StringComparer.Ordinal)));
        Assert.True(untiered.Count == 0,
            "Operator-reachable routes without a tier:\n  " + string.Join("\n  ", untiered.Distinct().Order(StringComparer.Ordinal)));
        var stale = OperatorOperationCatalog.Routes.Where(rule => !matched.Contains(rule))
            .Select(rule => $"{rule.Methods} {rule.Pattern}").ToList();
        Assert.True(stale.Count == 0,
            "Operator catalogue rules that match no mapped route (renamed or removed route):\n  " + string.Join("\n  ", stale));
    }

    [Fact]
    public void Design_decisions_catalogue_records_the_paths_trigger_and_outcomes()
    {
        var ruleChange = OperatorOperationCatalog.Find(OperatorOperationIds.DesignRuleChange)!.TeamDecision!;
        Assert.Equal(["docs/quality/design/**"], ruleChange.Paths);
        Assert.Null(ruleChange.Trigger);
        Assert.Equal([new("accept"), new("changes-required")], ruleChange.Outcomes);

        var uiReview = OperatorOperationCatalog.Find(OperatorOperationIds.DesignReviewUi)!.TeamDecision!;
        Assert.Empty(uiReview.Paths);
        Assert.Equal("visual-review verdict `concerns` citing a DR id", uiReview.Trigger);
        Assert.Equal([new("accept"), new("changes-required"), new("waive", RequiresRuleIdAndReason: true)], uiReview.Outcomes);
    }

    [Fact]
    public void Every_t1_operation_has_a_route_or_a_typed_request()
    {
        var routed = OperatorOperationCatalog.Routes.SelectMany(OperatorOperationCatalog.PossibleOperations).ToHashSet(StringComparer.Ordinal);
        var typed = OperatorOperationCatalog.TypedOperations.Values.ToHashSet(StringComparer.Ordinal);
        var familyRequests = OperatorFamilyCatalog.Families.Select(family => family.OperationId).ToHashSet(StringComparer.Ordinal);
        foreach (var operation in OperatorOperationCatalog.Operations.Where(operation => operation.Tier == OperatorTier.T1))
            Assert.True(routed.Contains(operation.Id) || typed.Contains(operation.Id) || familyRequests.Contains(operation.Id)
                || OperatorOperationCatalog.ScopedTeamMemberOperations.Contains(operation.Id), $"T1 '{operation.Id}' has no route or typed operation.");
    }

    /// <summary>
    /// Writes of studio-op without an operation. A new command does not belong
    /// here: give its route an operation, or an operator session is refused.
    /// </summary>
    private static readonly IReadOnlyList<string> StudioOpWritesWithoutOperation =
    [
        // No operation needed: sign-in, the session itself, and a POST that only reads.
        "POST /api/auth/operator-session/batches",
        "POST /api/auth/operator-session/renew",
        "POST /api/auth/operator-sign-in",
        "POST /api/auth/operator-sign-in/poll",
        "POST /api/operator/deploy/plan",
        // Only a person confirms with a second factor (AGT-5464): `member create --code` runs in the Owner's session.
        "POST /api/auth/step-up",
        // Missing when this guard was added (AGT-5509); an operator session is refused.
        "DELETE /api/operator/watcher/lease/{}",
        "DELETE /api/tasks/{}/dispatch-rejection",
        "POST /api/operator/deploy/integration-switch-window",
        "POST /api/operator/watcher/lease",
        "POST /api/operator/watcher/lease/{}/heartbeat",
        "POST /api/projects/{}/batch-gate/members/{}/eject",
        "POST /api/projects/{}/goals",
        "POST /api/projects/{}/goals/{}/continue-as-guardrail",
        "POST /api/tasks",
        "POST /api/tasks/reorder",
        "POST /api/tasks/{}/stop",
        "PUT /api/clients/{}/runner-capacity",
        "PUT /api/magazine/{}/{}",
        "PUT /api/projects/{}/goals/{}",
        "PUT /api/projects/{}/goals/{}/governance",
        "PUT /api/tasks/{}/cli-type",
        "PUT /api/tasks/{}/files/{}",
        "PUT /api/tasks/{}/model",
        "PUT /api/tasks/{}/references",
        "PUT /api/tasks/{}/short-version",
        "PUT /api/tasks/{}/summary",
        "PUT /api/tasks/{}/title",
    ];

    /// <summary>AGT-5509: a studio-op command an operator session may not use must be a decision, not an omission.</summary>
    [Fact]
    public void Every_route_a_studio_op_command_writes_to_has_an_operation()
    {
        using var factory = Factory(null);
        var resolver = factory.Services.GetRequiredService<RouteTemplateResolver>();
        var sources = Directory.GetFiles(Path.Combine(RepositoryRoot.Find(), "tools", "studio-op", "src"), "*.mjs");
        var literal = sources.SelectMany(file => LiteralWrites(File.ReadAllText(file))).ToList();
        Assert.Contains(("DELETE", $"/api/tasks/{SampleId}/improvement"), literal);

        var missing = WritesWithoutOperation(resolver, RouteUsageMarks.StudioOpRoutes.Concat(literal));
        var added = missing.Except(StudioOpWritesWithoutOperation).ToList();
        Assert.True(added.Count == 0,
            "studio-op writes to routes without an operation in OperatorOperationCatalog:\n  " + string.Join("\n  ", added));
        var stale = StudioOpWritesWithoutOperation.Except(missing).ToList();
        Assert.True(stale.Count == 0,
            "Exceptions that studio-op no longer writes to, or that have an operation now:\n  " + string.Join("\n  ", stale));
    }

    [Fact]
    public void A_studio_op_write_without_an_operation_is_found()
    {
        using var factory = Factory(null);
        const string source = """
            await cardWrite(ctx, made.key, options.project, 'PUT', '/tags', { tags });
            await cardWrite(ctx, key, options.project, 'PUT', '/improvement', { lossKey });
            await ctx.client.request('POST', `/api/projects/${enc(project)}/pause${target.search}`, { body });
            await ctx.client.request('GET', `/api/tasks/${enc(key)}`);
            """;
        Assert.Equal(["POST /api/projects/{}/pause (no route)", "PUT /api/tasks/{}/tags"],
            WritesWithoutOperation(factory.Services.GetRequiredService<RouteTemplateResolver>(), LiteralWrites(source)));
    }

    /// <summary>Stands for an id in a path; a GUID satisfies every route constraint it meets.</summary>
    private const string SampleId = "00000000-0000-0000-0000-000000000001";

    /// <summary>
    /// The writes a studio-op source names in the call itself. Calls that build
    /// their path elsewhere are covered by <see cref="RouteUsageMarks.StudioOpRoutes"/>.
    /// </summary>
    private static IEnumerable<(string Method, string Path)> LiteralWrites(string source)
    {
        foreach (Match match in Regex.Matches(source, @"\bcardWrite\([^']*'(POST|PUT|PATCH|DELETE)',\s*'(/[^']+)'"))
            yield return (match.Groups[1].Value, $"/api/tasks/{SampleId}{match.Groups[2].Value}");
        foreach (Match match in Regex.Matches(source, @"\.(?:request|send)\('(POST|PUT|PATCH|DELETE)',\s*(['`])(/api/.*?)\2"))
            // A segment placeholder is an id; one behind a segment is a query suffix.
            yield return (match.Groups[1].Value,
                Regex.Replace(Regex.Replace(match.Groups[3].Value, @"(?<=/)\$\{[^}]*\}", SampleId), @"\$\{[^}]*\}", ""));
    }

    private static IReadOnlyList<string> WritesWithoutOperation(RouteTemplateResolver resolver, IEnumerable<(string Method, string Path)> routes)
        => routes.Where(route => !IsRead(route.Method))
            .Select(route => (route.Method, Template: resolver.Resolve(route.Method, route.Path), route.Path))
            .Select(route => (route.Method, Known: route.Template is not null, Pattern: route.Template is null
                ? route.Path.Replace(SampleId, "{}", StringComparison.Ordinal)
                : RoutePermissionCatalog.Normalize(RoutePatternFactory.Parse(route.Template))))
            .Where(route => !route.Known || OperatorOperationCatalog.ResolveWrite(route.Method, route.Pattern) is null)
            .Select(route => $"{route.Method} {route.Pattern}{(route.Known ? "" : " (no route)")}")
            .Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// A route an operator session gets past authentication and the
    /// structural floors on: a declared permission other than anonymous,
    /// own-session, or runner service, outside event streams.
    /// </summary>
    private static bool OperatorReachable(RouteEndpoint endpoint, string method)
    {
        var required = RoutePermissionCatalog.Resolve(endpoint, method);
        return required is not null
               && required.Permission is not (IamPermissions.Anonymous or IamPermissions.SelfSession or IamPermissions.RunnerService)
               && endpoint.RoutePattern.RawText?.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase) != true;
    }

    private static bool IsRead(string method)
        => method is "GET" or "HEAD" or "OPTIONS";

    private WebApplicationFactory<Program> Factory(string? taskServer)
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = SecurityProfiles.Networked,
                ["AllowedHosts"] = "*",
                ["TaskServer:BaseUrl"] = taskServer,
            }));
        });
        _ = factory.Server;
        return factory;
    }

    private static IReadOnlyList<RouteEndpoint> Routes(IServiceProvider services)
        => services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Distinct()
            .ToList();

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
    }
}
