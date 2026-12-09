using AgentStudio.Diagnostics;
using AgentStudio.Security;
using AgentStudio.TaskServer.RootKeys;

namespace AgentStudio.Host;

internal static class HostStartupConfiguration
{
    internal static bool TryRunBackupOrRootKeyCommand(string[] args)
    {
        if (args is [StudioBackupCommand.Flag, .. var backupArgs])
        {
            Environment.ExitCode = StudioBackupCommand.Run(backupArgs, Console.Out, Console.Error);
            return true;
        }

        if (args is not [StudioRootKeyCommand.Flag, .. var rootKeyArgs]) return false;
        var builder = WebApplication.CreateBuilder([]);
        LoadLocalSettings(builder, [], underTestHost: false);
        Environment.ExitCode = StudioRootKeyCommand.Run(builder.Configuration, rootKeyArgs, Console.Out, Console.Error);
        return true;
    }

    internal static FileStream? AcquireRootKeyLease(IConfiguration configuration, bool connectorProfile)
    {
        if (connectorProfile || SecurityProfiles.IsPublicDemo(configuration)) return null;
        var directory = SecretStorePaths.SecurityRoot(configuration);
        OwnerOnlyAccess.CreateDirectory(directory);
        var lease = RootKeyRotation.Lock(directory, exclusive: false);
        try
        {
            new RootKeyRotation(directory).RequireIdle();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void LoadLocalSettings(WebApplicationBuilder builder, string[] args, bool underTestHost)
    {
        // Test hosts must not inherit machine-specific settings, including
        // WebApplicationFactory fixtures that use the default environment.
        if (builder.Environment.IsEnvironment("Test") || underTestHost)
            return;

        // The local file belongs above the base and environment JSON files,
        // while environment variables and command-line arguments retain their
        // normal higher precedence.
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddCommandLine(args);
    }

    internal static void ConfigureRequestBodyLimit(WebApplicationBuilder builder)
    {
        var publicDemoBodyCap = SecurityProfiles.IsPublicDemo(builder.Configuration);
        var maxRequestBodyBytes = builder.Configuration.GetValue<long>(
            publicDemoBodyCap ? "Security:PublicDemoMaxRequestBodyBytes" : "Security:MaxRequestBodyBytes",
            publicDemoBodyCap ? 16 * 1024 : 25 * 1024 * 1024);
        builder.Services.AddSingleton(new ArtifactRequestLimits(maxRequestBodyBytes));
        builder.WebHost.ConfigureKestrel(options =>
        {
            // Every public-demo mutation is denied at the edge. This tighter
            // default bounds the cost of a body reaching Kestrel first.
            options.Limits.MaxRequestBodySize = maxRequestBodyBytes;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        });
    }
}
