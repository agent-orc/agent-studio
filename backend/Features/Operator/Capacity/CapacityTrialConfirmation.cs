namespace AgentStudio.Operator;

internal sealed record CapacityTrialConfirmation(string Digest, CapacityTrialComparison? Comparison = null);
