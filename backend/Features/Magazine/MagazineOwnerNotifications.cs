using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Magazine;

/// <summary>Delivers the open ED-11 events using private receipts per owner.</summary>
internal sealed class MagazineOwnerNotifications(
    IConfiguration configuration, IAtomicJsonFileWriter writer, TimeProvider clock,
    MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces)
{
    internal const int BatchSize = 5;
    internal static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(1);

    internal sealed record SyncRequest(Guid ClientId, string[]? Displayed, string[]? Dismissed);
    internal sealed record Notice(string EventId, string Scope, string Slug, int Revision, string Title);
    private sealed record Receipt(Guid ClientId, DateTimeOffset ClaimUntil, bool Delivered = false, bool Dismissed = false);

    private readonly string _root = Path.Combine(MagazineStorePathPolicy.Root(configuration), ".owner-notifications");
    private readonly object _gate = new();

    internal static bool IsValid(SyncRequest request)
        => request.ClientId != Guid.Empty && ValidIds(request.Displayed) && ValidIds(request.Dismissed);

    private static bool ValidIds(string[]? ids)
        => ids is null || (ids.Length <= BatchSize && ids.All(id => id is { Length: > 0 and <= 256 }));

    internal IReadOnlyList<Notice> Sync(HttpContext context, string recipient, SyncRequest request)
    {
        var path = Path.Combine(_root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recipient))) + ".json");
        lock (_gate)
        {
            Directory.CreateDirectory(_root);
            using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var receipts = Read(path);
            var changed = false;
            var open = new List<MagazineOwnerAttentionEvent>();
            var displayed = (request.Displayed ?? []).ToHashSet(StringComparer.Ordinal);
            var dismissed = (request.Dismissed ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var scope in store.Scopes())
            {
                var access = MagazineAccess.Resolve(context, scope.ToString(), IamPermissions.MagazineRead, projects, workspaces);
                if (access.Refusal is not null || access.Scope != scope) continue;

                foreach (var article in store.OwnerAttention(scope))
                {
                    foreach (var attention in article.State.Events)
                    {
                        if (attention.Closure is not null)
                        {
                            changed |= receipts.Remove(attention.Id);
                            continue;
                        }

                        if (receipts.TryGetValue(attention.Id, out var receipt)
                            && receipt.ClientId == request.ClientId && !receipt.Dismissed)
                        {
                            var dismiss = dismissed.Contains(attention.Id);
                            if (dismiss || (!receipt.Delivered && displayed.Contains(attention.Id)))
                            {
                                receipts[attention.Id] = receipt with { Delivered = true, Dismissed = dismiss };
                                changed = true;
                            }
                        }

                        if (article.ArchivedAt is null) open.Add(attention);
                    }
                }
            }

            var now = clock.GetUtcNow();
            var owned = new List<MagazineOwnerAttentionEvent>();
            var available = new List<MagazineOwnerAttentionEvent>();
            foreach (var attention in open.OrderBy(evt => evt.At).ThenBy(evt => evt.Id, StringComparer.Ordinal))
            {
                var receipt = receipts.GetValueOrDefault(attention.Id);
                if (receipt?.Dismissed == true) continue;

                if (receipt?.ClientId == request.ClientId)
                    owned.Add(attention);
                else if (receipt is null || (!receipt.Delivered && receipt.ClaimUntil <= now))
                {
                    available.Add(attention);
                }
            }

            // Owned notices occupy the visible batch until dismissed or retired.
            // Renew the lease whenever an unacknowledged notice is sent. A lost
            // response can be recovered by another browser after the lease expires.
            var batch = owned.Concat(available).Take(BatchSize).ToArray();
            foreach (var attention in batch)
            {
                if (receipts.GetValueOrDefault(attention.Id)?.Delivered == true) continue;

                var renewed = new Receipt(request.ClientId, now + ClaimDuration);
                if (receipts.GetValueOrDefault(attention.Id) == renewed) continue;
                receipts[attention.Id] = renewed;
                changed = true;
            }

            if (changed) writer.WriteJson(path, receipts);
            else if (File.Exists(path)) AtomicJsonFileWriter.FlushDirectory(path);
            return batch.Select(evt => new Notice(evt.Id, evt.Scope, evt.Slug, evt.Revision, evt.Title)).ToArray();
        }
    }

    private static Dictionary<string, Receipt> Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Receipt>>(File.ReadAllText(path))
                ?? throw new JsonException("Magazine owner notification receipts must be a JSON object.");
        }
        catch (FileNotFoundException)
        {
            return new Dictionary<string, Receipt>(StringComparer.Ordinal);
        }
    }
}
