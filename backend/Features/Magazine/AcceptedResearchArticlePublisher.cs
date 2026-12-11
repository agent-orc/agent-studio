using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Magazine;

/// <summary>
/// Joins an admitted review generation to a Magazine revision. The pending
/// index lives with the Magazine. A card's authoritative lane write commits
/// the publication marker, and the Magazine head commits the revision receipt.
/// </summary>
public sealed class AcceptedResearchArticlePublisher(
    MagazineStore store, TaskFileHistoryService history, TaskScannerService scanner, TaskStateMachine states,
    LaneMutexRegistry lanes, TaskChangeNotifier notifier, AccessSecurityStore security, ProjectRegistry projects,
    WorkspaceRegistry workspaces, TeamMemberCatalogue catalogue, ControlPlaneAuditLog audit,
    IAtomicJsonFileWriter writer, IConfiguration configuration, TimeProvider clock,
    ILogger<AcceptedResearchArticlePublisher> logger)
{
    internal const string Principal = "service-account:accepted-research-publisher";
    internal const string ReviewField = "magazineReviewVersion";
    internal const string PublicationField = "magazinePublication";
    private const int MaxAttempts = 6;
    private const int RecoveryBatch = 16;
    private const int WorkBytes = 4 * 1024 * 1024;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        NumberHandling = JsonNumberHandling.Strict,
    };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _root = Path.Combine(store.Root, ".accepted-research");

    private sealed record ReviewCheckpoint(string? Subject, string? Digest, string? Error);
    private sealed record ArticleMetadata(
        string? Title, string? Summary, string? Kind, string? TeamMember, IReadOnlyList<MagazineSource>? Sources)
    {
        public string? TeamMemberId { get; init; }
        public string? RoleId { get; init; }
    }

    private sealed record Work(
        string WatchPath, string SourceFolder, string ProjectName, string LookupKey, string OriginId, MagazineDeliverableDeclaration Declaration,
        MagazinePublication Delivery, MagazineUpsertRequest Article, string? ReviewVersion, DateTime SourceEnteredAt,
        bool LegacyMove, DateTimeOffset NextAttemptAt, int Attempts = 0, MagazinePublication? Final = null,
        string? AuditOutcome = null, int AuditAttempts = 0);

    internal static int FileLimit(string file)
        => file == "results/article.md" ? MagazineLimits.MaxBodyBytes : 256 * 1024;

    internal string CaptureReview(TaskInfo task)
    {
        var version = "review-" + Guid.NewGuid().ToString("N");
        ReviewCheckpoint checkpoint;
        try
        {
            var subject = Subject(task);
            var files = ReadWorkingBundle(task);
            checkpoint = new(subject, Digest(files), null);
        }
        catch (MagazineException ex)
        {
            checkpoint = new(null, null, ex.Message);
        }

        try { writer.WriteJson(ReviewPath(version), checkpoint, Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not preserve the Magazine review generation for {TaskKey}", task.Key ?? task.Id);
        }
        return version;
    }

    internal MagazinePublication StageAcceptance(TaskInfo task, MagazineDeliverableDeclaration declaration)
    {
        if (!TaskJsonFile.TryReadStringField(task.FolderPath, ReviewField, logger, out var review))
            throw Invalid("The reviewed Magazine generation could not be read.");

        var files = ReadWorkingBundle(task);
        var digest = Digest(files);
        var checkpoint = IsReviewVersion(review) ? Read<ReviewCheckpoint>(ReviewPath(review!)) : null;
        if (checkpoint?.Error is { } error)
            throw Invalid($"The bundle was invalid when it entered Human Review. {error}");
        if (checkpoint is null && review is null)
        {
            var reviewed = history.ReadMagazineResult(task, acceptedVersion: null);
            if (reviewed is null)
                throw Invalid("The card has no immutable Magazine bundle for this Human Review entry. Return it for review.");
            checkpoint = new(Subject(task), Digest(reviewed), null);
        }

        if (checkpoint is null)
            throw Invalid("The Magazine review checkpoint is unavailable. Return the card for review.");
        if (checkpoint.Digest != digest || checkpoint.Subject != Subject(task))
            throw Invalid("The Magazine result changed after entering Human Review. Review the new version before accepting.");
        var version = review ?? "review-" + AttemptAuthorityService.Hash(
            $"{task.EnteredLaneAt.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)}:{digest}");
        return Stage(task, declaration, files, version, review, legacyMove: !TaskStateMachine.IsFlatLayoutJobDir(task.FolderPath));
    }

    internal MagazinePublication StageAttachment(TaskInfo task, MagazineDeliverableDeclaration declaration,
        IReadOnlyDictionary<string, string> files)
        => Stage(task, declaration, files, declaration.AcceptedResultVersion!, null, legacyMove: false);

    private MagazinePublication Stage(TaskInfo task, MagazineDeliverableDeclaration declaration,
        IReadOnlyDictionary<string, string> files, string version, string? review, bool legacyMove)
    {
        var key = task.Key ?? task.Id;
        var scope = ResolveScope(declaration);
        var digest = Digest(files);
        var originId = AttemptAuthorityService.Hash(JsonSerializer.Serialize(
            new[] { projects.FindByIdOrDisplayName(task.ProjectName)?.Id ?? task.ProjectName, key }, Json));
        var id = AttemptAuthorityService.Hash(JsonSerializer.Serialize(
            new[] { originId, version, digest, scope.ToString(), declaration.Slug }, Json));
        var delivery = new MagazinePublication(id, key, version, scope.ToString(), declaration.Slug,
            declaration.ReportingWindow, "pending");
        var article = ReadArticle(files, declaration, key);
        MagazineStore.ValidateResearch(article);

        // A previous committed publication must remain addressable while the
        // card acquires a new receipt. This also protects a pending correction.
        if (task.MagazineDeliverable?.Publication is { Status: "pending" } previous && previous.DeliveryId != id)
            throw Invalid("The preceding accepted Magazine delivery is still pending. Wait for its receipt before accepting a correction.");

        var path = PendingPath(id);
        var now = clock.GetUtcNow();
        writer.WriteJson(path, new Work(task.WatchPath, task.FolderPath, task.ProjectName,
            task.Key ?? task.Id, originId, declaration with { Publication = null },
            delivery, article, review, task.EnteredLaneAt, legacyMove, now), Json);
        File.SetLastWriteTimeUtc(path, now.UtcDateTime);
        return delivery;
    }

    internal MagazinePublication? Complete(MagazinePublication delivery)
        => ProcessFile(PendingPath(delivery.DeliveryId));

    internal void Reconcile(CancellationToken cancellationToken)
    {
        var folder = Path.Combine(_root, "pending");
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.json")
                     .Select(path => new FileInfo(path))
                     .OrderBy(file => file.LastWriteTimeUtc).Take(RecoveryBatch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProcessFile(file.FullName);
        }
    }

    private MagazinePublication? ProcessFile(string file)
    {
        try
        {
            var candidate = Read<Work>(file);
            if (candidate is null) return null;
            using var lane = lanes.TryAcquireStrict(candidate.WatchPath, TimeSpan.FromMilliseconds(250));
            if (lane is null) return null;
            var work = Read<Work>(file);
            if (work is null || work.NextAttemptAt > clock.GetUtcNow()) return null;
            var task = ReadCard(work);
            if (task is null)
            {
                // Keep the journal if card storage is temporarily unavailable.
                Reschedule(file, work, TimeSpan.FromMinutes(5));
                return null;
            }
            if (!HasCommitted(task, work))
            {
                // The lane lock excludes an in-flight admission. A readable
                // card without the marker gives this staged write no authority.
                File.Delete(file);
                return null;
            }

            if (task.MagazineDeliverable?.Publication is { } onCard
                && onCard.DeliveryId == work.Delivery.DeliveryId && onCard.Status != "pending")
            {
                File.Delete(file);
                return onCard;
            }

            var final = work.Final;
            if (final is null)
            {
                try
                {
                    var result = Publish(work);
                    final = result.Receipt;
                    work = work with { AuditOutcome = result.Outcome };
                }
                catch (MagazineException ex)
                {
                    final = work.Delivery with { Status = "failed", Error = ex.Message, Attempts = work.Attempts + 1 };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    logger.LogWarning(ex, "Magazine publication for {TaskKey} needs recovery", work.Delivery.TaskKey);
                    var attempts = work.Attempts + 1;
                    var status = work.Delivery with
                    {
                        Status = attempts >= MaxAttempts ? "failed" : "pending",
                        Attempts = attempts,
                        Error = attempts >= MaxAttempts
                            ? "Magazine storage failed and automatic retries were exhausted."
                            : "Magazine storage is unavailable. Publication will be retried.",
                    };
                    if (status.Status == "pending")
                    {
                        Reschedule(file, work with { Attempts = attempts }, TimeSpan.FromSeconds(5 << work.Attempts));
                        WriteCard(task, status);
                        return status;
                    }
                    final = status;
                }

                work = work with { Final = final };
                writer.WriteJson(file, work, Json);
            }

            if (work.AuditOutcome is { } outcome)
            {
                try
                {
                    audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, Principal,
                        "magazine.article.upsert", outcome, $"{final.Scope}/{final.Slug}@{final.Revision}",
                        ParameterDigest: final.DeliveryId, Details: final));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not audit Magazine publication for {TaskKey}", final.TaskKey);
                    var attempts = work.AuditAttempts + 1;
                    if (attempts < MaxAttempts)
                    {
                        Reschedule(file, work with { AuditAttempts = attempts }, TimeSpan.FromSeconds(5 << work.AuditAttempts));
                        return null;
                    }
                    final = final with { Error = "The revision is published. Audit logging failed after automatic retries." };
                }
                work = work with { Final = final, AuditOutcome = null };
                writer.WriteJson(file, work, Json);
            }

            if (WriteCard(task, final))
                File.Delete(file);
            else
                Reschedule(file, work, TimeSpan.FromMinutes(1));
            return final;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not process Magazine publication journal {File}", Path.GetFileName(file));
            return null;
        }
    }

    private void Reschedule(string file, Work work, TimeSpan delay)
    {
        var next = clock.GetUtcNow() + delay;
        writer.WriteJson(file, work with { NextAttemptAt = next }, Json);
        File.SetLastWriteTimeUtc(file, next.UtcDateTime);
    }

    private (MagazinePublication Receipt, string Outcome) Publish(Work work)
    {
        var declaration = work.Declaration;
        // Recover a committed revision before checking whether the commission
        // can still authorize a new write.
        var scope = MagazineScope.TryParse(declaration.Scope, out var parsed)
            ? parsed : throw Invalid("The Magazine destination is invalid.");
        return store.FindResearchPublication(scope, declaration.Slug, work.Delivery.DeliveryId) is { } existing
            ? (existing, "recovered")
            : store.PublishResearch(ResolveScope(declaration), declaration, work.Article, Principal, work.OriginId, work.Delivery);
    }

    private TaskInfo? ReadCard(Work work)
    {
        var entry = new WatchPathEntry { Path = work.WatchPath, Name = work.ProjectName };
        var folder = work.SourceFolder;
        if (!File.Exists(Path.Combine(folder, "task.json")))
        {
            var moved = states.FindJobForLaneMutation(Path.GetFileName(folder), work.WatchPath);
            if (moved is null || !File.Exists(Path.Combine(moved.FolderPath, "task.json")))
                moved = states.FindJobForLaneMutation(work.LookupKey, work.WatchPath);
            if (moved is null) return null;
            folder = moved.FolderPath;
        }
        return scanner.ScanJobFolder(folder, entry, TaskStates.Completed, bypassMemo: true);
    }

    private bool HasCommitted(TaskInfo task, Work work)
    {
        if ((task.Key ?? task.Id) != work.Delivery.TaskKey) return false;
        var publication = task.MagazineDeliverable?.Publication;
        if (publication?.DeliveryId == work.Delivery.DeliveryId) return true;
        // Legacy layouts commit by renaming into the Completed directory.
        // A restart may happen before that folder's metadata catches up.
        return work.LegacyMove
            && Path.GetFileName(Path.GetDirectoryName(task.FolderPath)) == TaskStates.Completed
            && task.EnteredLaneAt == work.SourceEnteredAt
            && TaskJsonFile.TryReadStringField(task.FolderPath, ReviewField, logger, out var review)
            && review == work.ReviewVersion;
    }

    private bool WriteCard(TaskInfo task, MagazinePublication publication)
    {
        var receipt = JsonSerializer.SerializeToElement(publication, Json);
        var saved = task.State == TaskStates.HumanReview
            && Path.GetFileName(Path.GetDirectoryName(task.FolderPath)) == TaskStates.Completed
            ? states.WriteLegacyLaneMetadata(task.FolderPath, TaskStates.Completed,
                new Dictionary<string, object> { [PublicationField] = receipt })
            : TaskJsonFile.UpdateField(task.FolderPath, PublicationField, receipt, logger);
        if (!saved) return false;
        scanner.InvalidateCache(changedPath: Path.Combine(task.FolderPath, "task.json"));
        scanner.PublishCoreFromKnownFolder(task.FolderPath);
        notifier.PublishUpdated(task.ProjectName, task.Id, task.WatchPath);
        return true;
    }

    private MagazineScope ResolveScope(MagazineDeliverableDeclaration declaration)
    {
        if (!configuration.GetValue("Magazine:AcceptedResearchPublicationEnabled", true)
            || !MagazineDeliverableContract.SlugPattern().IsMatch(declaration.Slug))
            throw Invalid("The declared Magazine destination is invalid or research publication is disabled.");

        RequestAccess? access = null;
        var actor = declaration.AuthorizedBy;
        if (actor != "local-operator" || !SecurityProfiles.IsLocal(configuration))
        {
            var snapshot = security.ReadIamSnapshot();
            IamPrincipalKind kind;
            string id;
            if (actor.StartsWith("human:", StringComparison.Ordinal)
                && snapshot.Users.Any(user => !user.Disabled && "human:" + user.Id == actor))
            {
                kind = IamPrincipalKind.User;
                id = actor["human:".Length..];
            }
            else if (actor.StartsWith("service-account:", StringComparison.Ordinal)
                && snapshot.ServiceAccounts.Any(account => account.DisabledAt is null
                    && "service-account:" + account.Id == actor
                    && account.Tokens.Any(token => token.RevokedAt is null
                        && (token.ExpiresAt is null || token.ExpiresAt > clock.GetUtcNow().UtcDateTime))
                    && (account.Origin != ServiceAccountOrigins.ApiToken
                        || snapshot.Users.Any(user => user.Id == account.CreatedBy && !user.Disabled))))
            {
                kind = IamPrincipalKind.ServiceAccount;
                id = actor["service-account:".Length..];
            }
            else
                throw Invalid("The principal that authorized this Magazine declaration no longer has publication authority.");

            var (subject, bindings) = security.PrincipalBindings(kind, id);
            access = new RequestAccess(subject, bindings, IamPermissions.MagazineWrite,
                (bound, requested) => ProjectAccessAuthorization.SameProject(bound, requested, projects));
        }

        var resolution = MagazineAccess.Resolve(declaration.Scope, IamPermissions.MagazineWrite, projects, workspaces, access);
        if (resolution.Scope is not { } scope || scope.ToString() != declaration.Scope
            || scope.Kind == MagazineScopeKind.Project && projects.FindById(scope.Id!)?.Archived != false)
            throw Invalid("The declared Magazine scope is unavailable or publication authority was lost.");
        return scope;
    }

    private MagazineUpsertRequest ReadArticle(IReadOnlyDictionary<string, string> files,
        MagazineDeliverableDeclaration declaration, string key)
    {
        foreach (var (name, content) in files)
            if (CredentialRedactor.ContainsToken(content))
                throw Invalid($"{name} contains a credential-shaped value. Remove it before publication.");
        var body = files["results/article.md"].TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(body))
            throw Invalid("results/article.md must contain the reviewed Markdown article.");
        var meta = Parse<ArticleMetadata>(files, "results/article.json");
        if (meta.Summary is null || meta.Sources is null)
            throw Invalid("results/article.json must supply a summary and a sources array.");
        var items = Parse<MagazineEditorialItem[]>(files, "results/items.json");
        var teamMember = declaration.TeamMemberId is { } id ? catalogue.Find(id)?.Descriptor : null;
        if (declaration.TeamMemberId is not null && teamMember is null
            || declaration.RoleId is { } role && catalogue.Find(role) is null
            || meta.TeamMemberId is not null && meta.TeamMemberId != declaration.TeamMemberId
            || meta.RoleId is not null && meta.RoleId != declaration.RoleId
            || !string.IsNullOrWhiteSpace(meta.TeamMember)
                && (teamMember is null || (meta.TeamMember != teamMember.Id && meta.TeamMember != teamMember.Title)))
            throw Invalid("results/article.json byline conflicts with the declared Magazine team member or role.");

        return new(meta.Title, meta.Summary, body, meta.Kind, teamMember?.Title,
            [.. meta.Sources, new MagazineSource("card", key)], declaration.TeamMemberId, declaration.RoleId, items);
    }

    private static T Parse<T>(IReadOnlyDictionary<string, string> files, string file) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(files[file].TrimStart('\uFEFF'), Json)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw Invalid($"{file} is malformed or does not have the required JSON shape.");
        }
    }

    private static IReadOnlyDictionary<string, string> ReadWorkingBundle(TaskInfo task)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in MagazineDeliverableContract.ResultFiles)
        {
            try
            {
                using var directory = PinnedFileDirectory.Open(task.FolderPath, TaskPaths.ResultsDir(task.FolderPath));
                using var stream = directory.OpenRead(Path.GetFileName(file));
                var limit = FileLimit(file);
                if (stream.Length > limit) throw Invalid($"{file} exceeds {limit} bytes.");
                var bytes = new byte[limit + 1];
                var count = stream.ReadAtLeast(bytes, bytes.Length, false);
                if (count > limit) throw Invalid($"{file} exceeds {limit} bytes.");
                files.Add(file, Utf8.GetString(bytes, 0, count));
            }
            catch (DecoderFallbackException)
            {
                throw Invalid($"{file} must be valid UTF-8.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw Invalid($"{file} is missing, unreadable or unsafe. Supply a regular file inside results/.");
            }
        }
        return files;
    }

    private static string Digest(IReadOnlyDictionary<string, string> files)
        => AttemptAuthorityService.Hash(string.Join('\n', MagazineDeliverableContract.ResultFiles
            .Select(file => AttemptAuthorityService.Hash(files[file]))));

    private static string? Subject(TaskInfo task)
        => ReviewSubjectStore.Read(task.FolderPath) is { } subject
            ? string.Join(':', subject.RunAttemptId, subject.ResultSha, subject.FencingToken.ToString(CultureInfo.InvariantCulture))
            : null;

    private static MagazineException Invalid(string message)
        => new(StatusCodes.Status409Conflict, "magazine-research-invalid", message);

    private static bool IsReviewVersion(string? version)
        => version is { Length: 39 } && version.StartsWith("review-", StringComparison.Ordinal)
            && Guid.TryParseExact(version[7..], "N", out _);

    private string PendingPath(string id) => Path.Combine(_root, "pending", id + ".json");
    private string ReviewPath(string version) => Path.Combine(_root, "reviews", version + ".json");

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            var text = BoundedFileRead.ReadAllTextOrNull(path, WorkBytes)
                ?? throw new IOException("The Magazine publication journal exceeded its size limit.");
            return JsonSerializer.Deserialize<T>(text, Json) ?? throw new JsonException("Missing Magazine journal data.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            SilentCatch.Note(ex, "The Magazine journal entry is absent.");
            return null;
        }
    }
}

internal sealed class AcceptedResearchPublicationRecovery(
    AcceptedResearchArticlePublisher publisher, TimeProvider clock, ILogger<AcceptedResearchPublicationRecovery> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { publisher.Reconcile(stoppingToken); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not reconcile the Magazine publication index");
            }
        }
    }
}
