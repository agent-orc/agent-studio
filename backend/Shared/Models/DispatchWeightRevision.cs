namespace AgentStudio.Shared;

public sealed record DispatchWeightRevision(string Id, string Author, DateTimeOffset At, string? Reason,
    IReadOnlyDictionary<string, int> Weights, double Gate)
{
    public const string Setting = "dispatch.review.weights";
    public static DispatchWeightRevision Default => new("w1", "platform", DateTimeOffset.UnixEpoch,
        "DS-D7 B optimistic defaults", new Dictionary<string, int>
        {
            ["conflicts"] = 30, ["tokens"] = 25, ["rework"] = 10, ["forecast"] = 10,
            ["parallelism"] = 10, ["lead"] = 5, ["ownCost"] = 5, ["explanation"] = 5,
        }, 0.8);

    public static void Validate(IReadOnlyDictionary<string, int>? weights, double gate)
    {
        if (weights is null || weights.Count != Default.Weights.Count
            || Default.Weights.Keys.Any(key => !weights.ContainsKey(key))
            || weights.Values.Any(value => value is < 0 or > 100) || weights.Values.Sum() != 100
            || !double.IsFinite(gate) || gate is < 0.5 or > 1)
            throw new ArgumentException("Use all eight non-negative weights adding to 100 and a gate from 0.5 to 1.");
    }
}
