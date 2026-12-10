namespace AgentStudio.SecurityReview;

internal static class SecurityReviewRegistration
{
    internal static void AddSecurityReview(this IServiceCollection registrations)
    {
        registrations.AddSingleton<SecurityReviewService>();
    }
}
