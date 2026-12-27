using System.Text.Json.Serialization;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>How the latest recorded deploy of one production environment ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProductionDeployOutcome>))]
public enum ProductionDeployOutcome
{
    Succeeded,
    Unfinished,
    NotSuccessful,

    /// <summary>The running build is not the commit of the latest recorded deploy.</summary>
    RunsAnotherCommit,
}

/// <summary>Whether the production commit contains the current delivery of the card.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeliveryContainment>))]
public enum DeliveryContainment { Contained, NotContained, Unreadable }

/// <summary>What one source records about the full check of exactly one commit. No record is no entry.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FullCheckStatus>))]
public enum FullCheckStatus { Red, Unreadable, Green, Unfinished }

/// <param name="Name">The check as the timeline and the hold reason name it, such as "nightly post-merge run".</param>
public sealed record FullCheckFact(string Name, FullCheckStatus Status);

/// <summary>What the latest release entry of the card's timeline says about its current delivery.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EarlierRelease>))]
public enum EarlierRelease
{
    /// <summary>Nobody decided the release of this delivery yet.</summary>
    None,

    /// <summary>The release of this delivery was set before and is no longer in force.</summary>
    Released,

    /// <summary>The release of this delivery was taken back.</summary>
    TakenBack,
}

/// <param name="Environment">Name of the production environment, shown when the project has several.</param>
/// <param name="Checks">Every recorded full check of <paramref name="Commit"/>.</param>
public sealed record ProductionReleaseFacts(string Environment, string Commit, ProductionDeployOutcome Deploy,
    DeliveryContainment Delivery, IReadOnlyList<FullCheckFact> Checks)
{
    /// <summary>
    /// The check that decides, in the order of <see cref="FullCheckStatus"/>: a red or unreadable check
    /// outweighs a green one, and one green check is enough while another one still runs.
    /// </summary>
    [JsonIgnore]
    public FullCheckFact? DecidingCheck => Checks.OrderBy(check => check.Status).FirstOrDefault();
}

/// <summary>Facts about one finished, unreleased card that an open card waits for through a release gate.</summary>
/// <param name="Delivery">Commit of the card's current delivery, or null when none is recorded or readable.</param>
/// <param name="Production">One row for each production environment with a recorded deploy; null when the evidence is unreadable.</param>
public sealed record GreenDeployReleaseFacts(bool SettingOn, string? Delivery, EarlierRelease Earlier,
    IReadOnlyList<ProductionReleaseFacts>? Production);

/// <param name="Reason">One sentence: why the card is released, or the first condition that is not met.</param>
public sealed record GreenDeployReleaseVerdict(bool Releases, string ReasonCode, string Reason);

/// <summary>
/// AGT-5469: releases a finished card when its current delivery runs in
/// production and the full check of exactly that commit is green. Anything
/// missing, unreadable, unfinished or red holds the release. The policy decides
/// at most once for each delivery, so a person can take the release back.
/// </summary>
public static class GreenDeployReleasePolicy
{
    public const string ReleaseReason = "green-deploy";

    public static GreenDeployReleaseVerdict Decide(GreenDeployReleaseFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.SettingOn)
            return Hold("setting-off", "The project does not release finished cards after a green deploy.");
        if (string.IsNullOrWhiteSpace(facts.Delivery))
            return Hold("delivery-missing", "No delivery commit can be read for the card.");
        if (facts.Earlier == EarlierRelease.TakenBack)
            return Hold("release-taken-back", "A person took back the release of this delivery.");
        if (facts.Earlier == EarlierRelease.Released)
            return Hold("release-already-set", "The release of this delivery was already set once.");
        if (facts.Production is not { } production)
            return Hold("deploy-unreadable", "The production deploy records cannot be read.");
        if (production.Count == 0)
            return Hold("deploy-missing", "No production deploy is recorded for this project.");

        foreach (var row in production)
        {
            var commit = "production commit " + Short(row.Commit) + (production.Count > 1 ? $" in {row.Environment}" : "");
            var held = Deploy(row.Deploy, commit) ?? Contained(row.Delivery, commit, facts.Delivery) ?? Check(row, commit);
            if (held is not null) return held;
        }
        return new(true, ReleaseReason, $"Delivery {Short(facts.Delivery)} runs in "
            + string.Join(" and ", production.Select(row => $"production commit {Short(row.Commit)} with a green {row.DecidingCheck!.Name}")) + ".");
    }

    public static string Short(string commit) => commit.Length > 10 ? commit[..10] : commit;

    private static GreenDeployReleaseVerdict? Deploy(ProductionDeployOutcome outcome, string commit) => outcome switch
    {
        ProductionDeployOutcome.Succeeded => null,
        ProductionDeployOutcome.Unfinished => Hold("deploy-unfinished", $"The deploy of {commit} has not finished."),
        ProductionDeployOutcome.RunsAnotherCommit => Hold("deploy-superseded",
            $"The last recorded deploy is {commit}, but production runs another commit."),
        _ => Hold("deploy-failed", $"The deploy of {commit} did not finish successfully."),
    };

    private static GreenDeployReleaseVerdict? Contained(DeliveryContainment containment, string commit, string delivery)
        => containment switch
        {
            DeliveryContainment.Contained => null,
            DeliveryContainment.NotContained => Hold("delivery-not-live", $"Delivery {Short(delivery)} is not in {commit}."),
            _ => Hold("delivery-unreadable", $"Git cannot confirm that {commit} contains delivery {Short(delivery)}."),
        };

    private static GreenDeployReleaseVerdict? Check(ProductionReleaseFacts row, string commit) => row.DecidingCheck switch
    {
        { Status: FullCheckStatus.Green } => null,
        { Status: FullCheckStatus.Red } check => Hold("check-red", $"The {check.Name} of {commit} is red."),
        { Status: FullCheckStatus.Unfinished } check => Hold("check-unfinished", $"The {check.Name} of {commit} has not finished."),
        { } check => Hold("check-unreadable", $"The {check.Name} of {commit} cannot be read."),
        null => Hold("check-missing", $"No full check is recorded for {commit}."),
    };

    private static GreenDeployReleaseVerdict Hold(string code, string reason) => new(false, code, reason);
}
