namespace AgentStudio.Telemetry;

internal static class TelemetryRegistration
{
    internal static void AddTelemetry(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        StartupServiceRegistrationOrder registrationOrder)
    {
        // IP-15: OTLP intake and the built-in metrics and logs store per project environment.
        registrationOrder.Add(740, () => registrations.AddTelemetryIntake(hostConfiguration.GetValue<bool?>("Telemetry:Enabled") != false));
    }
}
