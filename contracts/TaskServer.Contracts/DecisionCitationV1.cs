using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DecisionCitationV1(string Ref, string Weight, string Quote)
{
    public const string Cited = "cited";
    public const string Decisive = "decisive";

    public bool IsValid() => !string.IsNullOrWhiteSpace(Ref) && Ref.Length <= 500
        && Weight is Cited or Decisive && !string.IsNullOrWhiteSpace(Quote) && Quote.Length <= 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool TryRead(JsonElement response, out IReadOnlyList<DecisionCitationV1>? citations)
    {
        citations = null;
        if (response.ValueKind != JsonValueKind.Object) return false;
        if (!response.TryGetProperty("citations", out var value)) return true;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 40) return false;
        try
        {
            citations = value.Deserialize<DecisionCitationV1[]>(Json);
            return citations?.All(citation => citation?.IsValid() == true) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
