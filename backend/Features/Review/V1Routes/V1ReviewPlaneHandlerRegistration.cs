namespace AgentStudio.Review;

/// <summary>
/// AGT-4991: the versioned review plane resolves one transient handler per
/// request. Each handler takes the collaborators of its own route; request
/// values and cancellation stay arguments of the route delegate.
/// </summary>
internal static class V1ReviewPlaneHandlerRegistration
{
    internal static IServiceCollection AddV1ReviewPlaneHandlers(this IServiceCollection registrations)
        => registrations
            .AddTransient<GetReviewProtocolHandler>()
            .AddTransient<CheckReviewProtocolCompatibilityHandler>()
            .AddTransient<RegisterReviewRunnerHandler>()
            .AddTransient<ReportCheckoutReadProbeHandler>()
            .AddTransient<ClaimHostQuotaHandler>()
            .AddTransient<ReportHostQuotaHandler>()
            .AddTransient<ReportRunnerCapabilitiesHandler>()
            .AddTransient<ReportRunnerCapabilityFailureHandler>()
            .AddTransient<ReportRunnerOutboxStatusHandler>()
            .AddTransient<GetReviewAttemptHandler>()
            .AddTransient<RenewReviewLeaseHandler>()
            .AddTransient<ReclaimReviewLeaseHandler>()
            .AddTransient<CleanupReviewAttemptHandler>()
            .AddTransient<GetRunResultHandoffHandler>()
            .AddTransient<RunScreenshotCatalog>()
            .AddTransient<ListRunArtifactsHandler>()
            .AddTransient<GetRunArtifactContentHandler>();
}
