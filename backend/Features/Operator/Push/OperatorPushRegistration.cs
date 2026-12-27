namespace AgentStudio.Operator;

internal static class OperatorPushRegistration
{
    internal static void AddOperatorPush(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<VapidKeyStore>();
        registrations.AddSingleton<PushDeviceStore>();
        registrations.AddSingleton<WebPushSender>();
        registrations.AddSingleton<OperatorPushDevices>();
        registrations.AddSingleton<OperatorPushService>();
        registrationOrder.Add(1415, () => registrations
            .AddHttpClient(WebPushSender.ClientName, client => client.Timeout = WebPushSender.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            // The default loggers write the request address, which is the phone's secret endpoint.
            .RemoveAllLoggers());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1416, () => registrations.AddHostedService(sp => sp.GetRequiredService<OperatorPushService>()));
    }
}
