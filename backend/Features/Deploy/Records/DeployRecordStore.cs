using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;

namespace AgentStudio.Deploy;

public sealed class DeployRecordStore(IConfiguration configuration, IAtomicJsonFileWriter writer,
    ControlPlaneAuditLog audit, InstanceDeployService instance, GitService git, TimeProvider clock, AgentStudio.Runtime.BuildIdentity? identity = null)
{
    private const int CurrentCardRangeVersion = 1;
    internal const string FileName = "deploy-records.json";
    private readonly object _gate = new();
    private readonly DateTimeOffset _observedAt = clock.GetUtcNow();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { IgnoreReadOnlyProperties = true };
    private readonly FileVersionedReadCache<IReadOnlyList<DeployRecord>> _snapshot = new(capacity: 1);

    /// <summary>AGT-5469: raised after records were written, still under the write lock. A handler only signals.</summary>
    internal event Action? Written;

    /// <summary>Every stored record, parsed once for each version of the file.</summary>
    internal IReadOnlyList<DeployRecord> Records() => _snapshot.Read(RecordsPath(), Read) ?? [];

    public DeployRecordPage Page(int offset, int limit)
    {
        var records = Read(RecordsPath());
        var now = clock.GetUtcNow();
        var items = records.OrderByDescending(row => row.StartedAtUtc).ThenBy(row => row.Id, StringComparer.Ordinal)
            .Skip(offset).Take(limit).Select(row => row.At(now)).ToArray();
        return new(items, records.Count, offset, limit,
            identity is { Legacy: false } && now - (instance.RunningVersionSince(identity.Version) ?? _observedAt) >= TimeSpan.FromMinutes(30)
                && !records.Any(row => row.Project is null && row.Version == identity.Version && row.EndedAtUtc is not null)
                    ? identity.Version : null);
    }

    public DeployOutcome<DeployRecord> Upsert(DeployRecordReport report, string actor, bool automatic = false)
    {
        if (report.Validate() is { } error) return DeployOutcome<DeployRecord>.Invalid(error);
        lock (_gate)
        {
            var path = RecordsPath();
            var records = Read(path);
            var index = records.FindIndex(item => item.Id == report.Id);
            if (automatic && index < 0) index = records.FindIndex(item => Identity(item) == Identity(report));
            if (automatic && index >= 0)
            {
                var existing = records[index];
                if (existing.Project != report.Project || existing.EnvironmentId != report.EnvironmentId)
                    return DeployOutcome<DeployRecord>.Conflict("A deploy record cannot change its project or environment.");
                if (existing.EndedAtUtc is not null) return DeployOutcome<DeployRecord>.Ok(existing);
                report = report with { Id = existing.Id, FromCommit = report.FromCommit ?? existing.FromCommit,
                    Note = report.Note ?? existing.Note, OutageSeconds = existing.OutageSeconds };
            }
            if (records.Any(item => item.Id != report.Id && Identity(item) == Identity(report)))
                return DeployOutcome<DeployRecord>.Conflict("Another id already reports this target commit and start time.");
            var previous = index < 0 ? null : records[index];
            if (previous?.EndedAtUtc is not null && report.EndedAtUtc is null)
                return DeployOutcome<DeployRecord>.Conflict("A closed deploy cannot be reopened.");

            if (previous is not null && (previous.Project != report.Project || previous.EnvironmentId != report.EnvironmentId))
                return DeployOutcome<DeployRecord>.Conflict("A deploy record cannot change its project or environment.");
            var row = Observe(report with { Responsible = report.Responsible ?? previous?.Responsible ?? actor }, previous);
            if (index < 0) records.Add(row);
            else records[index] = row;
            var request = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, actor, "deploy-record.upsert",
                "requested", row.Id, Details: new { row.StartedAtUtc, row.ToCommit, row.Outcome });
            audit.Append(request);
            writer.WriteJson(path, records, Json);
            Written?.Invoke();
            audit.Append(request with { Outcome = "reported" });
            return DeployOutcome<DeployRecord>.Ok(row.At(clock.GetUtcNow()));
        }
    }

    internal string? PromotionOutcome(string decisionId) => Read(RecordsPath())
        .Where(row => row.Rollout?.PromotionDecisionId == decisionId)
        .OrderByDescending(row => row.StartedAtUtc).FirstOrDefault()?.At(clock.GetUtcNow()).Outcome;

    internal DeployOutcome<DeployRecord> RecordPromotion(DeployRecordReport report, string actor)
    {
        lock (_gate)
        {
            var rows = Read(RecordsPath());
            var previous = rows.Find(row => row.Id == report.Id);
            if (previous is null && report.EndedAtUtc is null && rows.Any(row =>
                    row.Rollout?.PromotionDecisionId is not null && (row.EndedAtUtc is null
                        || row.Rollout.PromotionDecisionId == report.Rollout?.PromotionDecisionId && row.Outcome == "succeeded")))
                return DeployOutcome<DeployRecord>.Conflict("Another promotion is active or this plan already succeeded.");
            if (previous is null && report.EndedAtUtc is not null && report.Outcome != "stopped-before-switch")
                return DeployOutcome<DeployRecord>.Conflict("The promotion has no recorded start.");
            if (previous is not null && (previous.StartedAtUtc != report.StartedAtUtc || previous.ToCommit != report.ToCommit
                    || previous.Rollout?.PromotionDecisionId != report.Rollout?.PromotionDecisionId
                    || previous.Project != report.Project || previous.EnvironmentId != report.EnvironmentId))
                return DeployOutcome<DeployRecord>.Conflict("The promotion record has a different identity.");
            if (previous?.Outcome is { } outcome && report.Outcome != outcome
                && !(outcome == "partial" && report.Outcome == "rolled-back"))
                return DeployOutcome<DeployRecord>.Conflict("A closed promotion can only record its confirmed recovery.");
            if (previous?.EndedAtUtc is not null && previous.Outcome == report.Outcome)
                return DeployOutcome<DeployRecord>.Ok(previous);
            return Upsert(report, actor);
        }
    }

    internal void RecordFinished(DeployRecordReport report, string actor)
    {
        var result = Upsert(report, actor, automatic: true);
        if (result.Kind != DeployOutcomeKind.Ok) throw new InvalidOperationException(result.Error);
    }

    public DeployOutcome<DeployRecordImport> Import(DeployRecordReport[] reports, string actor)
    {
        foreach (var report in reports)
        {
            if (report is null) return DeployOutcome<DeployRecordImport>.Invalid("Each import row must be a deploy record.");
            if (report.Validate() is { } error)
                return DeployOutcome<DeployRecordImport>.Invalid($"Invalid record '{report.Id}': {error}");
        }
        lock (_gate)
        {
            var path = RecordsPath();
            var records = Read(path);
            var identities = records.Select(Identity).ToHashSet();
            var ids = records.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var added = new List<DeployRecordReport>();
            foreach (var report in reports)
            {
                if (!identities.Add(Identity(report))) continue;
                if (!ids.Add(report.Id))
                    return DeployOutcome<DeployRecordImport>.Conflict($"Id '{report.Id}' already identifies another deploy.");
                added.Add(report);
            }
            records.AddRange(added.Select(row => Observe(row with { Responsible = row.Responsible ?? actor }, null)));
            var result = new DeployRecordImport(added.Count, reports.Length - added.Count);
            var idsToImport = added.Select(row => row.Id).ToArray();
            var request = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, actor, "deploy-record.import",
                "requested", "deploy-records", Details: new { Ids = idsToImport });
            if (added.Count > 0)
            {
                audit.Append(request);
                writer.WriteJson(path, records, Json);
                Written?.Invoke();
            }
            audit.Append(request with { Outcome = "reported", Details = new { result.Imported, result.Skipped, Ids = idsToImport } });
            return DeployOutcome<DeployRecordImport>.Ok(result);
        }
    }

    private static (string?, string?, string, DateTimeOffset) Identity(DeployRecordReport row)
        => (row.Project, row.EnvironmentId, row.ToCommit.ToLowerInvariant(), row.StartedAtUtc);

    private string RecordsPath() => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), "deployments", FileName);

    // Readers can finish using the previous snapshot while an import computes ranges
    // and atomically replaces it. FileShare.Delete permits replacement on Windows.
    private List<DeployRecord> Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var records = JsonSerializer.Deserialize<List<DeployRecord>>(file, Json)
                ?? throw new JsonException("Expected an array of deploy records.");
            for (var i = 0; i < records.Count; i++)
                records[i] = records[i].RedactNotes();
            return records;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    private DeployRecord Observe(DeployRecordReport report, DeployRecord? previous)
    {
        var row = new DeployRecord(report).RedactNotes() with
        {
            FromCommit = report.FromCommit?.ToLowerInvariant(), ToCommit = report.ToCommit.ToLowerInvariant(),
            StartedAtUtc = report.StartedAtUtc.ToUniversalTime(), EndedAtUtc = report.EndedAtUtc?.ToUniversalTime(),
        };
        if (row.FromCommit is null) return row with { CardRangeDetail = "Report fromCommit to identify the card range." };
        if (previous is { CardsInRange: { } known, CardRangeVersion: CurrentCardRangeVersion, CardRangeDetail: null }
            && previous.FromCommit == row.FromCommit && previous.ToCommit == row.ToCommit)
            return row with { CardsInRange = known, CardRangeVersion = CurrentCardRangeVersion };
        var (keys, detail) = CardRange(row.Project ?? instance.SourceProject, row.FromCommit, row.ToCommit);
        return keys is null ? row with { CardRangeDetail = detail + ", then repost this record." }
            : row with { CardsInRange = keys, CardRangeDetail = detail, CardRangeVersion = CurrentCardRangeVersion };
    }

    /// <summary>The cards between two commits. Without keys the range cannot be read, and the detail says what is missing.</summary>
    internal (string[]? Keys, string? Detail) CardRange(string? project, string from, string to)
    {
        if (project is null || git.ResolveRepoRootForProject(project) is not { } repo)
            return (null, "Configure the Studio source project and its repository");
        return Directory.Exists(repo) && git.DeployRangeCardKeys(repo, from, to) is { } range ? range
            : (null, "Make both commits and their full history available in the Studio source repository");
    }
}
