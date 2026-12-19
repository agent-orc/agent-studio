using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.Security;
using AgentStudio.Tokens;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

internal sealed class HiringTrials(HiringStore store, PeoplePartner partner, GoalService goals, ITokenPricing pricing,
    IHttpClientFactory clients, IConfiguration configuration, IHostEnvironment environment, IHostApplicationLifetime lifetime,
    RuntimePromptService prompts, ILogger<HiringTrials> logger)
{
    internal const string ClientName = "hiring-trial";
    internal const string TemplateName = "hiring-trial.md";
    private const string Responses = "https://api.openai.com/v1/responses";

    internal HiringTrial Quote(HiringShortlist list, HiringCandidate candidate)
    {
        if (candidate.TrialUsd is not { } cost)
            throw new SecurityOperationException(503, "hiring-trial-unpriced", "A trial price is unavailable.");
        return store.Trial(list.Id, candidate.Id) ?? new("quoted", cost);
    }

    internal async Task<HiringTrial> RunAsync(TeamScope scope, HiringShortlist list, HiringCandidate candidate, decimal confirmedUsd)
    {
        var quote = Quote(list, candidate);
        if (quote.EstimatedUsd != confirmedUsd)
            throw new SecurityOperationException(409, "hiring-trial-quote-changed", "Confirm the current trial estimate.");
        if (quote.State != "quoted") return quote;

        var fixture = environment.IsEnvironment("Testing") || environment.IsEnvironment("Test")
            ? configuration["Hiring:LocalTrialEndpoint"] : null;
        var endpoint = fixture is null ? new Uri(Responses) : LocalEndpoint(fixture);
        var key = configuration["Hiring:OpenAiApiKey"] ?? configuration["InstallationTeamMembers:AssignmentOpenAiApiKey"];
        if (fixture is null && string.IsNullOrWhiteSpace(key))
            throw new SecurityOperationException(503, "hiring-trial-unavailable", "The trial provider is unavailable.");
        var prompt = Prompt(scope, list.Answers, candidate);
        if (!store.StartTrial(list.Id, candidate)) return Quote(list, candidate);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var result = quote with { State = "interrupted" };
        try
        {
            using var client = clients.CreateClient(ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new
                {
                    model = candidate.Model, input = prompt, max_output_tokens = PeoplePartner.TrialOutputTokens,
                    reasoning = new { effort = candidate.Level }, tools = Array.Empty<object>(),
                    store = false, truncation = "disabled", service_tier = "default",
                }),
            };
            if (fixture is null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await client.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
                cancellationToken: timeout.Token);
            var reply = body.RootElement;
            var usage = reply.GetProperty("usage");
            var input = usage.GetProperty("input_tokens").GetInt64();
            var output = usage.GetProperty("output_tokens").GetInt64();
            var price = pricing.EstimateRequest(reply.GetProperty("model").GetString(), input, output, 0, 0, input, partner.Now);
            var expected = pricing.EstimateRequest(candidate.Model, 1, 0, 0, 0, 1, partner.Now);
            var text = string.Join("\n", reply.GetProperty("output").EnumerateArray()
                .Where(item => item.GetProperty("type").GetString() == "message")
                .SelectMany(item => item.GetProperty("content").EnumerateArray())
                .Where(part => part.GetProperty("type").GetString() == "output_text")
                .Select(part => part.GetProperty("text").GetString()));
            if (reply.GetProperty("status").GetString() == "completed" &&
                input is > 0 and <= PeoplePartner.TrialInputTokens && output is > 0 and <= PeoplePartner.TrialOutputTokens &&
                price.ModelKnown && price.ModelId == expected.ModelId && price.Total <= confirmedUsd &&
                !string.IsNullOrWhiteSpace(text))
                result = result with { State = "completed", Report = CredentialRedactor.Redact(text[..Math.Min(text.Length, 8_000)]),
                    ActualUsd = price.Total };
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException
                or KeyNotFoundException or IOException or OperationCanceledException or FormatException)
        {
            logger.LogWarning("Hiring trial {Shortlist} {Candidate} was interrupted ({ErrorType}).",
                list.Id, candidate.Id, error.GetType().Name);
        }
        store.FinishTrial(list.Id, candidate.Id, result);
        return result;
    }

    private string Prompt(TeamScope scope, HiringAnswers answers, HiringCandidate candidate)
    {
        var evidence = partner.Projects(scope).Take(4).Select(project => new
        {
            name = project.DisplayName,
            goals = (goals.List(project.Id)?.Items ?? []).Where(goal => goal.State == "active").Take(4)
                .Select(goal => new { goal.Title, goal.State, goal.Measure }),
        });
        var context = new StringBuilder();
        foreach (var project in evidence)
        {
            var line = JsonSerializer.Serialize(project);
            if (Encoding.UTF8.GetByteCount(context.ToString()) + Encoding.UTF8.GetByteCount(line) > 1_000) break;
            context.Append(line).Append('\n');
        }
        return RenderPrompt(prompts, candidate.Role, answers, context.ToString());
    }

    internal static string RenderPrompt(RuntimePromptService prompts, string role, HiringAnswers answers, string context)
    {
        // The template ends with a line break after the evidence slot; the prompt itself ends with the evidence.
        var rendered = prompts.RenderUnrecorded(TemplateName, new Dictionary<string, string?>
        {
            ["candidate_role"] = role,
            ["focus"] = answers.Focus,
            ["limits"] = answers.Limits,
            ["project_evidence"] = context,
        });
        return rendered.EndsWith("\r\n", StringComparison.Ordinal) ? rendered[..^2]
            : rendered.EndsWith('\n') ? rendered[..^1] : rendered;
    }

    private static Uri LocalEndpoint(string fixture) =>
        Uri.TryCreate(fixture, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme == "http" && uri.UserInfo.Length == 0
            ? uri : throw new InvalidOperationException("The local trial endpoint must use loopback HTTP.");
}
