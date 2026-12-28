namespace AgentStudio.MorningRound;

/// <summary>What stays the same about a widget. <paramref name="Route"/> holds <c>{project}</c> for the project id.</summary>
internal sealed record RoundWidgetDefinition(string Id, string Name, string Sentence, string SourceLabel, string Route);

/// <summary>A core role with its widgets. The first one is the default of the overview, the first <paramref name="ReportDefault"/> those of the report.</summary>
internal sealed record RoundRoleDefinition(string RoleId, int ReportDefault, IReadOnlyList<RoundWidgetDefinition> Widgets)
{
    internal bool Has(string? widgetId) => Widgets.Any(widget => widget.Id == widgetId);
}

/// <summary>The six roles of the morning round and all their widgets, in the order of the page.</summary>
internal static class RoundWidgetCatalog
{
    internal const string ChiefOfStaff = "chief-of-staff";
    internal const string ReleaseManager = "release-manager";
    internal const string Hosting = "deployment-hosting";
    internal const string QualityLead = "quality-lead";
    internal const string ReviewLead = "review-lead";
    internal const string CostController = "cost-controller";

    /// <summary>The most widgets a report shows.</summary>
    internal const int MaxReport = 4;

    private const string Deploy = "/projects/{project}/deploy";
    private const string Hosts = "/development/hosts";
    private const string CycleTime = "/projects/{project}/cycle-time";
    private const string Board = "/projects/{project}/board";
    private const string Usage = "/development/usage";

    internal static readonly IReadOnlyList<RoundRoleDefinition> Roles =
    [
        new(ChiefOfStaff, 3,
        [
            new("decision-clock", "Deadlines", "The answers that are due today.", "Decisions", "/decisions"),
            new("release-check", "Release check", "What is known about the release that waits.", "Deploy", Deploy),
            new("goals-state", "Goals", "Where the goals of the project stand.", "Goals", "/workspace/team/goals"),
        ]),
        new(ReleaseManager, 3,
        [
            new("cards-per-deploy", "Cards per deploy", "How many cards each of the last seven deploys brought.", "Deploy", Deploy),
            new("switch-time", "Time to switch", "Minutes from the start to the end of each of the last seven deploys.", "Deploy", Deploy),
            new("next-release", "Next release", "The cards that wait for the next deploy, by their deploy class.", "Deploy", Deploy),
        ]),
        new(Hosting, 3,
        [
            new("server-disk", "Disks", "Used space of the fullest disk of each server.", "Hosts", Hosts),
            new("server-load", "Load", "Processor load of the busiest server in the last 24 hours.", "Hosts", Hosts),
            new("spare-capacity", "If one server fails", "Minutes per check with all servers, and calculated with one less.", "Cycle time", CycleTime),
        ]),
        new(QualityLead, 4,
        [
            new("test-grid", "Test grid", "The tests of the last full run and how many of them are unstable.", "Board", Board),
            new("flaky-runs", "Unstable tests", "The last twelve full runs of the tests that failed and then passed on the same code.", "Board", Board),
            new("pass-rate", "Pass rate", "The green share of the tests in the last ten full runs.", "Board", Board),
            new("open-bugs", "Open bugs", "Open bugs at the end of each of the last eight days.", "Board", Board),
        ]),
        new(ReviewLead, 3,
        [
            new("review-queue", "Review queue", "How many hours each card has waited, the longest wait first.", "Board", Board),
            new("time-per-card", "Where a review spends its time", "Average minutes per card in the last seven days.", "Cycle time", CycleTime),
            new("queue-trend", "Queue over time", "The cards in review each morning of the last eight days.", "Board", Board),
        ]),
        new(CostController, 3,
        [
            new("week-quota", "Week quota", "Used share of the week quota per day, and the expected course until the reset.", "Usage", Usage),
            new("quota-split", "Where the quota goes", "The used points by kind of work, calculated from the tokens of the week.", "Usage", Usage),
            new("unused-quota", "Unused quota", "The share of the week quota that expired in each of the last seven weeks.", "Usage", Usage),
        ]),
    ];

    internal static RoundRoleDefinition? Find(string roleId) => Roles.FirstOrDefault(role => role.RoleId == roleId);

    internal static RoundWidgetDefinition Widget(string widgetId)
        => Roles.SelectMany(role => role.Widgets).First(widget => widget.Id == widgetId);
}
