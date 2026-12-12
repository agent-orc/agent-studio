using AgentStudio.DecisionRecords;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentStudio.TeamMembers;

internal sealed record AssignmentModelReply(string Model, long Input, long CachedInput, long Output,
    bool Completed, bool OutputLimitReached, string Text);

internal sealed class InstallationAssignmentModel(IConfiguration configuration, IHttpClientFactory clients,
    ModelInvocationPublisher? publisher = null, StudioDecisionStore? decisions = null, TimeProvider? clock = null)
{
    internal const string ClientName = "installation-assignment";
    private const string Responses = "https://api.openai.com/v1/responses";
    private string? Credential => (configuration["InstallationTeamMembers:AssignmentOpenAiApiKey"] ?? configuration["InstallationPersonas:AssignmentOpenAiApiKey"]);
    internal bool Configured => !string.IsNullOrWhiteSpace(Credential);

    internal async Task<long> CountAsync(AssignmentClaim claim, string input, CancellationToken ct)
    {
        using var json = await SendAsync(Responses + "/input_tokens", new { model = claim.Model, input }, ct);
        return json.RootElement.GetProperty("input_tokens").GetInt64();
    }

    internal async Task<AssignmentModelReply> GenerateAsync(AssignmentClaim claim, string input, int outputLimit,
        CancellationToken ct)
    {
        var payload = new
        {
            model = claim.Model, input, max_output_tokens = outputLimit, reasoning = new { effort = claim.Thinking },
            tools = Array.Empty<object>(), store = false, truncation = "disabled", service_tier = "default",
        };
        var time = clock ?? TimeProvider.System;
        var id = decisions?.Open(StudioDecisionWriter.Source("installation-assignment", claim.Key),
            claim.Project, "What should the installation assignment report?", time.GetUtcNow().UtcDateTime,
            claim.Card, "installation-assignment");
        using var capture = publisher?.Start("codex", claim.Model, claim.Thinking,
            new("team-member", null, claim.Project, claim.Card, claim.Key, ManifestId: "installation-assignment",
                ManifestRevision: claim.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TeamMember: "installation-assignment", DecisionId: id,
                Decider: id is null ? null : "installation-assignment"), input, "turn");
        using var json = await SendAsync(Responses, payload, ct, capture);
        var body = json.RootElement;
        capture?.ObserveSingleResponse(body);
        var status = body.GetProperty("status").GetString();
        capture?.Finish(status == "completed" ? "completed" : status == "cancelled" ? "cancelled" : "failed");
        if (id is not null)
            decisions!.Append(id, "provider-reply", StudioDecisionWriter.Step("assignment-response",
                time.GetUtcNow().UtcDateTime, status ?? "unavailable", null, "installation-assignment", "team-member"));
        var usage = body.GetProperty("usage");
        var text = string.Concat(body.GetProperty("output").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "message")
            .SelectMany(item => item.GetProperty("content").EnumerateArray())
            .Where(part => part.GetProperty("type").GetString() == "output_text")
            .Select(part => part.GetProperty("text").GetString()));
        return new(body.GetProperty("model").GetString()!, usage.GetProperty("input_tokens").GetInt64(),
            usage.GetProperty("input_tokens_details").GetProperty("cached_tokens").GetInt64(),
            usage.GetProperty("output_tokens").GetInt64(), status == "completed",
            body.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object
                && details.GetProperty("reason").GetString() == "max_output_tokens", text);
    }

    private async Task<JsonDocument> SendAsync(string url, object payload, CancellationToken ct,
        AgentStudio.CliHosting.ModelInvocationCapture? capture = null)
    {
        var credential = Credential;
        if (string.IsNullOrWhiteSpace(credential)) throw new InvalidOperationException("Assignment provider is unavailable.");
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        try
        {
            capture?.Started();
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        }
        catch (OperationCanceledException)
        {
            capture?.Finish("cancelled");
            throw;
        }
        catch
        {
            capture?.Finish("failed");
            throw;
        }
    }
}
