using AgentStudio.Projects.HostedGit;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Benchmarks;

internal sealed class BenchRunService(BenchRunStore store, BenchKitReader kitReader, ProjectCreationService creation,
    TeamTemplateCatalog templates, WorkspaceRegistry workspaces, ProjectRegistry projects, AccessSecurityStore security,
    HostedGitRepository hostedRepositories,
    IConfiguration configuration, TimeProvider clock, BenchLimitEnforcer limits, BenchPhaseService phases, ProjectSettingsService settings, BenchUsageReader usageReader, ILogger<BenchRunService> logger)
{
    // A long repository build must not delay enforcement for another run.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _creating = new();
    private readonly SemaphoreSlim _sweepGate = new(1, 1);
    private readonly Dictionary<Guid, (Task Task, CancellationTokenSource Cancellation)> _phaseJobs = [];

    internal async Task<BenchRun> CreateAsync(CreateBenchRunRequest request, HumanPrincipal actor, CancellationToken ct, string? approvedBy = null)
    {
        Validate(request);
        if (!store.Available) throw Refuse(503, "bench-store-unavailable", "Configure the task repository first.");

        var templateRef = new TeamTemplateRef(request.Variant.TeamTemplateId, request.Variant.TeamTemplateVersion);
        var template = templates.ResolveBenchmarkTemplate(templateRef);
        if (!request.Variant.Members.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(template.Shape.Members.Select(member => member.Id)))
            throw Refuse(400, "invalid-bench-members", "Supply settings for every member slot of the team template.");

        var workspaceId = configuration["Bench:WorkspaceId"] ?? DefaultWorkspace.Id;
        if (workspaces.Find(workspaceId) is null)
            throw Refuse(400, "bench-workspace-unavailable", "Configure an existing benchmark workspace.");
        var repositoryHost = configuration["Bench:RepositoryHost"] ?? "studio";
        var repositoryOwner = configuration["Bench:RepositoryOwner"]
            ?? configuration.GetSection("ProjectOnboarding:AllowedOwners").GetChildren().Select(item => item.Value).FirstOrDefault();
        var id = Guid.NewGuid();
        var name = $"bench-{id:N}";
        var repository = new CreateRepositoryRequest(repositoryOwner ?? "", name, "private", request.TemplateRepository, repositoryHost);
        if (ProjectRepositoryTemplates.Validate(repository) is { } validation)
            throw Refuse(400, "invalid-bench-repository", validation);
        if (repositoryHost == "studio" && !hostedRepositories.Configured)
            throw Refuse(503, "bench-hosted-repository-unavailable", HostedGitRepository.ConfigurationError);

        var domain = configuration["ReleaseChecks:BaseDomain"];
        var studioHost = configuration["ReleaseChecks:StudioHostname"];
        if (domain is null || studioHost is null || !AgentStudio.Projects.RunTargetHostingDeclaration.Domain().IsMatch(domain)
            || !AgentStudio.Projects.RunTargetHostingDeclaration.Domain().IsMatch(studioHost)
            || !studioHost.EndsWith('.' + domain, StringComparison.Ordinal))
            throw Refuse(400, "bench-domain-unavailable", "Configure the benchmark base domain and Studio hostname.");
        if (request.TimeLimitHours >= (DateTimeOffset.MaxValue - clock.GetUtcNow() - TimeSpan.FromDays(7)).TotalHours)
            throw Refuse(400, "invalid-bench-limits", "The time limit and usage reader retention must fit the supported date range.");
        var sponsor = Authorize(actor, approvedBy);
        _creating.TryAdd(id, 0);
        try
        {
            var variant = request.Variant with { Members = request.Variant.Members.ToDictionary(pair => pair.Key,
                pair => pair.Value with { Role = template.Shape.Members.Single(member => member.Id == pair.Key).RoleId, InstanceId = null }) };
            var run = new BenchRun(id, request.Kit, "",
                request.TemplateRepository, variant, request.BudgetTokens, request.TimeLimitHours, name,
                BenchRunStates.Created, clock.GetUtcNow(), RequestedBy: actor.User.Id,
                Phases: [], Interventions: [], BaseDomain: domain)
            { UsageReaderSponsorId = sponsor.Id, StudioHostname = studioHost };
            // Journal the run before the first provisioning effect. An interrupted setup is visible and recoverable.
            store.Write(run);
            try
            {
                var verified = await kitReader.ReadAsync(request.Kit, ct);
                BenchProbe.Validate(verified.Files);
                store.WriteKit(run.Id, verified);
                run = run with { Kit = request.Kit with { Checksum = verified.Checksum }, KitCommit = verified.Commit,
                    Phases = BenchPhasePolicy.Create(), Brief = verified.Files["brief.md"] };
                store.Write(run);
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
                    variant.Members, sponsor.Id);
                if (published.Version is null || published.Issues.Any(TeamDefinitionValidator.IsError))
                    throw Refuse(422, "bench-team-placement-failed", "Studio could not place the benchmark team.");

                var memberIds = templates.BenchmarkMemberIds(workspaceId, project.Id, id);
                var planner = template.Shape.Rights.FirstOrDefault(right => right.DecisionKind == OperatorOperationIds.CardPlan
                    && right.Right == TeamDecisionRight.Alone && template.Shape.Members.Any(member => member.Id == right.Holder
                        && (member.RoleId == "product-manager" || member.RoleId == "developer" && template.Shape.Members.Count == 1)));
                run = run with { Variant = variant with { Members = variant.Members.ToDictionary(pair => pair.Key,
                    pair => pair.Value with { InstanceId = memberIds[pair.Key] }) },
                    InitialPlanner = planner is null ? null : memberIds[planner.Holder] };
                store.Write(run);
                settings.SetRunTargetDomainSuffixes(project.DisplayName, BenchPhasePolicy.Create()
                    .Select(phase => $"{name}-{phase.Version}.{domain}").Append($"{name}.{domain}").ToArray());
                var started = clock.GetUtcNow();
                run = run with { State = BenchRunStates.Running, StartedAt = started };
                if (run.InitialPlanner is not null)
                    run = run with { Phases = run.Phases!.Select(phase => phase.Id == "P1"
                        ? phase with { State = "running", Triggered = true, StartedAt = started, RoundStartedAt = started }
                        : phase).ToArray() };
                await usageReader.IssueAsync(run, ct);
                limits.Start(project.DisplayName);
                store.Write(run);
                return run;
            }
            catch (SecurityOperationException error) when (error.Code == "kit-checksum-mismatch")
            {
                run = run with { State = BenchRunStates.Failed, Failure = error.Code, EndedAt = clock.GetUtcNow(),
                    Interventions = [new(clock.GetUtcNow(), "benchmark-harness", error.Code)] };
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
                            run = store.Update(run.Id, current => current.State == BenchRunStates.Running
                                ? current with { PendingLimit = reached, LimitReachedAt = now } : null) ?? store.Read(run.Id)!;
                        }
                        if (run.PendingLimit is not null || run.State != BenchRunStates.Running)
                            CancelPhase(run.Id);
                        if (limits.Apply(run) && run.PendingLimit is { } pending)
                            store.Update(run.Id, current => current with { State = pending, EndedAt = current.LimitReachedAt,
                                PendingLimit = null, LimitReachedAt = null });
                        else if (run.State == BenchRunStates.Running && run.PendingLimit is null && run.Phases is { Count: > 0 })
                            SchedulePhase(run, ct);
                        else if (run.State is BenchRunStates.Finished or BenchRunStates.Failed && run.ProjectId is not null)
                            limits.Pause(run.ProjectName);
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

    private void SchedulePhase(BenchRun run, CancellationToken ct)
    {
        if (_phaseJobs.TryGetValue(run.Id, out var existing))
        {
            if (!existing.Task.IsCompleted) return;
            existing.Cancellation.Dispose();
            _phaseJobs.Remove(run.Id);
        }
        if (store.Read(run.Id) is not { State: BenchRunStates.Running, PendingLimit: null } current) return;
        run = current;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = Task.Run(async () =>
        {
            try
            {
                try { await phases.AdvanceAsync(run, cancellation.Token); }
                catch (BenchPhaseFailure error) { phases.Fail(run, error.Message); }
                if (store.Read(run.Id) is { State: BenchRunStates.Finished or BenchRunStates.Failed }) limits.Pause(run.ProjectName);
            }
            catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
            { SilentCatch.Note(error, "Benchmark phase cancelled"); }
            catch (Exception error)
            {
                logger.LogWarning("Benchmark phase sweep failed for {RunId} ({FailureType})", run.Id, error.GetType().Name);
            }
        });
        _phaseJobs.Add(run.Id, (task, cancellation));
    }

    private void CancelPhase(Guid id)
    {
        if (!_phaseJobs.TryGetValue(id, out var job)) return;
        if (!job.Task.IsCompleted) job.Cancellation.Cancel();
        else
        {
            job.Cancellation.Dispose();
            _phaseJobs.Remove(id);
        }
    }

    internal async Task DrainAsync()
    {
        foreach (var job in _phaseJobs.Values) job.Cancellation.Cancel();
        await Task.WhenAll(_phaseJobs.Values.Select(job => job.Task));
        foreach (var job in _phaseJobs.Values) job.Cancellation.Dispose();
        _phaseJobs.Clear();
    }

    private void Fail(BenchRun run, string code)
    {
        usageReader.RevokeSetup(run);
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
            security.ConsumeOwnerStepUp(actor, StepUpActions.BenchRunStart, "Verify a second factor before starting a benchmark run.");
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
