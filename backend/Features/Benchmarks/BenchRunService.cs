using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Benchmarks;

internal sealed class BenchRunService(BenchRunStore store, BenchKitReader kitReader, ProjectCreationService creation,
    TeamTemplateCatalog templates, WorkspaceRegistry workspaces, ProjectRegistry projects, AccessSecurityStore security,
    IConfiguration configuration, TimeProvider clock, BenchLimitEnforcer limits, ILogger<BenchRunService> logger)
{
    // A long repository build must not delay enforcement for another run.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _creating = new();
    private readonly SemaphoreSlim _sweepGate = new(1, 1);

    internal async Task<BenchRun> CreateAsync(CreateBenchRunRequest request, HumanPrincipal actor, CancellationToken ct, string? approvedBy = null)
    {
        Validate(request);
        if (!store.Available) throw Refuse(503, "bench-store-unavailable", "Configure the task repository first.");
        var verified = await kitReader.ReadAsync(request.Kit, ct);
        if (!string.Equals(verified.Checksum, request.Kit.Checksum, StringComparison.OrdinalIgnoreCase))
            throw Refuse(400, "kit-checksum-mismatch", "The kit SHA256SUMS checksum does not match.");

        var templateRef = new TeamTemplateRef(request.Variant.TeamTemplateId, request.Variant.TeamTemplateVersion);
        var template = templates.ResolveBenchmarkTemplate(templateRef);
        if (!request.Variant.Members.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(template.Shape.Members.Select(member => member.Id)))
            throw Refuse(400, "invalid-bench-members", "Supply settings for every member slot of the team template.");

        var workspaceId = configuration["Bench:WorkspaceId"] ?? DefaultWorkspace.Id;
        if (workspaces.Find(workspaceId) is null)
            throw Refuse(400, "bench-workspace-unavailable", "Configure an existing benchmark workspace.");
        var repositoryOwner = configuration["Bench:RepositoryOwner"]
            ?? configuration.GetSection("ProjectOnboarding:AllowedOwners").GetChildren().Select(item => item.Value).FirstOrDefault();
        var id = Guid.NewGuid();
        var name = $"bench-{id:N}";
        var repository = new CreateRepositoryRequest(repositoryOwner ?? "", name, "private", request.TemplateRepository);
        if (ProjectRepositoryTemplates.Validate(repository) is { } validation)
            throw Refuse(400, "invalid-bench-repository", validation);

        var sponsor = Authorize(actor, approvedBy);
        _creating.TryAdd(id, 0);
        try
        {
            var run = new BenchRun(id, request.Kit with { Checksum = verified.Checksum }, verified.Commit,
                request.TemplateRepository, request.Variant, request.BudgetTokens, request.TimeLimitHours, name,
                BenchRunStates.Created, clock.GetUtcNow(), RequestedBy: actor.User.Id) { Brief = verified.Brief };
            // Journal the run before the first provisioning effect. An interrupted setup is visible and recoverable.
            store.Write(run);
            try
            {
                var response = await creation.CreateAsync(new RegistryCreateProjectRequest
                {
                    WorkspaceId = workspaceId,
                    DisplayName = name,
                    CreateRepository = repository,
                    ExecutionRunner = configuration["Bench:ExecutionRunner"],
                }, sponsor, ct, benchmark: true);
                if (response is not IValueHttpResult { Value: ProjectSummary project }
                    || response is not IStatusCodeHttpResult { StatusCode: 201 })
                    throw Refuse(503, "bench-project-creation-failed", "Studio could not provision the benchmark project.");

                run = run with { ProjectId = project.Id };
                store.Write(run);
                var published = templates.PlaceBenchmark(workspaceId, new(templateRef, project.Id, id), actor,
                    request.Variant.Members, sponsor.Id);
                if (published.Version is null || published.Issues.Any(TeamDefinitionValidator.IsError))
                    throw Refuse(422, "bench-team-placement-failed", "Studio could not place the benchmark team.");

                limits.Start(project.DisplayName);
                run = run with { State = BenchRunStates.Running, StartedAt = clock.GetUtcNow() };
                store.Write(run);
                return run;
            }
            catch (Exception error)
            {
                // Keep partial projects paused and name the failure in the durable run record.
                Fail(run, error is SecurityOperationException refusal ? refusal.Code : "bench-setup-failed");
                logger.LogWarning("Benchmark setup failed for {RunId} ({FailureType})", id, error.GetType().Name);
                throw;
            }
        }
        finally { _creating.TryRemove(id, out _); }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        await _sweepGate.WaitAsync(ct);
        try
        {
            foreach (var record in store.List())
            {
                ct.ThrowIfCancellationRequested();
                if (_creating.ContainsKey(record.Id) || store.Read(record.Id) is not { } run) continue;
                try
                {
                    if (run.State == BenchRunStates.Created)
                        Fail(run, "bench-setup-interrupted");
                    else
                    {
                        var now = clock.GetUtcNow();
                        if (run.PendingLimit is null && limits.Observe(run, now) is { } reached)
                        {
                            run = run with { PendingLimit = reached, LimitReachedAt = now };
                            store.Write(run);
                        }
                        if (limits.Apply(run) && run.PendingLimit is { } pending)
                            store.Write(run with { State = pending, EndedAt = run.LimitReachedAt,
                                PendingLimit = null, LimitReachedAt = null });
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Benchmark limit sweep failed for {RunId} ({FailureType})", run.Id, error.GetType().Name);
                }
            }
        }
        finally { _sweepGate.Release(); }
    }

    private void Fail(BenchRun run, string code)
    {
        var project = projects.List().FirstOrDefault(project => project.DisplayName == run.ProjectName);
        if (project is not null) limits.Pause(project.DisplayName);
        store.Write(run with { State = BenchRunStates.Failed, ProjectId = project?.Id ?? run.ProjectId,
            EndedAt = clock.GetUtcNow(), Failure = code });
    }

    private StudioUser Authorize(HumanPrincipal actor, string? approvedBy)
    {
        if (approvedBy is not null)
        {
            security.RequireTeamMemberOwner(approvedBy);
            return security.ListUsers().Single(user => user.Id == approvedBy);
        }
        if (actor.User.Role == StudioRoles.Owner)
        {
            security.ConsumeTeamMemberActivationStepUp(actor);
            return actor.User;
        }
        // Installation configuration names the Owner who sponsors operator-started
        // benchmark teams. The normal team publication path still owns the grants.
        if (actor.User.Role != StudioRoles.Operator || configuration["Bench:OperatorSponsorId"] is not { Length: > 0 } ownerId)
            throw Refuse(403, "bench-owner-authority-required", "Configure the Owner sponsor for operator-started benchmark teams.");
        security.RequireTeamMemberOwner(ownerId);
        return security.ListUsers().Single(user => user.Id == ownerId);
    }

    private static void Validate(CreateBenchRunRequest request)
    {
        if (request.Kit is not { } kit || string.IsNullOrWhiteSpace(kit.Repository) || string.IsNullOrWhiteSpace(kit.Ref)
            || string.IsNullOrWhiteSpace(kit.Version) || kit.Version is "." or ".."
            || kit.Version.Length > 100 || !kit.Version.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            || kit.Checksum is not { Length: 64 } || !kit.Checksum.All(Uri.IsHexDigit))
            throw Refuse(400, "invalid-kit", "Provide a repository, ref, kit version and SHA-256 checksum.");
        if (request.BudgetTokens <= 0 || !double.IsFinite(request.TimeLimitHours) || request.TimeLimitHours <= 0
            || request.TimeLimitHours > TimeSpan.MaxValue.TotalHours / 2)
            throw Refuse(400, "invalid-bench-limits", "Provide a positive token budget and time limit.");
        if (request.Variant is not { } variant || string.IsNullOrWhiteSpace(variant.Id)
            || string.IsNullOrWhiteSpace(variant.TeamTemplateId) || variant.TeamTemplateVersion < 1 || variant.Members is null)
            throw Refuse(400, "invalid-bench-variant", "Provide the variant ID, team template and member settings.");
        foreach (var member in variant.Members.Values)
        {
            if (member is null || !CliTypes.IsValid(member.Cli) || string.IsNullOrWhiteSpace(member.Model)
                || string.IsNullOrWhiteSpace(member.Level) || member.Skills is null
                || !ModelMetadataRegistry.IsCompatibleWithCli(member.Cli, member.Model)
                || ModelMetadataRegistry.ResolveThinkingLevel(member.Cli, member.Model, member.Level) != member.Level)
                throw Refuse(400, "invalid-bench-member", "Each member needs a valid CLI, model, thinking level and skills.");
            var errors = new List<string>();
            RoleSkillValidator.Validate(member.Skills, errors);
            if (errors.Count > 0) throw Refuse(400, "invalid-bench-skills", string.Join(" ", errors));
        }
    }

    private static SecurityOperationException Refuse(int status, string code, string message) => new(status, code, message);
}
