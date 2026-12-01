using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.TaskServer.OperatorCasePayload;

namespace AgentStudio.TaskServer;

/// <summary>Append-only case revisions at the selected operator-log authority.</summary>
public sealed class OperatorCaseStore(string directory, TimeProvider clock, Action<OperatorCaseSummary, OperatorCaseReceipt> project)
{
    private readonly object _gate = new();

    private sealed record StoredRevision(string RequestKey, string RequestDigest, OperatorCaseRevision Revision);
    private sealed record StoredCase(OperatorCaseSummary Summary, StoredRevision[] Revisions, bool JournalProjected);

    public OperatorCaseReceipt Create(string workspace, string projectId, string actor, JsonElement request)
    {
        var (key, payload, digest) = Prepare(actor, request);
        var create = Parse<Create>(payload);
        var family = RequireIdentity(create.Family, "family");
        var occurrence = RequireIdentity(create.Occurrence, "occurrence");
        var generation = RequireIdentity(create.SubjectGeneration, "subject-generation");
        if (create.SchemaVersion != SchemaVersion) throw Invalid("unsupported-case-schema");
        if (create.Provenance is not ("prospective" or "retrospective")) throw Invalid("invalid-provenance");
        // One case per project, family, source occurrence and subject generation.
        var id = CaseId(projectId, family, occurrence, generation);
        var path = CasePath(projectId, id);
        lock (_gate)
        {
            if (Load(path) is { } existing)
            {
                var replay = Replay(existing, key, digest) ?? throw Conflict("case-already-exists");
                CompleteProjection(path, existing);
                return replay;
            }

            var now = clock.GetUtcNow();
            string? factDigest = null;
            string[] references = [];
            if (create.Snapshot is { } snapshot)
            {
                if (snapshot.CutoffUtc is null || snapshot.CutoffUtc > now || snapshot.Facts.ValueKind != JsonValueKind.Object)
                    throw Invalid("invalid-frozen-snapshot");
                factDigest = Digest(snapshot.Facts.GetRawText());
                references = References(snapshot.EvidenceRefs);
            }
            else if (create.Provenance == "prospective")
                throw Invalid("prospective-snapshot-required");
            if (create.Provenance == "retrospective") _ = RequireText(create.SourceLabel, "retrospective-source-label");

            var summary = new OperatorCaseSummary(workspace, projectId, id, family, create.Provenance, 1,
                now, now.AddDays(90), false, false);
            var receipt = Receipt(summary, 1, "case", now);
            var entry = new OperatorCaseRevision(receipt, null, Redact(actor), payload, factDigest, null, null, null, references);
            var stored = new StoredCase(summary, [new(key, digest, entry)], false);
            Save(path, stored);
            CompleteProjection(path, stored);
            return receipt;
        }
    }

    public static Guid CaseId(string projectId, string family, string occurrence, string generation)
        => Guid.ParseExact(Digest(projectId + "\n" + family + "\n" + occurrence + "\n" + generation)[..32], "N");

    public OperatorCaseReceipt Append(string projectId, Guid id, string actor, JsonElement request, string route)
    {
        var (key, payload, digest) = Prepare(actor, request);
        var append = Parse<Append>(payload);
        var kind = append.Kind;
        if (append.ExpectedRevision is null or < 1 || append.Detail.ValueKind != JsonValueKind.Object
            || !AcceptsKind(route, kind))
            throw Invalid("invalid-case-append");

        lock (_gate)
        {
            var path = CasePath(projectId, id);
            var stored = LoadRequired(path);
            if (Replay(stored, key, digest) is { } replay) return replay;

            var now = clock.GetUtcNow();
            if (IsExpired(stored, now)) throw new OperatorCaseException(410, "case-detail-expired");
            if (append.ExpectedRevision != stored.Summary.Revision) throw Conflict("case-revision-conflict");
            if (now < stored.Revisions[^1].Revision.Receipt.RecordedAtUtc) throw Conflict("case-clock-regressed");

            var number = stored.Summary.Revision + 1;
            var receipt = Receipt(stored.Summary, number, kind!, now);
            var entry = OperatorCaseRules.ValidateAppend(stored.Summary, Revisions(stored), append,
                payload, receipt, Redact(actor));
            var held = kind == "hold" ? OperatorCaseRules.ReadDetail<Hold>(entry).Active!.Value : stored.Summary.LegalHold;
            Save(path, stored with
            {
                Summary = stored.Summary with { Revision = number, LegalHold = held },
                Revisions = [.. stored.Revisions, new(key, digest, entry)],
            });
            return receipt;
        }
    }

