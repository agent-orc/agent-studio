using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;

namespace AgentStudio.Journal;

/// <param name="At">When the person last opened the journal.</param>
/// <param name="Since">When the visit before this one was; null for the first visit.</param>
internal sealed record JournalVisitState(DateTime At, DateTime? Since);

/// <summary>Opening the page again within half an hour continues the visit, so a reload keeps the line "New since your last visit".</summary>
internal static class JournalVisitPolicy
{
    internal static readonly TimeSpan SameVisit = TimeSpan.FromMinutes(30);

    internal static JournalVisitState Next(JournalVisitState? stored, DateTime now)
        => stored is null ? new(now, null)
            : now - stored.At < SameVisit ? new(now, stored.Since) : new(now, stored.At);
}

/// <summary>The last visit of each person, one small file per person in the installation's metadata.</summary>
internal sealed class JournalVisitStore(IConfiguration configuration, IAtomicJsonFileWriter writer, TimeProvider clock)
{
    private readonly object _gate = new();

    /// <summary>The person of the request: the signed-in user, or the one person of a local installation. Null for a service account.</summary>
    internal string? Person(HttpContext context)
        // A service account carries a synthetic human principal, so it is refused first.
        => context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null ? null
            : context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(human.Session.UserId)))
            : SecurityProfiles.IsLocal(configuration) ? "local" : null;

    internal JournalVisitState Visit(string person)
    {
        var path = Path.Combine(configuration["TaskRepository"] ?? throw new InvalidOperationException("TaskRepository is required."),
            ".metadata", "journal-visits", person + ".json");
        lock (_gate)
        {
            var next = JournalVisitPolicy.Next(Read(path), clock.GetUtcNow().UtcDateTime);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            writer.WriteJson(path, next);
            return next;
        }
    }

    private static JournalVisitState? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<JournalVisitState>(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // A damaged file only loses the line of one visit; the next write repairs it.
            return null;
        }
    }
}
