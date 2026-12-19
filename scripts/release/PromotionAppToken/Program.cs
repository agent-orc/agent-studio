using AgentStudio.TaskServer.Contracts.GitHubApp;

using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var github = new GitHubAppClient(http, TimeProvider.System);
if (args is ["--revoke"])
{
    var issued = await Console.In.ReadLineAsync(budget.Token);
    if (string.IsNullOrWhiteSpace(issued)) return 2;
    try { return await github.RevokeInstallationTokenAsync(issued, budget.Token) ? 0 : 1; }
    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
    { return 1; }
}

var repository = GitHubRepositoryName.TryParse(Environment.GetEnvironmentVariable("PROMOTION_APP_REPOSITORY"));
if (args.Length != 2 || args[1] is not ("contents" or "workflows") || repository is null
    || GitHubRepositoryName.TryParse(args[0]) is not { } requested
    || !string.Equals(requested.Canonical, repository.Canonical, StringComparison.Ordinal)
    || !long.TryParse(Environment.GetEnvironmentVariable("PROMOTION_APP_ID"), out var appId) || appId <= 0
    || !long.TryParse(Environment.GetEnvironmentVariable("PROMOTION_APP_INSTALLATION_ID"), out var installationId)
    || installationId <= 0
    || Environment.GetEnvironmentVariable("PROMOTION_APP_KEY_FILE") is not { Length: > 0 } keyFile)
{
    Console.Error.WriteLine("The central promotion App or its repository binding is not configured.");
    return 2;
}

try
{
    var pem = await File.ReadAllTextAsync(keyFile, budget.Token);
    var actualInstallation = await github.FindRepositoryInstallationAsync(appId, pem, repository, budget.Token);
    if (actualInstallation != installationId)
    {
        Console.Error.WriteLine("The promotion App installation does not match the repository binding.");
        return 2;
    }

    var permissions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["metadata"] = "read",
        ["contents"] = "write",
    };
    if (args[1] == "workflows") permissions["workflows"] = "write";
    var token = await github.CreateInstallationTokenAsync(appId, pem, installationId, repository, permissions, budget.Token);
    Console.WriteLine(token.Value);
    return 0;
}
catch (Exception exception) when (exception is GitHubAppException or HttpRequestException or
    IOException or UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine("The central promotion App could not issue a repository token.");
    return 1;
}
