namespace AgentStudio.Reports;

internal static class ReportsRegistration
{
    internal static void AddReports(this IServiceCollection registrations)
    {
        registrations.AddSingleton<ReportStore<AnalysisReport>>();
        registrations.AddSingleton<ReportStore<DriftReport>>();
    }
}
