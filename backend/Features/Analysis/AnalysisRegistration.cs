namespace AgentStudio.Analysis;

internal static class AnalysisRegistration
{
    internal static void AddAnalysis(this IServiceCollection registrations)
    {
        registrations.AddSingleton<RoadmapAlignmentReviewService>();
        registrations.AddSingleton<SteeringDocsSummaryDriftService>();
    }
}
