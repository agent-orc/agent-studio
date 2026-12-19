using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;

namespace AgentStudio.Bench;

internal sealed partial class BenchRunService(BenchRunStore store, BenchKitReader kits, TeamTemplateCatalog teams,
    ProjectCreationService creation, ProjectRegistry projects, WorkspaceRegistry workspaces,
    AccessSecurityStore security, IConfiguration configuration, ProjectSettingsService settings,
    AgentStudio.Runner.TaskRunnerService runners, TimeProvider clock, ILogger<BenchRunService> logger)
{
    private readonly ConcurrentDictionary<Guid, byte> _creating = new();

    internal bool IsCreating(Guid id) => _creating.ContainsKey(id);

    internal async Task<IResult> StartAsync(CreateBenchRunRequest request, HttpContext context, CancellationToken ct)
    {
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal actor)
            throw new SecurityOperationException(403, "bench-operator-required", "Sign in as a workspace Owner or Operator.");
        security.RequireBenchmarkOperator(actor.User.Id);

        Validate(request);
        if (!store.IsConfigured)
            throw new SecurityOperationException(503, "bench-storage-unavailable", "Configure the task repository first.");
        var workspace = configuration["Bench:WorkspaceId"] ?? DefaultWorkspace.Id;
        if (workspaces.Find(workspace) is null)
            throw Invalid("The configured benchmark workspace is unavailable.");
        var owner = configuration["Bench:RepositoryOwner"]
            ?? configuration.GetSection("ProjectOnboarding:AllowedOwners").GetChildren().Select(item => item.Value).FirstOrDefault();
        var id = Guid.NewGuid();
        var name = $"bench-{id:N}";
        var repository = new CreateRepositoryRequest(owner ?? "", name, "private", request.TemplateRepository);
        if (ProjectRepositoryTemplates.Validate(repository) is { } error) throw Invalid(error);

        // These reads and checks precede every durable effect of run creation.
        await kits.VerifyAsync(request.Kit, ct);
        teams.ValidateBenchmarkVariant(request.Variant);

        var run = new BenchRun(id, request.Kit, request.TemplateRepository, request.Variant, request.BudgetTokens,
            request.TimeLimitHours, name, BenchRunStates.Created, clock.GetUtcNow());
        _creating.TryAdd(id, 0);
        try
        {
            store.Save(run);
            var outcome = await creation.CreateAsync(new RegistryCreateProjectRequest
            {
                WorkspaceId = workspace,
                DisplayName = name,
                ShortCode = "B" + id.ToString("N")[..5].ToUpperInvariant(),
                CreateRepository = repository,
                ExecutionRunner = configuration["Bench:ExecutionRunner"],
            }, context, ct, benchmark: true);
            if (outcome is not IValueHttpResult { Value: ProjectSummary project }
                || outcome is not IStatusCodeHttpResult { StatusCode: 201 })
            {
                Fail(run, "Project provisioning failed.");
                return outcome;
            }
            run = run with { ProjectId = project.Id };
            store.Save(run);
            var publication = teams.PlaceBenchmark(workspace, project.Id, id, request.Variant, actor);
            if (publication.Version is null || publication.Issues.Any(TeamDefinitionValidator.IsError))
                throw new SecurityOperationException(409, "bench-team-placement-failed", "The benchmark team could not be placed.");

            run = run with { State = BenchRunStates.Running, StartedAt = clock.GetUtcNow() };
            store.Save(run);
            // Networked installs need a configured remote runner. Local installs
            // use their normal local pickup policy.
            if (configuration["Bench:ExecutionRunner"] is { Length: > 0 } || !SecurityProfiles.IsNetworked(configuration))
            {
                settings.SetExecutionSettings(name, PickupModes.Auto, null);
                runners.RequestModeChange(name, PickupModes.ToRunnerMode(PickupModes.Auto), "benchmark start");
            }
            return Results.Created($"/api/bench/runs/{id:D}", run);
        }
        catch (Exception ex)
        {
            Fail(run, ex is SecurityOperationException ? ex.Message : "Benchmark setup did not complete.");
            logger.LogWarning("Benchmark {RunId} setup failed ({FailureType})", id, ex.GetType().Name);
            throw;
        }
        finally
        {
            _creating.TryRemove(id, out _);
        }
    }

    private void Fail(BenchRun run, string reason)
    {
        var project = projects.List().FirstOrDefault(row => row.DisplayName == run.ProjectName);
        store.Save(run with { State = BenchRunStates.Failed, EndedAt = clock.GetUtcNow(),
            Failure = reason, ProjectId = project?.Id });
        if (project is not null)
        {
            settings.SetExecutionSettings(project.DisplayName, PickupModes.Paused, null);
            runners.RequestModeChange(project.DisplayName, PickupModes.ToRunnerMode(PickupModes.Paused), "benchmark setup failed");
        }
    }

    private static void Validate(CreateBenchRunRequest? request)
    {
        if (request?.Kit is not { } kit || request.Variant is not { } variant
            || string.IsNullOrWhiteSpace(kit.Repository)
            || kit.Ref is null || !RefPattern().IsMatch(kit.Ref) || kit.Ref.Contains("..", StringComparison.Ordinal)
            || kit.Version is null || !VersionPattern().IsMatch(kit.Version) || kit.Version is "." or ".."
            || kit.Checksum is not { Length: 64 } || !kit.Checksum.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(variant.Id) || string.IsNullOrWhiteSpace(variant.TeamTemplateId)
            || variant.TeamTemplateVersion < 1 || variant.Members is null
            || request.BudgetTokens <= 0 || !double.IsFinite(request.TimeLimitHours) || request.TimeLimitHours <= 0)
            throw Invalid("Provide the kit, variant, positive token budget and positive time limit in hours.");
        foreach (var member in variant.Members.Values)
        {
            if (member is null || !CliTypes.IsValid(member.Cli) || CliTypes.Normalize(member.Cli) != member.Cli
                || string.IsNullOrWhiteSpace(member.Model) || !ModelMetadataRegistry.IsCompatibleWithCli(member.Cli, member.Model)
                || member.Level is not ("low" or "medium" or "high" or "xhigh")
                || !ModelMetadataRegistry.ThinkingLevelsFor(member.Cli, member.Model).Contains(member.Level)
                || member.Skills is null)
                throw Invalid("Every variant member needs a CLI, model, thinking level and skills array.");
            var errors = new List<string>();
            RoleSkillValidator.Validate(member.Skills, errors);
            if (errors.Count > 0) throw Invalid(errors[0]);
        }
    }

    private static SecurityOperationException Invalid(string message) => new(400, "invalid-bench-run", message);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,254}\z")]
    private static partial Regex RefPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z")]
    private static partial Regex VersionPattern();
}
