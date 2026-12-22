using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5338: the last failed lane attempt of one pending Dossier publication.
/// The worker reads it before each sweep so a restart does not repeat an
/// attempt on the same published tip.
/// </summary>
internal sealed record DossierPublicationAttempt
{
    public int Version { get; init; } = 1;

    /// <summary>Origin tip of the integration branch the attempt failed on.</summary>
    public string? PublishedTip { get; init; }

    public int Failures { get; init; }

    public string Error { get; init; } = "";

    public DateTimeOffset RecordedAtUtc { get; init; }
}

/// <summary>
/// Reads and writes <see cref="DossierPublicationAttempt"/> in the receipt's
/// integration folder, which lives as long as the receipt. A missing or
/// malformed file reads as "no failed attempt".
/// </summary>
internal static class DossierPublicationAttemptStore
{
    public const string FileName = "dossier-publication-attempt.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static DossierPublicationAttempt? Read(string integrationFolder)
    {
        var path = Path.Combine(integrationFolder, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<DossierPublicationAttempt>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "DossierPublicationAttemptStore: unreadable attempt record");
            return null;
        }
    }

    public static void Write(string integrationFolder, DossierPublicationAttempt attempt)
    {
        Directory.CreateDirectory(integrationFolder);
        new AtomicJsonFileWriter().Write(Path.Combine(integrationFolder, FileName), JsonSerializer.Serialize(attempt, Json));
    }
}
