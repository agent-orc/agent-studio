namespace AgentStudio.Search;

internal static class SearchRegistration
{
    internal static void AddSearch(this IServiceCollection registrations)
    {
        registrations.AddSingleton<GlobalSearchIndexes>();
        registrations.AddSingleton<GlobalSearchService>();
    }
}
