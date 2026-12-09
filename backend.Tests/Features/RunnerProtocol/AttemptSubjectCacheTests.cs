using System.Text.Json;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4799: review subjects by digest were kept as bytes forever and parsed
/// on every read. The cache now keeps parsed subjects within a byte budget,
/// evicts the least recently used, and reads an evicted subject from its file.
/// </summary>
public sealed class AttemptSubjectCacheTests : IDisposable
{
    private const int Tasks = 40;
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "attempt-subject-cache-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void The_budget_holds_and_an_evicted_subject_reads_back_with_the_same_content()
    {
        const long budget = 8 * 1024;
        WriteSchema6Authority();
        // The first service externalizes every subject; a restart reads digests only.
        _ = NewService(subjectCacheBytes: null);
        var unbounded = NewService(subjectCacheBytes: null);
        var bounded = NewService(subjectCacheBytes: budget);

        var expected = Keys().ToDictionary(key => key, key => Subject(unbounded, key));
        foreach (var key in Keys()) Assert.Equal(expected[key], Subject(bounded, key));

        var afterPass = bounded.SubjectCache();
        Assert.Equal(budget, afterPass.BudgetBytes);
        Assert.True(afterPass.UsedBytes <= budget, $"{afterPass.UsedBytes} bytes cached over a {budget} byte budget.");
        Assert.InRange(afterPass.Entries, 1, Tasks - 1);
        Assert.True(afterPass.Evictions > 0);
        Assert.DoesNotContain(DigestOf("AGT-0000"), afterPass.KeysOldestFirst, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(DigestOf($"AGT-{Tasks - 1:D4}"), afterPass.KeysOldestFirst, StringComparer.OrdinalIgnoreCase);

        // AGT-0000 left the cache: the read opens its subject file again.
        Assert.Equal(expected["AGT-0000"], Subject(bounded, "AGT-0000"));
        var reread = bounded.SubjectCache();
        Assert.Equal(afterPass.Misses + 1, reread.Misses);
        Assert.True(reread.UsedBytes <= budget);

        // A hit returns the same content without a parse.
        Assert.Equal(expected["AGT-0000"], Subject(bounded, "AGT-0000"));
        Assert.Equal(reread.Hits + 1, bounded.SubjectCache().Hits);
    }

    [Fact]
    public void A_resolved_subject_does_not_share_its_evidence_list_with_the_cache()
    {
        WriteSchema6Authority();
        _ = NewService(subjectCacheBytes: null);
        var service = NewService(subjectCacheBytes: null);

        var first = service.GetTaskProjection("AGT-0001").CurrentReviewSubject!;
        var second = service.GetTaskProjection("AGT-0001").CurrentReviewSubject!;

        Assert.Equal(first.EvidenceDigestInputs, second.EvidenceDigestInputs);
        Assert.NotSame(first.EvidenceDigestInputs, second.EvidenceDigestInputs);
    }

    [Fact]
    public void The_memory_monitor_reads_the_subject_cache_with_its_budget()
    {
        WriteSchema6Authority();
        _ = NewService(subjectCacheBytes: null);
        var service = NewService(subjectCacheBytes: 16 * 1024);
        foreach (var key in Keys()) _ = Subject(service, key);

        var reading = Assert.Single(service.BoundedCaches(), cache => cache.Cache == "review-subjects");
        var statistics = service.SubjectCache();
        Assert.Equal(nameof(AttemptAuthorityService), reading.Owner);
        Assert.Equal(statistics.Entries, reading.Entries);
        Assert.Equal(statistics.UsedBytes, reading.EstimatedBytes);
        Assert.Equal(16 * 1024, reading.LimitBytes);
        Assert.Contains("attempt-authority.subjects", reading.OnMiss);
    }

    private static IEnumerable<string> Keys() => Enumerable.Range(0, Tasks).Select(index => $"AGT-{index:D4}");

    private static string Subject(AttemptAuthorityService service, string key)
        => JsonSerializer.Serialize(service.GetTaskProjection(key).CurrentReviewSubject, Web);

    /// <summary>The subject digest the externalized snapshot holds for a task.</summary>
    private string DigestOf(string key)
    {
        using var snapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, AttemptAuthorityService.RelativePath)));
        return snapshot.RootElement.GetProperty("currentSubjectByTask").GetProperty(key).GetProperty("digest").GetString()!;
    }

    private void WriteSchema6Authority()
    {
        var path = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var subjects = Enumerable.Range(0, Tasks).ToDictionary(
            index => $"AGT-{index:D4}",
            index => new
            {
                subjectId = $"subject-{index:D4}", repositoryId = "PROJ-002",
                expectedResultSha = $"result-{index:D4}", sourceRunAttemptId = $"run-{index:D4}",
                taskRequirementsHash = "requirements", reviewPolicyHash = "policy",
                evidenceDigestInputs = Enumerable.Range(0, 4).Select(item => $"evidence-{index}-{item}-" + new string('x', 64)).ToArray(),
                createdAt = Now,
            });
        var runs = Enumerable.Range(0, Tasks).Select(index => new
        {
            attemptId = $"run-{index:D4}", taskKey = $"AGT-{index:D4}", repositoryId = "PROJ-002",
            state = AttemptLifecycleState.Completed, lastFence = 1, authorityEpoch = 1,
            createdAt = Now, terminalAt = Now,
        }).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 6, authorityEpoch = 1, runAttempts = runs, reviewAttempts = Array.Empty<object>(),
            currentSubjectByTask = subjects,
        }, Web));
    }

    private AttemptAuthorityService NewService(long? subjectCacheBytes)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["AttemptAuthority:TerminalRetentionCount"] = "500",
            ["AttemptAuthority:SubjectCacheBytes"] = subjectCacheBytes?.ToString(),
        }).Build();
        return new AttemptAuthorityService(config, NullLogger<AttemptAuthorityService>.Instance, () => Now);
    }
}
