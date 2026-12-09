namespace AgentStudio.Security;

internal static class SecurityRegistration
{
    internal static void AddSecurity(
        this IServiceCollection registrations,
        string startupSecurityProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<NetworkedLoginAddressHealth>();
        registrations.AddSingleton(new StartupExecutionAdmission(startupSecurityProfile));
        registrations.AddSingleton<PublicDemoViewerSessionStore>();
        registrations.AddSingleton<AccessSecurityStore>();
        registrationOrder.Add(90, () => registrations.AddControlPlaneAudit().AddWorkloadIdentity());
        registrations.AddStudioHostIdentity();
        registrationOrder.Add(100, () => registrations.AddOperatorKillSwitch());
        registrations.AddSecurityPosture();
        registrationOrder.Add(110, () => registrations.AddBreakGlassWindows());
        registrations.AddSingleton<IUserDisplayNames>(sp => sp.GetRequiredService<AccessSecurityStore>());
        registrations.AddSingleton<AgentStudio.Security.PublicDemo.DemoReplayEpochLedger>();

        // SM-4: the operator policy step reads gate evidence to classify stage deploys and promotions (D2).
        registrations.AddSingleton<IOperatorGateEvidence, PostMergeGateEvidence>();
        // SM-5: approval requests of T2 operator requests notify the Owner through the operator feed and an optional push link.
        registrationOrder.Add(800, () => registrations.AddOperatorApprovals());
        registrations.AddSingleton<HostCertificateAuthority>();
    }
}
