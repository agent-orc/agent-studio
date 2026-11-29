using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Shared;

namespace AgentStudio.Tags;

internal sealed record AutoTagReceipt(TagClassificationPrediction Prediction, AutoTagRoute Route,
    DateTimeOffset At, string? EscalationReason = null, bool Settled = true);

/// <summary>Validated predictions are independent of the apply journal and its tag preimages.</summary>
internal sealed class AutoTagReceiptStore(IConfiguration configuration)
{
    private readonly ConcurrentDictionary<string, AutoTagReceipt> _unflushed = new(StringComparer.Ordinal);
    private readonly string _root = Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required for auto-tag receipts."), "auto-tag", "receipts");

    private string ReceiptPath(string project, TagMaintenanceItem item, string digest)
    {
        var identity = TagMaintenancePolicy.Fingerprint(TagMaintenancePolicy.Encode(new { project, item.Kind, item.Id }));
        var version = TagMaintenancePolicy.Fingerprint(digest);
        return Path.Combine(_root, identity[..2], identity, version + ".json");
    }

    public AutoTagReceipt? Read(string project, TagMaintenanceItem item, string digest)
    {
        var path = ReceiptPath(project, item, digest);
        if (_unflushed.TryGetValue(path, out var pending))
        {
            Flush(path, pending);
            return pending;
        }
        return File.Exists(path)
            ? JsonSerializer.Deserialize<AutoTagReceipt>(File.ReadAllText(path), TagMaintenancePolicy.Json)
                ?? throw new InvalidOperationException("Auto-tag receipt is empty.")
            : null;
    }

    public void Save(string project, TagMaintenanceItem item, string digest, AutoTagReceipt receipt)
    {
        var path = ReceiptPath(project, item, digest);
        _unflushed[path] = receipt;
        Flush(path, receipt);
    }

    private void Flush(string path, AutoTagReceipt receipt)
    {
        new AtomicJsonFileWriter().Write(path, TagMaintenancePolicy.Encode(receipt));
        _unflushed.TryRemove(path, out _);
    }
}
