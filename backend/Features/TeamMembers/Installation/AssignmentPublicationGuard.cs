namespace AgentStudio.TeamMembers;

// Card creation can take the lane lock while holding team member locks. Publication
// already holds the lane lock, so it must decline rather than wait for these locks.
internal sealed class AssignmentPublicationGuard(object gate, IDisposable? inner) : IDisposable
{
    internal static IDisposable? TryEnter(object gate, Func<IDisposable?>? acquire = null,
        Func<bool>? authorised = null)
    {
        if (!Monitor.TryEnter(gate)) return null;
        var acquired = false;
        try
        {
            if (authorised is not null && !authorised()) return null;
            var inner = acquire?.Invoke();
            if (acquire is not null && inner is null) return null;
            var guard = new AssignmentPublicationGuard(gate, inner);
            acquired = true;
            return guard;
        }
        finally
        {
            if (!acquired) Monitor.Exit(gate);
        }
    }

    public void Dispose()
    {
        inner?.Dispose();
        Monitor.Exit(gate);
    }
}
