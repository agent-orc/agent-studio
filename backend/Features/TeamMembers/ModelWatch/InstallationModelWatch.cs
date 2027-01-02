using AgentStudio.Cli;
using AgentStudio.Magazine;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record ModelWatchCoverage(int Providers, int ReleaseFeeds, int Hosts, int CurrentHosts,
    int Routes, int UnpricedModels, bool HostInventoryRead);

public sealed record ModelWatchFinding(string Id, string Kind, string Subject, string? Previous, string? Current,
    DateTime FirstObservedAtUtc, DateTime DueAtUtc, string Disposition, string Owner);

public sealed record ModelWatchObservation(
    DateTime PeriodStartUtc, string Status, string PrincipalId, string? BaselineKey,
    ModelWatchCoverage Coverage, IReadOnlyList<ModelWatchRelease> Releases,
    IReadOnlyList<ModelWatchHost> Hosts, IReadOnlyList<ModelWatchPrice> Prices,
    IReadOnlyList<ModelWatchRoute> Routes, IReadOnlyList<ModelWatchFinding> Findings)
{
    public string RouteDisposition { get; init; } = "human-decision-required";
    public IReadOnlyList<string> CoverageGaps { get; init; } = [];
}

public sealed class InstallationModelWatch(
    IConfiguration configuration, TeamMemberActivationStore activationStore, AccessSecurityStore security, TimeProvider clock,
    WorkspaceRegistry workspaces, TeamMemberSchedulingService scheduling, ModelWatchInventory inventory,
    ModelWatchSources sources, ModelMigrationCatalogRegistry migrations, MagazineStore magazine,
    TeamMemberItemStore items)
{
    internal const string ScopeId = "installation-model-watch";
    internal const string RoleId = "cost-controller";
    internal static readonly TimeSpan Period = TimeSpan.FromHours(6);
    private readonly SemaphoreSlim _sweep = new(1, 1);
    internal static TeamMemberCatalogue InstallationCatalogue(TeamMemberCatalogue catalogue)
    {
        var role = catalogue.Find(RoleId)!.Descriptor;
        var quality = catalogue.Find(InstallationMeasurements.QualityRole)!.Descriptor;
        var warden = catalogue.Find(InstallationMeasurements.OperationsRole)!.Descriptor;
        var chief = catalogue.Find(InstallationAssignments.Chief)!.Descriptor;
        return new TeamMemberCatalogue([role with
        {
            Revision = "2026.12.3", Places = [TeamMemberPlaces.Installation],
            Charter = "Observe installation model routes, CLI releases and historical prices. Record evidence and propose changes.",
            Scope = new TeamMemberScopeV1(["*"], ["model.watch", "team-members.budget"]),
            Attributes = role.Attributes with { Autonomy = TeamMemberAutonomy.Propose },
            Operations = [OperatorOperationIds.Observe, OperatorOperationIds.TeamMemberItemPublish,
                OperatorOperationIds.TeamMemberReportPublish, OperatorOperationIds.TeamMemberProposalDraft],
            Budget = role.Budget with { TokensPerWeek = 180_000 },
        }, quality with
        {
            Revision = "2026.12.3", Places = [TeamMemberPlaces.Installation],
            Charter = "Observe installation integration tips, test reliability and guards. Draft diagnostic research.",
            Scope = new TeamMemberScopeV1(["*"], ["integration.verification", "tests.flaky", "tests.guards"]),
            Attributes = quality.Attributes with { Autonomy = TeamMemberAutonomy.Propose },
            Operations = [OperatorOperationIds.Observe, OperatorOperationIds.TeamMemberReportPublish,
                OperatorOperationIds.TeamMemberProposalDraft],
            Budget = quality.Budget with { TokensPerWeek = 100_000 },
        }, warden with
        {
            Revision = "2026.12.3", Places = [TeamMemberPlaces.Installation],
            Charter = "Observe installation host, security and backup evidence. Hand off conditions to their owners.",
            Scope = new TeamMemberScopeV1(["*"], ["operations.hosts", "operations.security", "operations.backups"]),
            Operations = [OperatorOperationIds.Observe, OperatorOperationIds.TeamMemberReportPublish],
            Budget = warden.Budget with { TokensPerWeek = 100_000 },
        }, chief with
        {
            Revision = "2026.12.3", Places = [TeamMemberPlaces.Installation],
            Charter = "Observe installation decisions and publication evidence.",
            Scope = new TeamMemberScopeV1(["*"], ["decisions.journal", "magazine.issues"]),
            Operations = [OperatorOperationIds.Observe, OperatorOperationIds.TeamMemberReportPublish],
            Budget = chief.Budget with { TokensPerWeek = 80_000 },
        }], fromPolicy: true);
    }

    internal void RequireInstallationStore()
    {
        if (string.IsNullOrWhiteSpace(configuration["TaskRepository"]) || workspaces.Find(ScopeId) is not null)
            throw new SecurityOperationException(409, "model-watch-scope-unavailable",
                "The installation model watch needs an available installation state store.");
    }

    internal TeamMemberActivationV1 Activate(HumanPrincipal owner, string role = RoleId)
    {
        RequireInstallationStore();
        return activationStore.Activate(ScopeId, role, new TeamMemberActivateRequest(), owner);
    }

    internal TeamMemberActivationV1 Stop(HumanPrincipal owner, string role = RoleId)
        => activationStore.Deactivate(ScopeId, role, new TeamMemberChangeRequest(), owner);

    internal TeamMemberActivationV1 Pause(HumanPrincipal owner, string role)
        => activationStore.Pause(ScopeId, role, new TeamMemberChangeRequest(), owner);

    internal TeamMemberActivationV1 Resume(HumanPrincipal owner, string role)
        => activationStore.Resume(ScopeId, role, new TeamMemberChangeRequest(), owner);

    internal object TeamReceipt()
    {
        var activation = CurrentActivation();
        var rows = Receipts().OrderBy(row => row.WindowEndUtc).ToArray();
        var latest = rows.LastOrDefault();
        var now = clock.GetUtcNow().UtcDateTime;
        var currentWeek = WeekStart(now);
        var current = rows.Where(row => row.CreatedAtUtc >= currentWeek).ToArray();
        var previous = rows.Where(row => row.CreatedAtUtc >= WeekStart(currentWeek.AddSeconds(-1))
            && row.CreatedAtUtc < currentWeek).ToArray();
        var currentTriage = Triage(current);
        var previousTriage = Triage(previous);
        var trailing = rows.Where(row => row.CreatedAtUtc >= now.AddDays(-7)).ToArray();
        return new
        {
            role = RoleId,
            scope = "installation",
            duty = "model-watch",
            authority = activation is { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
                && security.ModelWatchPrincipal() is not null ? "shadow" : "inactive",
            activationRevision = activation?.ActivationRevision,
            nextDueUtc = activation is { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
                ? WindowEnd(now) + Period : (DateTime?)null,
            baseline = rows.FirstOrDefault()?.Key,
            proposals = items.List(ScopeId),
            budget = new
            {
                trailingDays = 7,
                installation = new { tokens = 460_000, usd = 17m },
                teamMember = new { tokens = 180_000, usd = 6m },
                duty = new { tokens = 100_000, usd = 3.50m },
                occurrence = new { tokens = 25_000, usd = 1m },
                spentTokens = trailing.Sum(row => row.Tokens),
                spentUsd = trailing.Sum(row => row.CostUsd),
                reservedTokens = 0,
                reservedUsd = 0m,
            },
            latest,
            magazineSlug = latest is not null && magazine.Get(MagazineScope.Installation, Slug(latest)) is not null
                ? Slug(latest) : null,
            goals = new
            {
                triage = new { targetPercent = 95, currentTriage.Percent, currentTriage.Count,
                    trendPp = currentTriage.Percent - previousTriage.Percent, periodStartUtc = currentWeek },
                unexplainedRoutes = new { target = 0, value = (int?)null, trend = (int?)null },
            },
        };
    }

    internal async Task SweepAsync(DateTime now, CancellationToken ct)
    {
        if (!await _sweep.WaitAsync(0, ct)) return;
        try
        {
            var activation = CurrentActivation();
            var principal = security.ModelWatchPrincipal();
            if (workspaces.Find(ScopeId) is not null || principal is null
                || activation is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow }) return;
            var rows = Receipts().Where(row => activation.OwnsRecord(row.TeamMemberId, row.InstanceId))
                .OrderBy(row => row.WindowEndUtc).ToArray();
            var latest = rows.LastOrDefault();
            if (latest is not null) PublishIfActive(latest, principal, activation.ActivationRevision);
            var periodEnd = WindowEnd(now);
            if (periodEnd <= activation.ActivatedAt || latest?.WindowEndUtc >= periodEnd) return;

            var routes = inventory.Read();
            var allRoutes = routes.SelectMany(route => new[] { route.Configured, route.Primary, route.Effective }
                    .OfType<SelectionRoute>().Concat(route.Fallbacks)).ToArray();
            var providers = allRoutes
                .Select(route => route.CliType)
                .Concat(configuration.GetSection("ModelWatch:Providers").Get<string[]>() ?? [])
                .Where(CliTypes.IsValid).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(provider => provider.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray();
            var releaseTask = Task.WhenAll(providers.Select(provider => sources.ReleaseAsync(provider, ct)));
            var hostTask = sources.HostsAsync(providers, ct);
            await Task.WhenAll(releaseTask, hostTask);
            var releases = await releaseTask;
            var (hostInventoryRead, hosts) = await hostTask;
            var observed = clock.GetUtcNow().UtcDateTime;
            var models = allRoutes.Where(route => route.Model is not null).Select(route =>
                    (Provider: route.CliType, Model: ModelMetadataRegistry.NormalizeId(route.Model!)))
                .Concat(hosts.Where(host => host.State == "ready").SelectMany(host =>
                    host.AdvertisedModels.Select(model => (Provider: host.Provider, Model: model))))
                .Select(pair => (Provider: pair.Provider.ToLowerInvariant(), pair.Model))
                .Distinct().OrderBy(pair => pair.Provider, StringComparer.Ordinal).ThenBy(pair => pair.Model, StringComparer.Ordinal);
            var prices = models.Select(pair => sources.Price(pair.Provider, pair.Model, observed)).ToArray();
            var coverage = new ModelWatchCoverage(providers.Length, releases.Count(row => row.Status == "observed"),
                hosts.Select(host => host.Host).Distinct().Count(),
                hosts.Where(host => host.State == "ready").Select(host => host.Host).Distinct().Count(),
                routes.Count, prices.Count(row => row.Status != "catalogue"), hostInventoryRead);
            var findings = Compare(migrations.Catalog, rows, releases, routes, prices, observed);

            // The only writer of a scheduled observation checks activation again after the remote reads.
            var receipt = activationStore.WithSnapshot(ScopeId, snapshot =>
            {
                var current = snapshot.TeamMembers.Single(entry => entry.Id == RoleId).Activation;
                if (current is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
                    || current.ActivationRevision != activation.ActivationRevision
                    || security.ModelWatchPrincipal() != principal) return null;
                return scheduling.RecordModelWatch(activation, periodEnd, observed,
                    new(periodEnd - Period, "partial", principal, rows.FirstOrDefault()?.Key,
                        coverage, releases, hosts, prices, routes, findings)
                    {
                        CoverageGaps = ["provider-price-feeds", "generated-card-rule-inventory",
                            "paired-qualification", "canary-rehearsal"],
                    });
            });
            if (receipt is not null) PublishIfActive(receipt, principal, activation.ActivationRevision);
        }
        finally { _sweep.Release(); }
    }

    internal static ModelWatchFinding[] Compare(ModelMigrationCatalogDocument catalogue,
        IReadOnlyList<TeamMemberOccurrenceReceipt> rows,
        IReadOnlyList<ModelWatchRelease> releases, IReadOnlyList<ModelWatchRoute> routes,
        IReadOnlyList<ModelWatchPrice> prices, DateTime observed)
    {
        var findings = new List<ModelWatchFinding>();
        var previousReleases = rows.Reverse().SelectMany(row => row.ModelWatch!.Releases)
            .Where(release => release.Status == "observed").DistinctBy(release => release.Provider)
            .ToDictionary(release => release.Provider, StringComparer.Ordinal);
        foreach (var release in releases.Where(release => release.Status == "observed"))
        {
            if (previousReleases.TryGetValue(release.Provider, out var prior) && prior.Version != release.Version)
                findings.Add(NewFinding($"release/{release.Provider}/{release.Version}", "cli-release", release.Provider,
                    prior.Version, release.Version, observed, "Review host compatibility", "CLI operations"));
        }

        var priorPrices = rows.Reverse().SelectMany(row => row.ModelWatch!.Prices)
            .Where(price => price.Status == "catalogue").DistinctBy(price => (price.Provider, price.Model))
            .ToDictionary(price => (price.Provider, price.Model));
        foreach (var price in prices.Where(price => price.Status == "catalogue"))
        {
            if (priorPrices.TryGetValue((price.Provider, price.Model), out var prior) && prior.Price != price.Price)
                findings.Add(NewFinding($"price/{price.Provider}/{price.Model}/{price.Price!.ValidFrom:O}",
                    "catalogue-price", price.Model, prior.Price?.Source, price.Price.Source, observed,
                    "Confirm provider pricing before proposing adoption", "Cost controller"));
        }

        var byModel = catalogue.Migrations.ToLookup(migration => migration.From, StringComparer.OrdinalIgnoreCase);
        var recent = rows.LastOrDefault()?.ModelWatch?.Findings.ToDictionary(finding => finding.Id, StringComparer.Ordinal);
        foreach (var route in routes)
        foreach (var model in new[] { route.Configured?.Model, route.Primary?.Model }.Concat(route.Fallbacks.Select(fallback => fallback.Model))
                     .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (byModel[model].FirstOrDefault() is not { } migration) continue;
            var id = $"drift/{route.Id}/{model}/{migration.To}";
            var previous = recent?.GetValueOrDefault(id);
            var owner = route.Pinned ? "Card owner" : route.Project is not null ? "Project routing owner" : "Installation routing owner";
            findings.Add(previous ?? NewFinding(id, "route-drift", route.Id, model, migration.To, observed,
                "Review the configured route and its resolver constraints", owner));
        }
        return findings.DistinctBy(finding => finding.Id, StringComparer.Ordinal).ToArray();
    }

    private static ModelWatchFinding NewFinding(string id, string kind, string subject, string? previous,
        string? current, DateTime observed, string disposition, string owner)
        => new(id, kind, subject, previous, current, observed, observed.AddHours(24), disposition, owner);

    private void PublishIfActive(TeamMemberOccurrenceReceipt receipt, string principal, int revision)
        => activationStore.WithSnapshot(ScopeId, snapshot =>
        {
            var activation = snapshot.TeamMembers.Single(entry => entry.Id == RoleId).Activation;
            if (activation is { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
                && activation.ActivationRevision == revision && security.ModelWatchPrincipal() == principal)
                Publish(receipt, activation.Allowance.ProposalsPerWeek);
            return 0;
        });

    private void Publish(TeamMemberOccurrenceReceipt receipt, int proposalLimit)
    {
        var slug = Slug(receipt);
        var observation = receipt.ModelWatch!;
        PublishProposals(receipt, observation, proposalLimit);
        if (magazine.Get(MagazineScope.Installation, slug) is not null) return;
        var coverage = observation.Coverage;
        var body = $"""
            The Cost controller observed the installation at {receipt.CreatedAtUtc:O} in shadow.

            - CLI feeds read: {coverage.ReleaseFeeds}/{coverage.Providers}.
            - Hosts with a current ready CLI advertisement: {coverage.CurrentHosts}/{coverage.Hosts}.
            - Configured and preview route rows: {coverage.Routes}.
            - Models with unknown or unconfirmed prices: {coverage.UnpricedModels}.
            - Findings with a proposed disposition: {observation.Findings.Count}.

            The occurrence used no metered model. Provider price verification and candidate qualification remain open. The watch applied zero settings changes.
            """;
        magazine.Upsert(MagazineScope.Installation, slug,
            new("Installation model watch", "Coverage and proposed routing actions from the Cost controller.",
                body, "report", "Cost controller", [new("dossier", "docs/global-personas/index.html")],
                receipt.TeamMemberId, RoleId), observation.PrincipalId, expectedRevision: 0);
    }

    private void PublishProposals(TeamMemberOccurrenceReceipt receipt, ModelWatchObservation observation, int proposalLimit)
    {
        var existing = items.List(ScopeId);
        var known = existing.Select(item => item.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var used = existing.Count(item => item.CreatedAtUtc >= receipt.CreatedAtUtc.AddDays(-7));
        var routes = observation.Routes.ToLookup(route => route.Id, StringComparer.Ordinal);
        foreach (var finding in observation.Findings.Where(finding => finding.FirstObservedAtUtc == receipt.CreatedAtUtc))
        {
            if (used >= proposalLimit) break;
            var route = routes[finding.Subject].FirstOrDefault();
            // Keep project settings and pins with their own routing owner.
            var codeOwned = route is { Project: null, Source: var source }
                && source.StartsWith("qualification", StringComparison.Ordinal);
            if (finding.Kind != "cli-release" && !codeOwned) continue;
            var fingerprint = $"model-watch:{finding.Id}";
            var draft = new TeamMemberItemDraftV1(TeamMemberItemKinds.Proposal, "Review model routing evidence",
                $"{finding.Disposition}. {finding.Owner} should review {finding.Subject} by {finding.DueAtUtc:O}.",
                null, [new(receipt.Key, Measured: true)], 40, 30, 1, fingerprint, finding.DueAtUtc,
                DossierSection: "model-evidence");
            if (known.Add(TeamMemberFingerprint.Compute(draft)))
            {
                items.Upsert(ScopeId, receipt.TeamMemberId, RoleId, receipt.Key, draft, 0, receipt.CreatedAtUtc);
                used++;
            }
        }
    }

    internal IReadOnlyList<TeamMemberEntryV1> Roster() => activationStore.List(ScopeId).TeamMembers;

    internal AssignmentTeamMember[] AssignmentRoster() => Roster()
        .Select(entry => new AssignmentTeamMember(entry.Id, entry.Title, entry.Descriptor.Scope.Areas,
            entry.Activation?.State ?? "inactive")).ToArray();

    internal TeamMemberActivationV1? CurrentActivation(string role = RoleId)
        => activationStore.List(ScopeId).TeamMembers.Single(entry => entry.Id == role).Activation;

    internal IDisposable? TryGuardAssignmentPublication(Func<IDisposable?> acquire)
        => activationStore.TryGuardAssignmentPublication(acquire);

    internal T WithActiveDuty<T>(string role, int activationRevision, string principal, Func<TeamMemberActivationV1, T> use)
        => activationStore.WithSnapshot(ScopeId, snapshot =>
        {
            var current = snapshot.TeamMembers.Single(entry => entry.Id == role).Activation;
            return current is { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
                && current.SameTerms(activationRevision)
                && security.InstallationTeamMemberPrincipal(role) == principal ? use(current) : default!;
        });

    private IReadOnlyList<TeamMemberOccurrenceReceipt> Receipts()
        => scheduling.Receipts(ScopeId).Where(row => row.ModelWatch is not null).ToArray();

    internal static DateTime WindowEnd(DateTime utc) => utc.Date.AddHours(6 * (utc.Hour / 6));

    internal static string Slug(TeamMemberOccurrenceReceipt receipt) =>
        FormattableString.Invariant($"model-watch-{receipt.WindowEndUtc:yyyyMMdd-HH}-r{receipt.ActivationRevision}");

    private static DateTime WeekStart(DateTime utc)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var date = TimeZoneInfo.ConvertTimeFromUtc(utc, zone).Date;
        return TimeZoneInfo.ConvertTimeToUtc(date.AddDays(-(((int)date.DayOfWeek + 6) % 7)), zone);
    }

    internal static (int Count, double? Percent) Triage(IReadOnlyList<TeamMemberOccurrenceReceipt> rows)
    {
        var changes = rows.SelectMany(row => row.ModelWatch!.Findings.Select(finding => (row, finding)))
            .Where(pair => pair.finding.Kind == "cli-release")
            .GroupBy(pair => pair.finding.Id, StringComparer.Ordinal)
            .Select(group => group.OrderBy(pair => pair.row.CreatedAtUtc).First()).ToArray();
        return (changes.Length, changes.Length == 0 ? null : 100d *
            changes.Count(pair => pair.row.CreatedAtUtc <= pair.finding.DueAtUtc) / changes.Length);
    }
}
