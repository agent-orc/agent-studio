using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>The fenced review attempt a receipt request was validated against.</summary>
public sealed record ReviewVerifyReceiptWriter(
    string AttemptId,
    string RepositoryId,
    string ResultSha,
    string ExecutorId,
    string HostId);

/// <summary>
/// Task Server store of green review verification results (AGT-4753). A review
/// that checks a tree an earlier review already checked reuses the green
/// results of identical commands instead of running them again; this store
/// keeps those results where review settlements arrive, so they survive host
/// restarts and serve every review host.
/// <para>
/// One JSON file per repository and tree under
/// <c>.metadata/review-verify-receipts/</c>. Only exit code 0 becomes a
/// receipt. A later red run of the same key never deletes the green one; it
/// is kept beside it as a conflict. Receipts expire after
/// <c>ReviewVerifyReceipts:MaximumAgeDays</c> (default 14).
/// </para>
/// </summary>
public sealed class ReviewVerifyReceiptStore
{
    public const string RelativePath = ".metadata/review-verify-receipts";
    private const int FileVersion = 1;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _root;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly ILogger<ReviewVerifyReceiptStore> _logger;
    private readonly TimeProvider _time;
    private DateTime _lastSweep = DateTime.MinValue;

    public ReviewVerifyReceiptStore(
        IConfiguration configuration,
        IAtomicJsonFileWriter writer,
        ILogger<ReviewVerifyReceiptStore> logger,
        TimeProvider? time = null)
    {
        var workspace = configuration["TaskRepository"];
        _root = string.IsNullOrWhiteSpace(workspace) ? null : Path.Combine(workspace, RelativePath);
        _writer = writer;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        var days = configuration.GetValue<double?>("ReviewVerifyReceipts:MaximumAgeDays");
        MaximumAge = days is > 0 ? TimeSpan.FromDays(days.Value) : Contract.ReviewVerifyReceiptPolicy.DefaultMaximumAge;
    }

    public TimeSpan MaximumAge { get; }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>The unexpired receipts for <paramref name="keys"/>.</summary>
    public IReadOnlyList<Contract.ReviewVerifyReceiptDto> Lookup(IReadOnlyList<Contract.ReviewVerifyReceiptKeyDto> keys)
    {
        if (_root is null) return [];
        var now = UtcNow;
        lock (_gate)
        {
            var found = new List<Contract.ReviewVerifyReceiptDto>();
            foreach (var tree in keys.GroupBy(key => (key.RepositoryId, Tree: key.TreeHash.ToLowerInvariant())))
            {
                var receipts = Read(PathFor(tree.Key.RepositoryId, tree.Key.Tree));
                foreach (var key in tree)
                {
                    var digest = key.Digest();
                    if (receipts.FirstOrDefault(item => item.Key.Digest() == digest) is { } receipt
                        && Contract.ReviewVerifyReceiptPolicy.IsReusable(receipt, key, now))
                        found.Add(receipt);
                }
            }
            return found;
        }
    }

