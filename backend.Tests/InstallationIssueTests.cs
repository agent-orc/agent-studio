extern alias TaskServerAssembly;

using AgentStudio.Magazine;
using AgentStudio.TeamMembers;
using OperatorJournalArticle = TaskServerAssembly::AgentStudio.TaskServer.OperatorJournalArticle;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class InstallationIssueTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "installation-issue-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Editions_follow_Berlin_deadlines_and_the_previous_local_week_across_DST()
    {
        var weekly = InstallationEdition.LatestDue(Now, true);
        Assert.Equal(Now, weekly.DueUtc);
        Assert.Equal(new DateTime(2026, 10, 18, 22, 0, 0, DateTimeKind.Utc), weekly.Period.StartUtc);
        Assert.Equal(169, (weekly.Period.EndUtc - weekly.Period.StartUtc).TotalHours);
        Assert.Equal(weekly.Date.AddDays(-7), InstallationEdition.LatestDue(Now.AddTicks(-1), true).Date);
        var daily = InstallationEdition.LatestDue(Now, false);
        Assert.Equal(Now.AddMinutes(-90), daily.DueUtc);
        Assert.Equal(daily.Date.AddDays(-1), InstallationEdition.LatestDue(daily.DueUtc.AddTicks(-1), false).Date);
    }

    [Fact]
    public void Rewording_keeps_age_and_reminder_while_recurrence_supersedes_the_old_id()
    {
        var first = new InstallationDecision("first", "type", "project", "card", Now.AddHours(-25),
            null, "urgent", "Review", "approve");
        var prior = InstallationDecisions.Reconcile(Now, [first, first], null, new HashSet<string>(), 0);
        Assert.Equal(1, prior.Pending);
        Assert.Equal(TimeSpan.FromHours(25), prior.OldestAge);
        Assert.Equal(first.Id, Assert.Single(prior.Reminders));

        var reminded = prior.Reminders.ToHashSet();
        var later = Now.AddHours(1);
        var reworded = InstallationDecisions.Reconcile(later,
            [first with { OpenedAtUtc = Now, Action = "Review again" }], prior, reminded, 0);
        Assert.Equal(TimeSpan.FromHours(26), reworded.OldestAge);
        Assert.Empty(reworded.Reminders);

        var newer = first with { Id = "recurrence", OpenedAtUtc = later, DueAtUtc = later };
        var rerun = InstallationDecisions.Reconcile(later, [newer], reworded, reminded, 0);
        Assert.Equal(newer.Id, Assert.Single(rerun.Reminders));
        Assert.Equal(newer.Id, Assert.Single(rerun.Exits).SupersededBy);
        Assert.Equal(0, rerun.UrgentPast24Hours);
    }

    [Fact]
    public void Unavailable_Dossier_preserves_its_occurrence_without_masking_a_card_closure()
    {
        const string point = "dossier|release|approval";
        var first = new InstallationDecision(point, InstallationDecision.DossierType, "alpha", "release",
            Now.AddDays(-2), null, "urgent", "Review", "approve");
        var second = first with { Project = "beta" };
        var card = first with { Id = "card-decision", Type = "card", Card = "task" };
        var initial = InstallationDecisions.Reconcile(Now, [first, second, card], null, new HashSet<string>(), 0);
        Assert.Equal(3, initial.Pending);
        Assert.Equal(3, initial.Reminders.Count);

        var missing = InstallationDecisions.Reconcile(Now.AddHours(1), [second], initial,
            initial.Reminders.ToHashSet(), 1, row => row.Project == first.Project && row.Type == first.Type);
        Assert.Equal(first, Assert.Single(missing.Unconfirmed));
        Assert.Equal(card.Id, Assert.Single(missing.Exits).Id);

        var recovered = InstallationDecisions.Reconcile(Now.AddHours(2), [second, first with { OpenedAtUtc = Now }],
            missing, initial.Reminders.ToHashSet(), 0);
        Assert.Equal(first.OpenedAtUtc, Assert.Single(recovered.Open, row => row.Project == first.Project).OpenedAtUtc);
        Assert.Empty(recovered.Reminders);
    }

    [Fact]
    public void Late_measurement_and_journal_receipt_append_once_and_keep_original_snapshot_and_links()
    {
        var edition = InstallationEdition.LatestDue(Now, false);
        var clock = new FakeTimeProvider(edition.DueUtc);
        var store = new MagazineStore(_root, clock);
        var source = new MagazineUpsertRequest("Source article", "Observed fact.", "revision one",
            "report", null, []);
        store.Upsert(MagazineScope.Installation, "source-report", source, "fixture", 0);
        var article = new OperatorJournalArticle("installation", "source-report", 1);
        var early = new InstallationRecordedDecision(1, edition.Period.CutoffUtc.AddMinutes(-1), "project", "first",
            "first-occurrence", "accept", "completed", article);
        var first = InstallationIssue.Compose(edition, [], [early], true, [], null);
        store.PublishInstallationIssue(first, "chief-of-staff", "fixture-chief");
        store.PublishInstallationIssue(first, "chief-of-staff", "fixture-chief");
        Assert.Single(store.History(MagazineScope.Installation, edition.Slug)!);
        var original = store.Get(MagazineScope.Installation, edition.Slug, 1)!.Body;
        Assert.Contains("Editor usage was zero", original);
        Assert.True(original.IndexOf("Missed and unmeasurable goals", StringComparison.Ordinal)
            < original.IndexOf("Decisions taken", StringComparison.Ordinal));
        Assert.Contains("/source-report/1", original);

        clock.Advance(TimeSpan.FromHours(1));
        store = new MagazineStore(_root, clock);
        store.Upsert(MagazineScope.Installation, "source-report", source with { Body = "revision two" }, "fixture", 1);
        var rule = InstallationMeasurements.Red;
        var goal = InstallationMeasurements.Evaluate(rule, edition.Period, clock.GetUtcNow().UtcDateTime,
            new MeasurementInput(121, null, 1, 1, true, null, ["exact-tip"]));
        var duty = new InstallationDutySnapshot(InstallationMeasurements.Integration, "fixture",
            edition.Period, "daily", "covered", [], Now.AddDays(1), [goal], []);
        var late = new TeamMemberOccurrenceReceipt("late-receipt", InstallationModelWatch.ScopeId,
            InstallationMeasurements.QualityRole, InstallationMeasurements.QualityRole, "1",
            edition.Period.CutoffUtc, clock.GetUtcNow().UtcDateTime, TeamMemberOccurrenceStates.Completed, "fact-only", [], null)
        { InstallationDuty = duty };
        var second = InstallationIssue.Compose(edition, [late], [early, early, early with
        {
            Cursor = 2,
            ReceiptId = "second",
            Article = article with { Revision = 2 },
        }], true, [], store.GetInstallationIssue(edition.Slug));
        store.PublishInstallationIssue(second, "chief-of-staff", "fixture-chief");
        store.PublishInstallationIssue(second, "chief-of-staff", "fixture-chief");

        Assert.Equal(2, store.History(MagazineScope.Installation, edition.Slug)!.Count);
        Assert.Equal(original, store.Get(MagazineScope.Installation, edition.Slug, 1)!.Body);
        Assert.Single(store.GetInstallationIssue(edition.Slug, 1)!.Recorded);
        var revised = store.GetInstallationIssue(edition.Slug, 2)!;
        Assert.Equal(2, revised.Recorded.Length);
        Assert.Equal([1, 2], revised.Articles.Select(reference => reference.Revision));
        var correction = store.Get(MagazineScope.Installation, edition.Slug, 2)!.Body;
        Assert.Contains("Correction recorded", correction);
        Assert.Contains(edition.Slug + "/1", correction);
        Assert.Contains("late-receipt", correction);
        Assert.Contains("actual 121 minutes", correction);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
