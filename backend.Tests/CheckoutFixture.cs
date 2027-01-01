using AgentStudio.TaskServer.Contracts.GitHubApp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentStudio.Tests;

internal static class CheckoutFixture
{
    // These hosts exercise repository identity on the wire. Give just the checkout
    // service the separate Task Server profile, where saving a URL issues no clone.
    internal static void WithoutAutomaticCheckout(this IWebHostBuilder builder)
        => Configure(builder, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskServer:BaseUrl"] = "http://task-server.test" }).Build(), null);

    // Keep the real failed checkout and retry paths. Git resolves the registered
    // address to a missing local repository, even on a host with Git credentials.
    internal static void UseMissingLocalOrigin(this IWebHostBuilder builder)
    {
        var missing = new Uri(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).AbsoluteUri;
        Configure(builder, null, new Dictionary<string, string?>
        {
            ["GIT_ALLOW_PROTOCOL"] = "file",
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = $"url.{missing}/.insteadOf",
            ["GIT_CONFIG_VALUE_0"] = "https://",
        });
    }

    private static void Configure(IWebHostBuilder builder, IConfiguration? configuration,
        IReadOnlyDictionary<string, string?>? environment)
    {
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ProjectRepositoryAccess>();
            services.AddSingleton(provider => new ProjectRepositoryAccess(
                provider.GetRequiredService<IProjectRepositoryAppCoverage>(), provider.GetRequiredService<GitHubAppBroker>(),
                configuration ?? provider.GetRequiredService<IConfiguration>(),
                provider.GetRequiredService<ILogger<ProjectRepositoryAccess>>(), environment, Path.GetTempPath()));
        });
    }
}
