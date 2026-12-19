using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace AgentStudio.Tasks;

/// <summary>
/// Reuses delivery work across both incremental publications and full rescans.
/// The scanner can rehydrate an unchanged card as a new object during a rescan.
/// </summary>
internal sealed class DeliveryCardCache<T>(Func<TaskInfo, T> create) where T : class
{
    private readonly ConditionalWeakTable<TaskInfo, T> _snapshots = new();
    private readonly MemoryCache _cards = new(new MemoryCacheOptions { SizeLimit = 8192 });
    private readonly object _gate = new();

    public T Get(TaskInfo card) => _snapshots.GetValue(card, Resolve);

    private T Resolve(TaskInfo card)
    {
        var key = (card.TaskKey, card.WatchPath, card.FolderPath);
        lock (_gate)
        {
            var signature = DeliveryCardSignature.For(card);
            if (_cards.TryGetValue<Entry>(key, out var previous) && previous!.Signature == signature)
                return previous.Value;
            var memo = create(card);
            _cards.Set(key, new Entry(signature, memo), new MemoryCacheEntryOptions { Size = 1 });
            return memo;
        }
    }

    private sealed record Entry(string Signature, T Value);
}

internal static class DeliveryCardSignature
{
    private sealed record SnapshotSignature(string Value);
    private static readonly ConditionalWeakTable<TaskInfo, SnapshotSignature> Signatures = new();

    public static string For(TaskInfo card)
        => Signatures.GetValue(card, static item => new SnapshotSignature(
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                item.Id,
                item.Key,
                item.State,
                item.Phase,
                item.TaskJsonLength,
                item.TaskJsonWriteTicks,
                item.ProjectName,
                item.CreationSource,
                item.Mode,
                item.Kind,
                item.TaskType,
                item.RequiresIntegration,
                item.NoBranchExpected,
                item.IntegrationBranch,
                item.IntegrationRecords,
                item.CompletionClaim,
                item.Commits,
                item.Commit,
                item.Provenance,
                item.ParkedBlocker,
            }))))).Value;
}
