using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;

namespace AgentStudio.Magazine;

/// <summary>Private high-water marks kept outside article heads and revision history.</summary>
internal sealed class MagazineReadStateStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private readonly string _root = Path.Combine(MagazineStorePathPolicy.Root(configuration), ".read-state");
    private readonly object _gate = new();

    public string? Reader(HttpContext context)
        => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            ? Path.Combine("users", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(human.Session.UserId))))
            : SecurityProfiles.IsLocal(configuration) ? "local" : null;

    public Dictionary<string, int> Read(string reader, MagazineScope scope)
        => ReadFile(StatePath(reader, scope));

    public int Acknowledge(string reader, MagazineScope scope, string slug, int revision)
    {
        var path = StatePath(reader, scope);
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Serialize read-modify-write even during a host overlap. A busy file is retryable.
            using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var state = ReadFile(path);
            var seen = state.GetValueOrDefault(slug);
            if (seen >= revision)
            {
                // A previous write may have renamed the file before its directory flush failed.
                AtomicJsonFileWriter.FlushDirectory(path);
                return seen;
            }
            state[slug] = revision;
            writer.WriteJson(path, state);
            return revision;
        }
    }

    private string StatePath(string reader, MagazineScope scope)
        => Path.Combine(_root, reader, scope.FolderName + ".json");

    private static Dictionary<string, int> ReadFile(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path))
                ?? throw new JsonException("Magazine reader state must be a JSON object.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }
}