    public OperatorCaseView Read(string projectId, Guid id)
    {
        lock (_gate) return View(LoadRequired(CasePath(projectId, id)), clock.GetUtcNow());
    }

    /// <summary>Uses the current case under the same gate as case appends and retention changes.</summary>
    public T WithCase<T>(string projectId, Guid id, Func<OperatorCaseView?, T> use)
    {
        lock (_gate)
        {
            var stored = Load(CasePath(projectId, id));
            return use(stored is null ? null : View(stored, clock.GetUtcNow()));
        }
    }

    public IReadOnlyList<OperatorCaseSummary> List(string projectId, string? family, string? provenance)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            return Filter(projectId, family, provenance).Select(item => Summary(item, now)).ToArray();
        }
    }

    public OperatorCaseExport Export(string projectId, string? family, string? provenance)
        => WithExport(projectId, family, provenance, static export => export);

    public T WithExport<T>(string projectId, string? family, string? provenance, Func<OperatorCaseExport, T> use)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            return use(new(SchemaVersion, projectId, Filter(projectId, family, provenance).Select(item => View(item, now)).ToArray()));
        }
    }

    internal OperatorCaseFamilyIssuance RecordFamilyIssuance(string projectId, OperatorCaseFamilyIssuance issuance)
    {
        if (issuance.AuthorizationId == Guid.Empty || !IsDigest(issuance.CaseStoreRevision) || !IsDigest(issuance.ReviewRevision))
            throw Invalid("invalid-family-issuance");

        return WithExport(projectId, null, null, current =>
        {
            if (OperatorCaseFamilyIssuance.SnapshotRevision(current) != issuance.CaseStoreRevision)
                throw Conflict("family-review-ineligible-or-changed");
            var path = Path.Combine(directory, "family-issuances", Digest(projectId), $"{issuance.AuthorizationId:N}.issue");
            if (File.Exists(path))
            {
                if (JsonSerializer.Deserialize<OperatorCaseFamilyIssuance>(File.ReadAllText(path), Json) != issuance)
                    throw Conflict("family-issuance-id-reused");
            }
            else OperatorCaseJournal.WriteAtomically(path, stream => JsonSerializer.Serialize(stream, issuance, Json));
            return issuance;
        });
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public void Sweep(CancellationToken ct)
    {
        if (!Directory.Exists(directory)) return;
        lock (_gate)
        {
            // A process exit during an atomic write can leave an unpublished copy.
            foreach (var temporary in Directory.EnumerateFiles(directory, "*.json.tmp", SearchOption.AllDirectories)
                         .Concat(Directory.EnumerateFiles(directory, "*.issue.tmp", SearchOption.AllDirectories)))
                File.Delete(temporary);
        }
        var failures = new List<Exception>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                lock (_gate)
                {
                    var item = LoadRequired(path);
                    if (!item.Summary.DetailExpired && IsExpired(item, clock.GetUtcNow()))
                    {
                        item = item with
                        {
                            Summary = item.Summary with { DetailExpired = true },
                            Revisions = item.Revisions.Select(entry => entry with { Revision = WithoutDetail(entry.Revision) }).ToArray(),
                        };
                        Save(path, item);
                    }
                    CompleteProjection(path, item);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                failures.Add(exception);
            }
        }
        if (failures.Count > 0)
            throw new AggregateException("Operator case retention or journal projection remains pending.", failures);
    }

    private static bool AcceptsKind(string route, string? kind) => route switch
    {
        "revisions" => kind is "advice" or "action",
        "reviews" => kind is "outcome" or "annotation",
        "hold" => kind == "hold",
        _ => false,
    };

    private IEnumerable<StoredCase> Filter(string projectId, string? family, string? provenance)
    {
        if (family is not null) _ = RequireIdentity(family, "family");
        if (provenance is not (null or "prospective" or "retrospective")) throw Invalid("invalid-provenance");
        var folder = ProjectFolder(projectId);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "*.json").Select(LoadRequired)
            .Where(item => (family is null || item.Summary.Family == family)
                && (provenance is null || item.Summary.Provenance == provenance))
            .OrderBy(item => item.Summary.CreatedAtUtc).ThenBy(item => item.Summary.CaseId);
    }

    private static (string Key, JsonElement Payload, string Digest) Prepare(string actor, JsonElement request)
    {
        var payload = Sanitize(request);
        var key = RequireIdentity(Parse<Envelope>(request).IdempotencyKey, "idempotency-key");
        return (Digest(actor + "\n" + key), payload, Digest(payload.GetRawText()));
    }

    private static OperatorCaseReceipt? Replay(StoredCase item, string key, string digest)
    {
        var previous = item.Revisions.SingleOrDefault(entry => entry.RequestKey == key);
        if (previous is null) return null;
        if (previous.RequestDigest != digest) throw Conflict("idempotency-key-reused");
        return previous.Revision.Receipt;
    }

    private static OperatorCaseReceipt Receipt(OperatorCaseSummary summary, int revision, string kind, DateTimeOffset now)
        => new(summary.CaseId, revision, kind, now,
            $"operator-case:{Digest(summary.Project)[..16]}:{summary.CaseId:N}:{revision}");

    private string ProjectFolder(string projectId) => Path.Combine(directory, Digest(projectId));
    private string CasePath(string projectId, Guid id) => Path.Combine(ProjectFolder(projectId), id.ToString("N") + ".json");

    private static StoredCase? Load(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<StoredCase>(stream, Json) ?? throw new IOException("Empty operator case record.");
    }

    private static StoredCase LoadRequired(string path)
        => Load(path) ?? throw new OperatorCaseException(404, "operator-case-not-found");

    private static void Save(string path, StoredCase item)
        => OperatorCaseJournal.WriteAtomically(path, stream => JsonSerializer.Serialize(stream, item, Json));

    private void CompleteProjection(string path, StoredCase item)
    {
        if (item.JournalProjected) return;
        project(item.Summary, item.Revisions[0].Revision.Receipt);
        Save(path, item with { JournalProjected = true });
    }

    private static bool IsExpired(StoredCase item, DateTimeOffset now)
        => item.Summary.DetailExpired || (!item.Summary.LegalHold && now >= item.Summary.DetailExpiresAtUtc);

    private static OperatorCaseSummary Summary(StoredCase item, DateTimeOffset now)
        => item.Summary with { DetailExpired = IsExpired(item, now) };

    private static OperatorCaseRevision[] Revisions(StoredCase item)
        => item.Revisions.Select(entry => entry.Revision).ToArray();

    private static OperatorCaseRevision WithoutDetail(OperatorCaseRevision revision)
        => revision with { Actor = null, Payload = null, FactDigest = null, ArgumentDigest = null, AdviceDigest = null };

    private static OperatorCaseView View(StoredCase item, DateTimeOffset now)
    {
        var summary = Summary(item, now);
        var revisions = summary.DetailExpired ? Revisions(item).Select(WithoutDetail).ToArray() : Revisions(item);
        return new(summary, revisions, OperatorCaseRules.Compare(summary, revisions));
    }
}
