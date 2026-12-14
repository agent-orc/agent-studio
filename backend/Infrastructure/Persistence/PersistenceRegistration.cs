namespace AgentStudio.Infrastructure.Persistence;

internal static class PersistenceRegistration
{
    internal static void AddPersistence(this IServiceCollection registrations)
    {
        registrations.AddSingleton<AgentStudio.Infrastructure.Persistence.IAtomicJsonFileWriter, AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter>();
        registrations.AddSingleton<AgentStudio.Infrastructure.Persistence.IJsonlAppender, AgentStudio.Infrastructure.Persistence.JsonlAppender>();
    }
}
