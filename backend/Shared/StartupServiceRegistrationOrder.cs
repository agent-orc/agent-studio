namespace AgentStudio.Shared;

/// <summary>
/// Preserves order across feature registrations for hosted services, named
/// client options, and services with implementations in several features.
/// Positions are shared across features and leave room for inserting steps.
/// </summary>
internal sealed class StartupServiceRegistrationOrder
{
    private readonly SortedDictionary<int, Action> _registrations = [];

    internal void Add(int position, Action register) => _registrations.Add(position, register);

    internal void Apply()
    {
        foreach (var register in _registrations.Values)
            register();
    }
}
