using System.Text.Json;
using AgentStudio.Shared;

namespace AgentStudio.Integration;

/// <summary>Operator-supplied suite results for a published candidate tree.</summary>
public sealed record ExternalPublishedVerification(
    string CandidateSha, string IntegrationBranch, string VerificationHost,
    string SuiteSummary, string LogHash, DateTime RecordedAtUtc);

public static class ExternalPublishedVerificationStore
{
    private static readonly FileVersionedReadCache<IReadOnlyList<ExternalPublishedVerification>> ReadCache = new(256);
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal const string FileName = "external-published-verifications.json";

    public static IReadOnlyList<ExternalPublishedVerification> Read(string? projectFolder)
    {
        if (string.IsNullOrWhiteSpace(projectFolder)) return [];
        return ReadCache.Read(Path.Combine(projectFolder, FileName), ReadFile) ?? [];
    }

    private static IReadOnlyList<ExternalPublishedVerification>? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            AgentStudio.Git.GitProcessTelemetry.RecordFileRead();
            return JsonSerializer.Deserialize<List<ExternalPublishedVerification>>(File.ReadAllText(path), Json)?.AsReadOnly();
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "ExternalPublishedVerificationStore: unreadable record");
            return null;
        }
    }

    public static bool Append(string projectFolder, ExternalPublishedVerification record)
    {
        lock (Gate)
        {
            var records = Read(projectFolder);
            if (records.Any(existing => existing.CandidateSha == record.CandidateSha
                && string.Equals(existing.IntegrationBranch, record.IntegrationBranch, StringComparison.OrdinalIgnoreCase)))
                return false;
            var path = Path.Combine(projectFolder, FileName);
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(projectFolder);
                File.WriteAllText(temporary, JsonSerializer.Serialize(records.Append(record).ToList(), Json));
                File.Move(temporary, path, overwrite: true);
                ReadCache.Invalidate(path);
                return true;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}
