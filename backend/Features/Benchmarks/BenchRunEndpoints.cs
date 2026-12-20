namespace AgentStudio.Benchmarks;

internal static class BenchRunEndpoints
{
    internal static void MapBenchRunEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/bench/runs")
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.WorkspaceOperate);
        group.MapPost("", Create).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        group.MapGet("", (BenchRunStore store) => Results.Ok(store.List()));
        group.MapGet("/{id:guid}", (Guid id, BenchRunStore store) =>
            store.Read(id) is { } run ? Results.Ok(run) : Results.NotFound(new { error = "bench-run-not-found" }));
    }

    private static async Task<IResult> Create(CreateBenchRunRequest request, HttpContext context,
        BenchRunService runs, CancellationToken ct)
    {
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal actor)
            return Results.Json(new { error = "bench-owner-or-operator-required" }, statusCode: 403);
        string? approvedBy = null;
        if (context.Items.ContainsKey(AccessSecurityMiddleware.ServiceAccountPrincipalItem))
        {
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal
                    { Origin: ServiceAccountOrigins.ApiToken or ServiceAccountOrigins.OperatorAgent }
                || context.Items[AccessSecurityMiddleware.OperatorPolicyItem] is not OperatorPolicyDecision
                    { Admitted: true, ApprovedBy: { } ownerId, ApprovalId: { } approval,
                        Operation.Id: OperatorOperationIds.TeamMemberChangeRequest }
                || context.Items[AccessSecurityMiddleware.OperatorApprovalItem] as string != approval)
                return Results.Json(new { error = "owner-approval-required" }, statusCode: 403);
            approvedBy = ownerId;
        }
        try
        {
            var run = await runs.CreateAsync(request, actor, ct, approvedBy);
            return Results.Created($"/api/bench/runs/{run.Id}", run);
        }
        catch (SecurityOperationException error)
        {
            return Results.Json(new { error = error.Code, message = error.Message }, statusCode: error.Status);
        }
    }
}

internal static class BenchRunRegistration
{
    internal static void AddBenchRuns(this IServiceCollection registrations, bool publicDemoExecutionProfile, StartupServiceRegistrationOrder order)
    {
        registrations.AddSingleton<BenchRunStore>();
        registrations.AddSingleton<BenchKitReader>();
        registrations.AddSingleton<BenchRunService>();
        registrations.AddSingleton<BenchLimitEnforcer>();
        registrations.AddSingleton<BenchPhaseService>();
        registrations.AddSingleton<IBenchPhaseEffects, BenchPhaseEffects>();
        registrations.AddSingleton<BenchBrowser>();
        registrations.AddSingleton<BenchIncidentCommit>();
        if (!publicDemoExecutionProfile) order.Add(1447, () => registrations.AddHostedService<BenchLimitWorker>());
    }
}
