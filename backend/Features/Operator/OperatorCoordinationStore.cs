using AgentStudio.DecisionRecords;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.Http.Json;
using AgentStudio.Host;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace AgentStudio.Operator;

public sealed record OperatorLogRequest(string? Project, string? Kind, string? Text,
    IReadOnlyList<string>? CardKeys, IReadOnlyList<string>? AuditIds, IReadOnlyList<string>? GoalKeys = null);

public sealed record OperatorLogEntry(long Cursor, string Actor, DateTime TimeUtc, string Project,
    string Kind, string Text, IReadOnlyList<string> CardKeys, IReadOnlyList<string> AuditIds)
{
    public OperatorJournalDecision? Decision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    public OperatorJournalArticle? Article { get; init; }
    public bool ArticleRestricted { get; init; }
}

public sealed record CardAttentionLease(string CardKey, string Holder, DateTime ExpiresAtUtc);

/// <summary>Installation journal and short card attention leases under TaskRepository/.operator.</summary>
public sealed class OperatorCoordinationStore(IConfiguration configuration, TimeProvider clock,
    IHttpClientFactory? clients = null, StudioDecisionStore? decisions = null)
{
    private static readonly Regex TokenPattern = new(@"(?<![A-Za-z0-9])(?:api|sat|oas|inv|rnr|enr|ssn|otl)\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]{8,})?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private readonly object _gate = new();
    private OperatorCaseStore? _operatorCases;
    private string Folder => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), ".operator");
    private string LogPath => Path.Combine(Folder, "operator-log.jsonl");
    private string LeasesPath => Path.Combine(Folder, "attention-leases.json");

    internal bool UsesTaskServer => TaskServerPlaneProxy.IsConfigured(configuration);
    internal OperatorCaseStore? LocalOperatorCases
    {
        get
        {
            if (UsesTaskServer || string.IsNullOrWhiteSpace(configuration["TaskRepository"])) return null;
            lock (_gate)
                return _operatorCases ??= new(Path.Combine(Folder, "cases"), clock, ProjectOperatorCase);
        }
    }

    internal async Task<IResult> DispatchCaseAsync(OperatorCaseRequest request, string workspace, string project,
        string actor, bool owner, CancellationToken ct)
    {
        if (LocalOperatorCases is { } local)
            return OperatorCaseEndpoints.Execute(local, request, workspace, project, actor);
        if (!UsesTaskServer) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        var path = $"{OperatorCaseEndpoints.TaskServerPrefix}/{Uri.EscapeDataString(project)}/{OperatorCaseEndpoints.Segment}";
        if (request.CaseId is { } id) path += $"/{id:D}";
        if (request.Operation is "export" or "revisions" or "reviews" or "hold" or "family-issuance") path += "/" + request.Operation;
        if (request.Family is not null) path = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(path, "family", request.Family);
        if (request.Provenance is not null) path = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(path, "provenance", request.Provenance);
        using var outbound = new HttpRequestMessage(request.IsWrite ? HttpMethod.Post : HttpMethod.Get, path);
        if (request.Body is { } body) outbound.Content = JsonContent.Create(body);
        outbound.Headers.TryAddWithoutValidation(CredentialViewProtocol.ActingRoleHeader,
            owner ? StudioUserRoles.Owner : request.IsWrite ? StudioUserRoles.Operator : StudioUserRoles.Viewer);
        outbound.Headers.TryAddWithoutValidation("X-Actor-Id", actor);
        if (clients is null) return Results.StatusCode(StatusCodes.Status502BadGateway);
        try
        {
            using var response = await clients.CreateClient(TaskServerPlaneProxy.ClientName).SendAsync(outbound, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            return Results.Content(json, "application/json", statusCode: (int)response.StatusCode);
        }
        catch (HttpRequestException)
        {
            return Results.Json(new { error = "task-server-unavailable" }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    internal async Task<T> ExecuteCaseAsync<T>(OperatorCaseRequest request, string workspace,
        string actor, CancellationToken ct, bool owner = false)
    {
        var result = await DispatchCaseAsync(request, workspace, request.Project, actor, owner, ct);
        if (result is IStatusCodeHttpResult { StatusCode: >= 400 } failed)
            throw new OperatorCaseException(failed.StatusCode.Value, "operator-case-unavailable");
        if (result is IValueHttpResult { Value: T value }) return value;
        if (result is ContentHttpResult { ResponseContent: { } body } &&
            JsonSerializer.Deserialize<T>(body, CaseJson) is { } remote) return remote;
        throw new IOException("The case authority returned an empty result.");
    }

    private static readonly JsonSerializerOptions CaseJson = new(JsonSerializerDefaults.Web);

    private void ProjectOperatorCase(OperatorCaseSummary summary, OperatorCaseReceipt receipt)
    {
        lock (_gate)
            OperatorCaseJournal.Project(LogPath, receipt.AuditReference, cursor =>
                new OperatorLogEntry(cursor, OperatorCaseJournal.ProjectionActor, receipt.RecordedAtUtc.UtcDateTime,
                    summary.Project, "observed", $"Operator case {receipt.AuditReference}.", [], [receipt.AuditReference]));
    }

    public static string Redact(string text) => TokenPattern.Replace(
        CredentialRedactor.Redact(text).Replace("[REDACTED_CREDENTIAL]", "[redacted]", StringComparison.Ordinal),
        "[redacted]");

    public async Task<OperatorLogEntry> AppendAsync(string actor, OperatorLogRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Project) || string.IsNullOrWhiteSpace(request.Text)
            || request.Text.Length > 16_000
            || request.Kind?.Trim().ToLowerInvariant() is not ("observed" or "decided" or "did" or "handoff"))
            throw new ArgumentException("A project, valid kind and text up to 16000 characters are required.");
        if (clients is null || !UsesTaskServer) return Append(actor, request);
        var id = RecordJournalDecision(actor, request);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "/api/v1/studio/operator-log")
        {
            Content = JsonContent.Create(new
            {
                request.Project, request.Kind, Text = Redact(request.Text ?? ""), request.CardKeys,
                request.AuditIds, DecisionId = id,
            }),
        };
        outbound.Headers.TryAddWithoutValidation("X-Actor-Id", actor);
        using var response = await clients.CreateClient(TaskServerPlaneProxy.ClientName).SendAsync(outbound, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OperatorLogEntry>(cancellationToken: ct)
            ?? throw new IOException("The Task Server returned an empty operator log entry.");
    }

    internal async Task ProjectDecisionAsync(TaskServerOperatorLogEntry entry, string? projectName, CancellationToken ct)
    {
        if (UsesTaskServer)
        {
            using var response = await clients!.CreateClient(TaskServerPlaneProxy.ClientName)
                .PostAsJsonAsync(OperatorDecisionJournal.AuthorityPath + "/project-decision",
                    entry with { Project = projectName ?? entry.Project }, ct);
            response.EnsureSuccessStatusCode();
            return;
        }

        lock (_gate) OperatorDecisionJournal.Project(LogPath, entry);
    }

    internal async Task<OperatorJournalAttachmentResult> AttachArticleAsync(
        ProjectRecord? project, OperatorJournalTargets targets, OperatorJournalArticle article, CancellationToken ct)
    {
        if (UsesTaskServer)
        {
            using var response = await clients!.CreateClient(TaskServerPlaneProxy.ClientName)
                .PostAsJsonAsync(OperatorDecisionJournal.AuthorityPath + "/attach-article",
                    new OperatorJournalArticleAttachment(project?.DisplayName ?? "*", targets, article), ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<OperatorJournalAttachmentResult>(cancellationToken: ct);
        }

        lock (_gate)
            return OperatorDecisionJournal.Attach(LogPath,
                label => project is null ? label == "*" : ProjectAccessAuthorization.Matches(project, label),
                targets, article);
    }

    public async Task<IReadOnlyList<OperatorLogEntry>> ReadAsync(string? project, long after,
        CancellationToken ct = default, ProjectRecord? registered = null, string? kind = null)
    {
        if (clients is null || !UsesTaskServer) return Read(project, after, registered: registered, kind: kind);
        project = registered?.DisplayName ?? project;
        var query = $"?after={after}" + (project is null ? "" : "&project=" + Uri.EscapeDataString(project));
        if (kind is not null) query += "&kind=" + Uri.EscapeDataString(kind);
        using var response = await clients.CreateClient(TaskServerPlaneProxy.ClientName)
            .GetAsync("/api/v1/studio/operator-log" + query, ct);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<OperatorLogPage>(cancellationToken: ct);
        return page?.Entries ?? [];
    }

    private sealed record OperatorLogPage(IReadOnlyList<OperatorLogEntry> Entries);

    public OperatorLogEntry Append(string actor, OperatorLogRequest request)
    {
        var kind = request.Kind?.Trim().ToLowerInvariant();
        if (kind is not ("observed" or "decided" or "did" or "handoff"))
            throw new ArgumentException("kind must be observed, decided, did, or handoff.");
        if (string.IsNullOrWhiteSpace(request.Project) || string.IsNullOrWhiteSpace(request.Text)
            || request.Text.Length > 16_000)
            throw new ArgumentException("project and text are required; text is limited to 16000 characters.");
        lock (_gate)
        {
            Directory.CreateDirectory(Folder);
            var cursor = File.Exists(LogPath) ? File.ReadLines(LogPath).LongCount() + 1 : 1;
            var entry = new OperatorLogEntry(cursor, actor, clock.GetUtcNow().UtcDateTime,
                request.Project.Trim(), kind, Redact(request.Text.Trim()),
                (request.CardKeys ?? []).Select(value => Redact(value.Trim())).Where(value => value.Length > 0).Distinct().Take(50).ToArray(),
                (request.AuditIds ?? []).Select(value => Redact(value.Trim())).Where(value => value.Length > 0).Distinct().Take(50).ToArray());
            entry = entry with { DecisionId = RecordJournalDecision(actor, request, entry.TimeUtc) };
            File.AppendAllText(LogPath, JsonSerializer.Serialize(entry) + "\n");
            return entry;
        }
    }

    private string? RecordJournalDecision(string actor, OperatorLogRequest write, DateTime? at = null)
    {
        if (decisions is null || !string.Equals(write.Kind?.Trim(), "decided", StringComparison.OrdinalIgnoreCase)
            || write.Text is not { } rawText || write.Project is not { } project) return null;
        var source = StudioDecisionWriter.Source("operator-journal", Guid.NewGuid().ToString("N"));
        var text = Redact(rawText.Trim());
        var step = StudioDecisionWriter.Step("operator-journal", at ?? clock.GetUtcNow().UtcDateTime,
            "recorded", null, Redact(actor), StudioDecisionDecider.ActorKind(actor));
        return decisions.Create(source, project.Trim() == "*" ? null : project.Trim(), text,
            [new("recorded", "Recorded")],
            new StudioDecisionPlaces
            {
                GoalKeys = write.GoalKeys?.Distinct().ToArray() ?? [],
                CardKeys = (write.CardKeys ?? []).Select(value => Redact(value.Trim()))
                    .Where(value => value.Length > 0).Distinct().Take(50).ToArray(),
            }, step);
    }

    public IReadOnlyList<OperatorLogEntry> Read(string? project, long after, int limit = 200, ProjectRecord? registered = null, string? kind = null)
    {
        lock (_gate)
        {
            if (!File.Exists(LogPath)) return [];
            return File.ReadLines(LogPath)
                .Select(line => JsonSerializer.Deserialize<OperatorLogEntry>(line))
                .Where(entry => entry is not null && entry.Cursor > after && (kind is null || entry.Kind == kind)
                    && (project is null || entry.Project == "*"
                        || string.Equals(entry.Project, project, StringComparison.OrdinalIgnoreCase)
                        || registered is not null && ProjectAccessAuthorization.Matches(registered, entry.Project)))
                .Take(Math.Clamp(limit, 1, 1000)).Cast<OperatorLogEntry>().ToArray();
        }
    }

    public CardAttentionLease? Current(string cardKey)
    {
        lock (_gate) return LoadLeases().GetValueOrDefault(cardKey) is { } lease
            && lease.ExpiresAtUtc > clock.GetUtcNow().UtcDateTime ? lease : null;
    }

    public CardAttentionLease? Acquire(string cardKey, string actor, bool owner)
    {
        lock (_gate)
        {
            var leases = LoadLeases();
            var current = leases.GetValueOrDefault(cardKey);
            if (current is not null && current.ExpiresAtUtc > clock.GetUtcNow().UtcDateTime
                && current.Holder != actor && !owner)
                return null;
            var lease = new CardAttentionLease(cardKey, actor, clock.GetUtcNow().UtcDateTime.AddMinutes(10));
            leases[cardKey] = lease;
            SaveLeases(leases);
            return lease;
        }
    }

    public async Task OwnerActionAsync(string cardKey, string project, string owner, CancellationToken ct = default)
    {
        CardAttentionLease? previous = null;
        lock (_gate)
        {
            var leases = LoadLeases();
            if (!leases.TryGetValue(cardKey, out var lease) || lease.Holder == owner
                || lease.ExpiresAtUtc <= clock.GetUtcNow().UtcDateTime) return;
            leases.Remove(cardKey);
            SaveLeases(leases);
            previous = lease;
        }
        await AppendAsync(owner, new OperatorLogRequest(project, "handoff",
            $"Owner took over card {cardKey} from {previous.Holder}.", [cardKey], []), ct);
    }

    public static string Revision(string folderPath)
    {
        var path = Path.Combine(folderPath, "task.json");
        if (!File.Exists(path)) path = Path.Combine(folderPath, "job.json");
        var hash = SHA256.HashData(File.ReadAllBytes(path));
        return "\"" + Convert.ToHexString(hash).ToLowerInvariant() + "\"";
    }

    private Dictionary<string, CardAttentionLease> LoadLeases()
        => File.Exists(LeasesPath)
            ? JsonSerializer.Deserialize<Dictionary<string, CardAttentionLease>>(File.ReadAllText(LeasesPath))
                ?? new(StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase);

    private void SaveLeases(Dictionary<string, CardAttentionLease> leases)
    {
        Directory.CreateDirectory(Folder);
        var temporary = LeasesPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(leases));
        File.Move(temporary, LeasesPath, true);
    }
}
