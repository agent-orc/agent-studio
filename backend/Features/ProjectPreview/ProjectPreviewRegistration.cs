namespace AgentStudio.ProjectPreview;

internal static class ProjectPreviewRegistration
{
    internal static void AddProjectPreview(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        // Project URLs: read-only repo scan for suggestions + minimal dev-server spawn.
        registrations.AddSingleton<ProjectUrlDetectionService>();
        registrations.AddSingleton<IProjectUrlPortInspector, ProjectUrlPortInspector>();
        registrations.AddSingleton<ProjectUrlDestinationConnector>();
        registrations.AddSingleton(services => new ProjectUrlProcessService(
            services.GetRequiredService<ILogger<ProjectUrlProcessService>>(),
            services.GetRequiredService<IHttpClientFactory>(),
            services.GetRequiredService<ProjectUrlDestinationConnector>(),
            services.GetRequiredService<ProjectRegistry>().FindById,
            services.GetRequiredService<IProjectUrlPortInspector>(),
            services.GetRequiredService<IConfiguration>()));
        registrations.AddSingleton<IProjectUrlProcessStarter>(provider =>
            provider.GetRequiredService<ProjectUrlProcessService>());
        registrations.AddSingleton<IProjectUrlProcessStopper>(provider =>
            provider.GetRequiredService<ProjectUrlProcessService>());
        registrations.AddSingleton<ProjectUrlReadinessService>();
        // AGT-2180: bounded HTTP client shared by the readiness probe and the URL
        // diagnostics (an unconfigured named client would wait 100 s per probe).
        registrationOrder.Add(230, () =>
        {
            registrations.AddHttpClient("project-url-readiness", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(3);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentStudio-URLPreview/1.0");
            }).ConfigurePrimaryHttpMessageHandler(services =>
                services.GetRequiredService<ProjectUrlDestinationConnector>().CreateHandler(request =>
                    ProjectUrlDestinationConnector.ResolvePermission(services.GetRequiredService<ProjectRegistry>(),
                        services.GetRequiredService<ProjectUrlProcessService>(), request)));
        });
        registrationOrder.Add(240, () =>
        {
            registrations.AddHttpClient("project-url-preview", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(services =>
                services.GetRequiredService<ProjectUrlDestinationConnector>().CreateHandler(request =>
                    ProjectUrlDestinationConnector.ResolvePermission(services.GetRequiredService<ProjectRegistry>(),
                        services.GetRequiredService<ProjectUrlProcessService>(), request)));
        });
        registrations.AddSingleton<ProjectUrlPreviewAccess>();
    }
}
