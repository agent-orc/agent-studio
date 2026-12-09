namespace AgentRunner;

internal sealed class RunnerResultsPreparationException : Exception
{
    public RunnerResultsPreparationException(string message, Exception innerException)
        : base(message, innerException) { }
}
