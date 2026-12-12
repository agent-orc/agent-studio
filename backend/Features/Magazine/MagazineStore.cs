using System.Text;
using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Magazine;

/// <summary>
/// The article store of the magazines (MAG-1). Every scope is one folder
/// below <c>&lt;TaskRepository&gt;/.magazine</c> (see
/// <see cref="MagazineStorePathPolicy"/>), every article one folder named by
/// its slug:
/// <code>
/// .magazine/project-PROJ-002/weekly-digest/article.json          head: revision, flags
/// .magazine/project-PROJ-002/weekly-digest/revisions/000003.json  one immutable revision
/// </code>
/// An upsert writes the next revision file first and then swaps the head, both
/// through <see cref="IAtomicJsonFileWriter"/>. A crash between the two leaves
/// an unreferenced revision file that the next upsert overwrites; a referenced
/// revision is never rewritten, so <c>scope/slug@revision</c> stays a stable
/// citation for a later issue (PT-8).
/// </summary>
public sealed class MagazineStore
{
    public const string HeadFileName = "article.json";
    public const string RevisionFolderName = "revisions";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };

    private readonly string _root;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public MagazineStore(IConfiguration configuration, TimeProvider clock, IAtomicJsonFileWriter? writer = null)
        : this(MagazineStorePathPolicy.Root(configuration), clock, writer)
    {
    }

    public MagazineStore(string root, TimeProvider clock, IAtomicJsonFileWriter? writer = null)
    {
        _root = Path.GetFullPath(root);
        _clock = clock;
        _writer = writer ?? new AtomicJsonFileWriter();
    }

    public string Root => _root;

    /// <summary>The articles of a scope without bodies: pinned first, then the latest update first.</summary>
    public IReadOnlyList<MagazineArticleSummary> List(MagazineScope scope, bool includeArchived = false)
    {
        var folder = ScopeFolder(scope);
        if (!Directory.Exists(folder)) return [];
        var heads = new List<MagazineArticleHead>();
        foreach (var articleFolder in Directory.EnumerateDirectories(folder))
        {
            var slug = Path.GetFileName(articleFolder);
            if (!MagazineLimits.SlugPattern().IsMatch(slug)) continue;
            if (ReadHead(scope, slug) is { } head && (includeArchived || head.ArchivedAt is null) &&
                (head.UsageProjects is null || File.Exists(RevisionPath(scope, slug, head.Revision)))) heads.Add(head);
        }
        return heads
            .OrderByDescending(head => head.Pinned)
            .ThenByDescending(head => head.UpdatedAt)
            .ThenBy(head => head.Slug, StringComparer.Ordinal)
            .Select(MagazineArticleSummary.From)
            .ToList();
    }

    /// <summary>
    /// Every unarchived head of a scope with all its readable revisions, oldest
    /// first, read under the store gate so an issue sees one consistent state.
    /// </summary>
    public IReadOnlyList<(MagazineArticleHead Head, IReadOnlyList<MagazineRevision> Revisions)> Snapshot(MagazineScope scope)
    {
        var folder = ScopeFolder(scope);
        var result = new List<(MagazineArticleHead, IReadOnlyList<MagazineRevision>)>();
        lock (_gate)
        {
            if (!Directory.Exists(folder)) return result;
            foreach (var articleFolder in Directory.EnumerateDirectories(folder))
            {
                var slug = Path.GetFileName(articleFolder);
                if (!MagazineLimits.SlugPattern().IsMatch(slug)) continue;
                if (ReadHead(scope, slug) is not { ArchivedAt: null, UsageProjects: null } head) continue;
                var revisions = new List<MagazineRevision>(head.Revision);
                for (var number = 1; number <= head.Revision; number++)
                    if (ReadRevision(scope, slug, number) is { } content) revisions.Add(content);
                result.Add((head, revisions));
            }
        }
        return result.OrderBy(entry => entry.Item1.Slug, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The scopes that have a folder in the store, in folder order; other folders are skipped.</summary>
    public IReadOnlyList<MagazineScope> Scopes()
    {
        if (!Directory.Exists(_root)) return [];
        var scopes = new List<MagazineScope>();
        foreach (var folder in Directory.EnumerateDirectories(_root).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(folder);
            var wire = name == MagazineScope.InstallationName ? name
                : name.StartsWith("workspace-", StringComparison.Ordinal) ? MagazineScope.WorkspacePrefix + name["workspace-".Length..]
                : name.StartsWith("project-", StringComparison.Ordinal) ? MagazineScope.ProjectPrefix + name["project-".Length..]
                : null;
            if (MagazineScope.TryParse(wire, out var scope) && scope.FolderName == name) scopes.Add(scope);
        }
        return scopes;
    }

    /// <summary>
    /// The owner-attention projection of every article of a scope that has at
    /// least one event, archived articles included so their history stays
    /// labelled. A head written before ED-11 is rebuilt from its revisions and
    /// stored once under the gate.
    /// </summary>
    public IReadOnlyList<MagazineOwnerAttentionArticle> OwnerAttention(MagazineScope scope)
    {
        var folder = ScopeFolder(scope);
        if (!Directory.Exists(folder)) return [];
        var result = new List<MagazineOwnerAttentionArticle>();
        foreach (var articleFolder in Directory.EnumerateDirectories(folder))
        {
            var slug = Path.GetFileName(articleFolder);
            if (!MagazineLimits.SlugPattern().IsMatch(slug)) continue;
            var head = ReadHead(scope, slug);
            if (head is null || head.UsageProjects is not null) continue;
            if (head.OwnerAttention is null)
            {
                lock (_gate)
                {
                    head = ReadHead(scope, slug);
                    if (head is null) continue;
                    if (head.OwnerAttention is null)
                    {
                        head = head with { OwnerAttention = RebuildOwnerAttention(scope, slug, head.Revision) };
                        try
                        {
                            _writer.WriteJson(HeadPath(scope, slug), head, Json);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            // The rebuilt projection still answers this read;
                            // the next read or revision stores it again.
                            SilentCatch.Note(exception, "MagazineStore: owner-attention backfill not stored");
                        }
                    }
                }
            }
            if (head.OwnerAttention!.Events.Count > 0)
                result.Add(new MagazineOwnerAttentionArticle(scope, slug, head.Revision, head.ArchivedAt, head.OwnerAttention));
        }
        return result;
    }

    private MagazineOwnerAttentionState RebuildOwnerAttention(MagazineScope scope, string slug, int throughRevision)
    {
        var revisions = new List<MagazineRevision>(throughRevision);
        for (var number = 1; number <= throughRevision; number++)
            if (ReadRevision(scope, slug, number) is { } content) revisions.Add(content);
        return MagazineOwnerAttention.Rebuild(scope, slug, revisions);
    }

    /// <summary>The article at its current revision, or at <paramref name="revision"/>; null when either is absent.</summary>
    public MagazineArticle? Get(MagazineScope scope, string slug, int? revision = null)
    {
        RequireSlug(slug);
        var head = ReadHead(scope, slug);
        if (head is null || head.UsageProjects is not null) return null;
        var number = revision ?? head.Revision;
        if (number < 1 || number > head.Revision) return null;
        var content = ReadRevision(scope, slug, number);
        return content is null ? null : View(head, content);
    }

    /// <summary>Every revision of an article, newest first; null when the article is absent.</summary>
    public IReadOnlyList<MagazineRevisionEntry>? History(MagazineScope scope, string slug, bool includeUsageReports = false)
    {
        RequireSlug(slug);
        var head = ReadHead(scope, slug);
        if (head is null || !includeUsageReports && head.UsageProjects is not null) return null;
        var entries = new List<MagazineRevisionEntry>(head.Revision);
        for (var number = head.Revision; number >= 1; number--)
        {
            if (ReadRevision(scope, slug, number) is not { } content) continue;
            entries.Add(new MagazineRevisionEntry(content.Revision, content.At, content.Author, content.Title,
                content.Summary, content.Kind, Encoding.UTF8.GetByteCount(content.Body)));
        }
        return entries;
    }

    /// <summary>
    /// Creates the article or appends a revision to it. An existing article
    /// needs <paramref name="expectedRevision"/>: none answers 428
    /// <c>if-match-required</c>, a stale one 409 <c>revision-conflict</c>.
    /// Returns the article and whether it was created.
    /// </summary>
    public (MagazineArticle Article, bool Created) Upsert(
        MagazineScope scope, string slug, MagazineUpsertRequest request, string principal, int? expectedRevision)
    {
        RequireSlug(slug);
        var validated = Validate(request);
        lock (_gate)
            return WriteRevision(scope, slug, ReadHead(scope, slug), validated, request, principal, expectedRevision);
    }

    internal (MagazineArticle Article, ModelCallUsageSnapshot Snapshot)? GetUsageIssue(
        MagazineScope scope, string slug, int? revision = null)
    {
        RequireSlug(slug);
        lock (_gate)
        {
            if (ReadHead(scope, slug) is not { UsageProjects: not null } head) return null;
            var number = revision ?? head.Revision;
            if (number < 1 || number > head.Revision) return null;
            var content = ReadRevision(scope, slug, number);
            return content?.UsageSnapshot is { } snapshot ? (View(head, content), snapshot) : null;
        }
    }

    internal InstallationIssue? GetInstallationIssue(string slug, int? revision = null)
    {
        if (!InstallationEdition.Reserved(slug)) return null;
        lock (_gate)
        {
            var scope = MagazineScope.Installation;
            var head = ReadHead(scope, slug);
            var number = revision ?? head?.Revision;
            return number is > 0 && number <= head?.Revision
                ? ReadRevision(scope, slug, number.Value)?.InstallationIssue : null;
        }
    }

    internal void PublishInstallationIssue(InstallationIssue issue, string teamMember, string principal)
    {
        var scope = MagazineScope.Installation;
        var slug = issue.Edition.Slug;
        lock (_gate)
        {
            var head = ReadHead(scope, slug);
            var prior = head is null ? null : ReadRevision(scope, slug, head.Revision)?.InstallationIssue;
            if (head is not null && prior is null)
                throw Invalid("magazine-slug-reserved", "A Magazine article already uses the installation issue slug.");
            if (prior is not null && JsonSerializer.Serialize(prior, Json) == JsonSerializer.Serialize(issue, Json))
                return;
            var request = issue.Render((head?.Revision ?? 0) + 1, _clock.GetUtcNow().UtcDateTime, teamMember, prior);
            WriteRevision(scope, slug, head, Validate(request), request, principal, head?.Revision,
                installationIssue: issue);
        }
    }

    internal void PublishUsageIssue(MagazineScope scope, ModelCallUsageSnapshot snapshot)
    {
        var slug = snapshot.Period.Slug;
        lock (_gate)
        {
            var head = ReadHead(scope, slug);
            if (head is { UsageProjects: null })
                throw new MagazineException(409, "model-usage-slug-occupied",
                    "An existing Magazine article uses the scheduled usage report slug.", head.Revision);
            if (head is not null && ReadRevision(scope, slug, head.Revision)?.UsageSnapshot is { } prior
                && SameUsage(prior, snapshot))
                return;

            var request = ModelCallUsageArticle.Render(scope, snapshot, (head?.Revision ?? 0) + 1);
            WriteRevision(scope, slug, head, Validate(request), request, ModelCallUsageArticle.Principal,
                head?.Revision, usageSnapshot: snapshot);
        }
    }

    // A project-wide Explorer revision also changes when updates land outside this issue.
    private static bool SameUsage(ModelCallUsageSnapshot prior, ModelCallUsageSnapshot current)
    {
        static ModelCallUsageSnapshot WithoutExplorerVersions(ModelCallUsageSnapshot snapshot) => snapshot with
        {
            Projects = snapshot.Projects.Select(project => project.Query is not { } query ? project : project with
            {
                Query = query with { Window = query.Window with
                {
                    Explorer = query.Window.Explorer! with
                    {
                        Snapshot = "",
                        DetailFromMs = Math.Max(snapshot.Period.FromMs, query.Window.Explorer!.DetailFromMs),
                    },
                } },
            }).ToArray(),
        };
        return JsonSerializer.Serialize(WithoutExplorerVersions(prior), Json)
            == JsonSerializer.Serialize(WithoutExplorerVersions(current), Json);
    }

    internal void PruneUsageIssues(MagazineScope scope, IReadOnlyDictionary<string, ModelCallReportPolicy> policies,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            var folder = ScopeFolder(scope);
            if (!Directory.Exists(folder)) return;
            foreach (var path in Directory.EnumerateDirectories(folder))
            {
                var slug = Path.GetFileName(path);
                if (!ModelCallUsagePeriod.ReservedSlug(slug)
                    || ReadHead(scope, slug) is not { UsageHistoryProjects: { } history } head) continue;
                if (head.UsageUntilMs <= now.AddDays(-365).ToUnixTimeMilliseconds())
                {
                    Directory.Delete(path, recursive: true);
                    continue;
                }
                if (!history.Any(project => policies.TryGetValue(project, out var policy) &&
                        (head.UsageFromMs < policy.ErasedBeforeMs ||
                         head.UsageUntilMs <= now.AddDays(-policy.DetailRetentionDays).ToUnixTimeMilliseconds())))
                    continue;
                foreach (var file in Directory.EnumerateFiles(Path.Combine(path, RevisionFolderName), "*.json"))
                {
                    if (Read<MagazineRevision>(file) is not { UsageSnapshot: { } snapshot } revision
                        || revision.Revision > head.Revision) continue;
                    if (snapshot.Projects.Any(project => policies.TryGetValue(project.Id, out var policy) &&
                            (ModelCallUsageReports.Expired(snapshot.Period, policy, now)
                            || ModelCallUsageReports.Erased(snapshot.Period, project.Query, policy))))
                        File.Delete(file);
                }
            }
        }
    }

    internal static void ValidateResearch(MagazineUpsertRequest request) => Validate(request);

    internal MagazinePublication? FindResearchPublication(MagazineScope scope, string slug, string deliveryId)
    {
        RequireSlug(slug);
        lock (_gate)
            return ReadHead(scope, slug)?.ResearchDeliveries.GetValueOrDefault(deliveryId);
    }

    internal (MagazinePublication Receipt, string Outcome) PublishResearch(
        MagazineScope scope, MagazineDeliverableDeclaration declaration, MagazineUpsertRequest request,
        string principal, string originId, MagazinePublication delivery)
    {
        var slug = declaration.Slug;
        RequireSlug(slug);
        var validated = Validate(request);
        lock (_gate)
        {
            var head = ReadHead(scope, slug);
            if (head?.ResearchDeliveries.GetValueOrDefault(delivery.DeliveryId) is { } existing)
                return (existing, "recovered");

            if (head?.ResearchOwner is { } owner && owner != originId)
                throw ResearchConflict("The slug belongs to a different research card.", head);
            if (declaration.MatchRevision is { } match)
            {
                var manual = head is not null && match <= head.Revision && match > 0
                    ? ReadRevision(scope, slug, match) : null;
                var source = new MagazineSource("card", delivery.TaskKey);
                if (manual is null || manual.Title != validated.Title || manual.Summary != validated.Summary
                    || manual.Kind != validated.Kind || manual.Body != validated.Body
                    || manual.Author.TeamMember != validated.TeamMember || manual.Author.TeamMemberId != request.TeamMemberId
                    || manual.Author.RoleId != request.RoleId
                    || !manual.Sources.Where(item => item != source).ToHashSet()
                        .SetEquals(validated.Sources.Where(item => item != source))
                    || manual.Items.Count > 0 && !SameItems(manual.Items, validated.Items))
                    throw ResearchConflict("The specified Magazine revision does not match the reviewed article.", head);

                if (SameItems(manual.Items, validated.Items) && manual.Sources.Contains(source))
                {
                    var receipt = delivery with { Status = "published", Revision = match };
                    _writer.WriteJson(HeadPath(scope, slug), head! with
                    {
                        ResearchOwner = originId, ResearchDeliveries = AddDelivery(head, receipt),
                    }, Json);
                    return (receipt, "matched");
                }

                return AppendResearchRevision(delivery, scope, slug, request, principal, originId, head, validated, match);
            }
            if (head is not null && head.ResearchOwner is null)
                throw ResearchConflict("The slug already exists. Specify a manual match revision to verify its contents.", head);

            return AppendResearchRevision(delivery, scope, slug, request, principal, originId, head, validated,
                declaration.ExpectedRevision);
        }
    }

    private (MagazinePublication Receipt, string Outcome) AppendResearchRevision(MagazinePublication delivery,
        MagazineScope scope, string slug, MagazineUpsertRequest request, string principal, string originId, MagazineArticleHead? head,
        ValidatedRequest validated, int? expectedRevision)
    {
        var receipt = delivery with { Status = "published", Revision = (head?.Revision ?? 0) + 1 };
        var (_, created) = WriteRevision(scope, slug, head, validated, request, principal, expectedRevision, receipt, originId);
        return (receipt, created ? "created" : "updated");
    }

    private static bool SameItems(IReadOnlyList<MagazineEditorialItem> left, IReadOnlyList<MagazineEditorialItem> right)
        => JsonSerializer.Serialize(left, Json) == JsonSerializer.Serialize(right, Json);

    private static Dictionary<string, MagazinePublication> AddDelivery(MagazineArticleHead? head, MagazinePublication receipt)
        => new(head?.ResearchDeliveries ?? new Dictionary<string, MagazinePublication>())
        {
            [receipt.DeliveryId] = receipt,
        };

    private static MagazineException ResearchConflict(string message, MagazineArticleHead? head)
        => new(StatusCodes.Status409Conflict, "magazine-research-conflict", message, head?.Revision);

    private (MagazineArticle Article, bool Created) WriteRevision(MagazineScope scope, string slug,
        MagazineArticleHead? head, ValidatedRequest validated, MagazineUpsertRequest request, string principal,
        int? expectedRevision, MagazinePublication? publication = null, string? originId = null,
        ModelCallUsageSnapshot? usageSnapshot = null, InstallationIssue? installationIssue = null)
    {
        if (scope.Kind == MagazineScopeKind.Installation && InstallationEdition.Reserved(slug) && installationIssue is null)
            throw Invalid("magazine-slug-reserved", "Dated installation issues are created by the Chief of staff.");

        if (ModelCallUsagePeriod.ReservedSlug(slug) && usageSnapshot is null && (head is null || head.UsageProjects is not null))
            throw Invalid("magazine-slug-reserved", "Dated model usage issues are created by scheduled reporting.");

        if (head is null && expectedRevision is > 0)
            throw new MagazineException(StatusCodes.Status409Conflict, "revision-conflict",
                $"The article does not exist, so revision {expectedRevision} is stale.", 0);
        if (head is not null && expectedRevision is null)
            throw new MagazineException(StatusCodes.Status428PreconditionRequired, "if-match-required",
                $"The article exists; send If-Match with its current revision {head.Revision}.", head.Revision);
        if (head is not null && expectedRevision != head.Revision)
            throw new MagazineException(StatusCodes.Status409Conflict, "revision-conflict",
                $"Revision {expectedRevision} is stale; the current revision is {head.Revision}.", head.Revision);

        if (head is null && scope.Kind == MagazineScopeKind.Workspace && DailyLeadArticle.ReservedSlug(slug)
            && principal != DailyLeadArticle.Principal)
            throw Invalid("magazine-slug-reserved", "Dated workspace daily leads are created by daily composition.");

        var now = _clock.GetUtcNow().UtcDateTime;
        var author = new MagazineAuthor(principal, validated.TeamMember,
            request.TeamMemberId?.Trim(), request.RoleId?.Trim());
        var content = new MagazineRevision
        {
            Revision = (head?.Revision ?? 0) + 1,
            At = now,
            Author = author,
            Title = validated.Title,
            Summary = validated.Summary,
            Kind = validated.Kind,
            Body = validated.Body,
            Sources = validated.Sources,
            Items = validated.Items,
            DailyContributions = validated.DailyContributions,
            Publication = publication,
            UsageSnapshot = usageSnapshot,
            InstallationIssue = installationIssue,
        };
        var next = new MagazineArticleHead
        {
            Scope = scope.ToString(),
            Slug = slug,
            Revision = content.Revision,
            CreatedAt = head?.CreatedAt ?? now,
            UpdatedAt = now,
            Title = content.Title,
            Summary = content.Summary,
            Kind = content.Kind,
            Authors = head is null || head.Authors.Contains(author) ? head?.Authors ?? [author] : [.. head.Authors, author],
            Sources = content.Sources,
            BodyBytes = validated.BodyBytes,
            LeadImportance = content.Items.FirstOrDefault()?.Importance,
            Pinned = head?.Pinned ?? false,
            ArchivedAt = head?.ArchivedAt,
            // The head swap commits the revision and its owner-attention event
            // together: a crash before it leaves neither, and a replayed
            // delivery that finds its receipt writes neither again.
            OwnerAttention = MagazineOwnerAttention.Advance(
                head is null ? null : head.OwnerAttention ?? RebuildOwnerAttention(scope, slug, head.Revision),
                scope, slug, content),
            ResearchOwner = originId ?? head?.ResearchOwner,
            UsageProjects = usageSnapshot?.Projects.Select(project => project.Id).ToArray(),
            UsageHistoryProjects = usageSnapshot?.Projects.Select(project => project.Id)
                .Concat(head?.UsageHistoryProjects ?? []).Distinct(StringComparer.Ordinal).ToArray(),
            UsageFromMs = usageSnapshot is null ? 0 : Math.Min(head?.UsageFromMs ?? long.MaxValue, usageSnapshot.Period.FromMs),
            UsageUntilMs = usageSnapshot is null ? 0 : Math.Min(head?.UsageUntilMs ?? long.MaxValue, usageSnapshot.Period.UntilMs),
            ResearchDeliveries = publication is null
                ? head?.ResearchDeliveries ?? new Dictionary<string, MagazinePublication>()
                : AddDelivery(head, publication),
        };
        _writer.WriteJson(RevisionPath(scope, slug, content.Revision), content, Json);
        _writer.WriteJson(HeadPath(scope, slug), next, Json);
        return (View(next, content), head is null);
    }

    /// <summary>Sets or clears <c>pinned</c>; a flag change appends no revision.</summary>
    public MagazineArticleSummary? SetPinned(MagazineScope scope, string slug, bool pinned)
        => ChangeHead(scope, slug, head => head with { Pinned = pinned });

    /// <summary>Archives the article now, or restores it; a flag change appends no revision.</summary>
    public MagazineArticleSummary? SetArchived(MagazineScope scope, string slug, bool archived)
        => ChangeHead(scope, slug, head => head with
        {
            ArchivedAt = archived ? head.ArchivedAt ?? _clock.GetUtcNow().UtcDateTime : null,
        });

    private MagazineArticleSummary? ChangeHead(MagazineScope scope, string slug, Func<MagazineArticleHead, MagazineArticleHead> change)
    {
        RequireSlug(slug);
        lock (_gate)
        {
            var head = ReadHead(scope, slug);
            if (head is null) return null;
            var next = change(head);
            if (next != head) _writer.WriteJson(HeadPath(scope, slug), next, Json);
            return MagazineArticleSummary.From(next);
        }
    }

    private sealed record ValidatedRequest(
        string Title, string Summary, string Body, int BodyBytes, string Kind, string? TeamMember,
        IReadOnlyList<MagazineSource> Sources, IReadOnlyList<MagazineEditorialItem> Items,
        IReadOnlyList<DailyLeadContribution> DailyContributions);

    private static ValidatedRequest Validate(MagazineUpsertRequest request)
    {
        var body = request.Body ?? "";
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        if (bodyBytes > MagazineLimits.MaxBodyBytes)
            throw BodyTooLarge(bodyBytes);
        if (body.Contains('\0'))
            throw Invalid("magazine-body-invalid", "The body must be text without NUL characters.");

        var title = request.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > MagazineLimits.MaxTitleLength || title.Contains('\n') || title.Contains('\r'))
            throw Invalid("magazine-title-invalid", $"The title is one line of 1 to {MagazineLimits.MaxTitleLength} characters.");

        var summary = (request.Summary ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (summary.Length > MagazineLimits.MaxSummaryLength)
            throw Invalid("magazine-summary-too-long", $"The summary is at most {MagazineLimits.MaxSummaryLength} characters.");
        if (summary.Contains("\n\n", StringComparison.Ordinal))
            throw Invalid("magazine-summary-paragraphs", "The summary is one short paragraph.");

        var kind = request.Kind?.Trim().ToLowerInvariant() ?? "";
        if (!MagazineLimits.Kinds.Contains(kind))
            throw Invalid("magazine-kind-invalid", $"The kind is one of {string.Join(", ", MagazineLimits.Kinds)}.");

        var teamMember = string.IsNullOrWhiteSpace(request.TeamMember) ? null : request.TeamMember.Trim();
        if (teamMember is not null && (teamMember.Length > MagazineLimits.MaxTeamMemberLength || teamMember.Contains('\n')))
            throw Invalid("magazine-team-member-invalid", $"The team member is one line of at most {MagazineLimits.MaxTeamMemberLength} characters.");

        var sources = new List<MagazineSource>();
        foreach (var source in request.Sources ?? [])
        {
            var sourceKind = source?.Kind?.Trim().ToLowerInvariant() ?? "";
            var reference = source?.Ref?.Trim() ?? "";
            if (!MagazineLimits.SourceKinds.Contains(sourceKind) || reference.Length == 0
                || reference.Length > MagazineLimits.MaxSourceRefLength || reference.Any(char.IsControl))
                throw Invalid("magazine-source-invalid",
                    $"A source has a kind ({string.Join(", ", MagazineLimits.SourceKinds)}) and a reference of at most {MagazineLimits.MaxSourceRefLength} characters.");
            var normalized = new MagazineSource(sourceKind, reference);
            if (!sources.Contains(normalized)) sources.Add(normalized);
        }
        if (sources.Count > MagazineLimits.MaxSources)
            throw Invalid("magazine-sources-too-many", $"An article cites at most {MagazineLimits.MaxSources} sources.");

        // The store keeps text it may show to every reader of the scope; a
        // credential in it is refused rather than silently masked.
        foreach (var text in new[] { title, summary, body })
            if (CredentialRedactor.ContainsToken(text))
                throw Invalid("magazine-credential-in-content",
                    "The article contains a credential-shaped value. Remove it; if it is a real credential, revoke it.");

        return new ValidatedRequest(title, summary, body, bodyBytes, kind, teamMember, sources,
            MagazineEditorialItems.ValidateAndOrder(request.Items),
            DailyLeadContribution.Validate(request.DailyContributions));
    }

    public static MagazineException BodyTooLarge(long bytes) => new(StatusCodes.Status413PayloadTooLarge,
        "magazine-body-too-large",
        $"The body has {bytes} bytes; an article body holds at most {MagazineLimits.MaxBodyBytes} bytes (256 KiB).");

    private static MagazineException Invalid(string code, string message) => new(StatusCodes.Status400BadRequest, code, message);

    private static void RequireSlug(string slug)
    {
        if (!MagazineLimits.SlugPattern().IsMatch(slug))
            throw Invalid("magazine-slug-invalid", "A slug has 1 to 80 lowercase letters, digits and inner hyphens.");
    }

    private static MagazineArticle View(MagazineArticleHead head, MagazineRevision content) => new(
        head.Scope, head.Slug, content.Revision, head.Revision, content.Title, content.Summary, content.Kind,
        content.Author, head.Authors, content.Sources, head.CreatedAt, head.UpdatedAt, content.At, head.Pinned,
        head.ArchivedAt, content.Body)
    {
        Items = content.Items,
        Publication = content.Publication, DailyContributions = content.DailyContributions,
    };

    private MagazineArticleHead? ReadHead(MagazineScope scope, string slug)
        => Read<MagazineArticleHead>(HeadPath(scope, slug));

    private MagazineRevision? ReadRevision(MagazineScope scope, string slug, int revision)
        => Read<MagazineRevision>(RevisionPath(scope, slug, revision));

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The folder vanished between the existence check and the read.
            SilentCatch.Note(exception, "MagazineStore: article file vanished during read");
            return null;
        }
    }

    private string ScopeFolder(MagazineScope scope) => Path.Combine(_root, scope.FolderName);

    private string ArticleFolder(MagazineScope scope, string slug) => Path.Combine(ScopeFolder(scope), slug);

    private string HeadPath(MagazineScope scope, string slug) => Path.Combine(ArticleFolder(scope, slug), HeadFileName);

    private string RevisionPath(MagazineScope scope, string slug, int revision)
        => Path.Combine(ArticleFolder(scope, slug), RevisionFolderName, revision.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + ".json");
}
