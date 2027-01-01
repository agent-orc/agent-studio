using System.Text.Json.Serialization;

namespace AgentStudio.Improvements;

/// <summary>Why a request is refused; the body of the 400 answer.</summary>
public sealed record ImprovementRefusal(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? KnownKeys = null);

/// <summary>Exactly one of the field to store and the refusal is set.</summary>
public sealed record ImprovementTargetDecision(TaskImprovement? Improvement, ImprovementRefusal? Refusal);

/// <summary>Pure rules for the loss and the target a card may name (AGT-5422).</summary>
public static class ImprovementTargetPolicy
{
    /// <summary><paramref name="newest"/> is the newest stored list of the project; it gives the start values.</summary>
    public static ImprovementTargetDecision Decide(SetImprovementRequest? request, ImprovementLossList? newest)
    {
        var key = request?.LossKey?.Trim() ?? "";
        if (!ImprovementLossBuilder.Keys.Contains(key, StringComparer.Ordinal))
            return Refuse($"Unknown lossKey '{key}'. Known keys: {string.Join(", ", ImprovementLossBuilder.Keys)}.",
                ImprovementLossBuilder.Keys);
        if (request!.TargetMinutesPerCard is not { } target || !double.IsFinite(target) || target < 0)
            return Refuse("targetMinutesPerCard must be a number of minutes, zero or more.");
        var improvement = WithStart(key, target, newest);
        if (target >= improvement.StartMinutesPerCard)
            return Refuse($"The target must be smaller than the newest value, {ImprovementEffectCalculator.Number(improvement.StartMinutesPerCard)} minutes per card on {newest!.Day:yyyy-MM-dd}.");
        return new(improvement, null);
    }

    /// <summary>The field to store for a loss and target that were checked before, with the start values of <paramref name="newest"/>.</summary>
    internal static TaskImprovement WithStart(string lossKey, double target, ImprovementLossList? newest)
    {
        var start = newest is null ? null : ImprovementEffectCalculator.MinutesPerCard(newest, lossKey);
        return new TaskImprovement
        {
            LossKey = lossKey, TargetMinutesPerCard = target,
            StartMinutesPerCard = start, StartDay = start is null ? null : newest!.Day,
        };
    }

    private static ImprovementTargetDecision Refuse(string error, IReadOnlyList<string>? knownKeys = null)
        => new(null, new ImprovementRefusal(error, knownKeys));
}
