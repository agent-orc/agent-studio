namespace AgentStudio.Clients;

internal static class ClientsRegistration
{
    internal static void AddClients(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ClientIdentityStore>();
        registrations.AddSingleton<HostTelemetryStore>();
        registrations.AddSingleton<HostStartAdmission>();
        registrations.AddSingleton<ApiHostDiskService>();
        registrationOrder.Add(210, () => registrations.AddHostedService(sp => sp.GetRequiredService<ApiHostDiskService>()));
    }
}
