namespace AgentStudio.Bus;

internal static class BusRegistration
{
    internal static void AddBus(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<AgentMessageBusStore>();
        registrations.AddSingleton<AgentMessageBusBridge>();
        registrationOrder.Add(720, () => registrations.AddHostedService<AgentMessageBusSeedHostedService>());
        registrations.AddSingleton<BusAggregationCache>();
    }
}