    /// <summary>
    /// Records the executed results of one review attempt. Repeating the same
    /// request changes nothing, so a daemon may publish again after a restart.
    /// </summary>
    public Contract.ReviewVerifyReceiptPublishResponse Publish(
        ReviewVerifyReceiptWriter writer,
        IReadOnlyList<Contract.ReviewVerifyResultDto> results)
    {
        if (_root is null || results.Count == 0) return new(0, 0);
        var now = UtcNow;
        var stored = 0;
        var conflicts = 0;
        lock (_gate)
        {
            foreach (var tree in results.GroupBy(item => (item.Key.RepositoryId, Tree: item.Key.TreeHash.ToLowerInvariant())))
            {
                var path = PathFor(tree.Key.RepositoryId, tree.Key.Tree);
                var receipts = Read(path).Where(receipt => receipt.ExpiresAt >= now).ToList();
                foreach (var result in tree)
                {
                    var digest = result.Key.Digest();
                    var index = receipts.FindIndex(receipt => receipt.Key.Digest() == digest);
                    var existing = index < 0 ? null : receipts[index];
                    if (result.ExitCode == 0)
                    {
                        var receipt = new Contract.ReviewVerifyReceiptDto(
                            result.Key,
                            0,
                            Math.Max(0, result.DurationMs),
                            result.StartedAt,
                            result.FinishedAt,
                            result.StdoutSha256,
                            result.StderrSha256,
                            writer.ResultSha,
                            writer.AttemptId,
                            writer.ExecutorId,
                            writer.HostId,
                            now,
                            now + MaximumAge,
                            existing?.Conflicts);
                        if (existing is not null && existing.AttemptId == writer.AttemptId)
                        {
                            stored++;
                            continue;
                        }
                        if (existing is null) receipts.Add(receipt);
                        else receipts[index] = receipt;
                        stored++;
                    }
                    else if (existing is not null)
                    {
                        var recorded = existing.Conflicts ?? [];
                        if (existing.AttemptId != writer.AttemptId
                            && recorded.All(conflict => conflict.AttemptId != writer.AttemptId))
                        {
                            receipts[index] = existing with
                            {
                                Conflicts = recorded
                                    .Append(new(writer.AttemptId, writer.ExecutorId, result.ExitCode, now))
                                    .TakeLast(Contract.ReviewVerifyReceiptPolicy.MaximumConflicts)
                                    .ToArray(),
                            };
                            _logger.LogWarning(
                                "review-verify-receipt-conflict repository={RepositoryId} tree={Tree} step={StepId} "
                                + "greenAttempt={GreenAttempt} redAttempt={RedAttempt} exit={ExitCode}",
                                result.Key.RepositoryId, result.Key.TreeHash, result.Key.StepId,
                                existing.AttemptId, writer.AttemptId, result.ExitCode);
                        }
                        conflicts++;
                    }
                }
                Write(path, receipts);
            }
            SweepExpired(now);
        }
        return new(stored, conflicts);
    }

    private string PathFor(string repositoryId, string tree)
        => Path.Combine(
            _root!,
            Contract.ReviewVerifyReceiptPolicy.Hash(repositoryId)[..24],
            tree + ".json");

    private List<Contract.ReviewVerifyReceiptDto> Read(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            var file = JsonSerializer.Deserialize<ReceiptFile>(File.ReadAllText(path), Json);
            return file?.Receipts?.Where(receipt => Contract.ReviewVerifyReceiptPolicy.IsValidKey(receipt.Key)).ToList() ?? [];
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // A damaged file only costs reuse; the next publish rewrites it.
            _logger.LogWarning("review-verify-receipt-read-failed path={Path}: {Message}", path, exception.Message);
            return [];
        }
    }

    private void Write(string path, IReadOnlyList<Contract.ReviewVerifyReceiptDto> receipts)
    {
        if (receipts.Count == 0)
        {
            TryDelete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _writer.WriteJson(path, new ReceiptFile(FileVersion, receipts), Json);
    }

    /// <summary>Drops files whose every receipt expired, at most every few hours.</summary>
    private void SweepExpired(DateTime now)
    {
        if (now - _lastSweep < SweepInterval || !Directory.Exists(_root)) return;
        _lastSweep = now;
        foreach (var path in Directory.EnumerateFiles(_root!, "*.json", SearchOption.AllDirectories).ToArray())
        {
            var receipts = Read(path);
            var live = receipts.Where(receipt => receipt.ExpiresAt >= now).ToArray();
            if (live.Length == receipts.Count) continue;
            if (live.Length == 0) TryDelete(path);
            else _writer.WriteJson(path, new ReceiptFile(FileVersion, live), Json);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("review-verify-receipt-delete-failed path={Path}: {Message}", path, exception.Message);
        }
    }

    private sealed record ReceiptFile(int Version, IReadOnlyList<Contract.ReviewVerifyReceiptDto> Receipts);
}
