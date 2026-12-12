using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.DecisionRecords;

public sealed record StudioDecisionSource(string Kind, string Ref, string Revision, long? TokenCount = null,
    string? Project = null, string? Key = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static StudioDecisionSource Capture<T>(string kind, string reference, T input,
        string? revision = null, string? project = null, string? key = null, long? tokenCount = null) =>
        new(kind, reference, revision ?? "sha256:" + Convert.ToHexStringLower(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, Json))), tokenCount, project, key);
}

public sealed record StudioDecisionCitation(string Ref, string Weight, string Quote, bool MissingFromReadList);

public sealed record StudioDecisionInfluence(StudioDecisionSource Source, string Influence);
