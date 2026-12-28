using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Improvements;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.Watcher;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the sessions and lessons use the controlled _clock.

/// <summary>AGT-5598: the Improvement scout proposes lessons, reads the decided ones and does not repeat a change that was taken back.</summary>
public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    [Fact]
    public async Task Two_sessions_leave_one_lesson_proposal_that_waits_for_the_owner()
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        SeedImprovementCard(factory, "ALP-8", "review.build", closed: true, liveDaysAgo: 60);
        Assert.EndsWith("The value rose. No lesson yet.", ClosedCheck(factory, member, "before"));

        await AnswerAsync(factory, member, "first", LessonItem("ALP-8", "try-other", "The first reason."));
        Assert.EndsWith("The value rose. Lesson waits for a decision.", ClosedCheck(factory, member, "between"));
        // Another session words the lesson and its subject differently.
        var second = await AnswerAsync(factory, member, "second", LessonItem("ALP-8", "standard", "Another reason.", "Build once."));

        var proposal = Assert.Single(Proposals(factory, project));
        Assert.Equal(("draft", "Lesson for ALP-8: try something else", "improvement-card:ALP-8:closed"),
            (proposal.State, proposal.Title, proposal.Evidence[0].Ref));
        Assert.StartsWith("Try something else: The first reason.", proposal.Body);
        Assert.Contains("Lesson not stored (improvement-lesson-not-open)", second.OpenItems[0].Body);
        Assert.Null(Card(factory, "ALP-8").Improvement!.Lesson);
    }

    [Fact]
    public async Task The_team_lead_accepts_a_lesson_and_the_owner_can_undo_it()
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        SeedImprovementCard(factory, "ALP-8", "review.build", closed: true);
        await AnswerAsync(factory, member, "first", LessonItem("ALP-8", "standard", "Reviews are shorter.", "Reviews reuse the build."));
        var proposal = Assert.Single(Proposals(factory, project));
        var basePath = $"/api/workspaces/{project.WorkspaceId}/team-members";
        using (var setup = await OwnerClientAsync(factory))
        {
            await ReadOk(setup.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            await ReadOk(setup.PostAsJsonAsync($"{basePath}/chief-of-staff/activate", new { }));
        }
        _clock.Advance(TimeSpan.FromDays(8));
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"{basePath}/renew-grants", new { }));
        Assert.Null(Card(factory, "ALP-8").Improvement!.Lesson);

        var session = factory.Services.GetRequiredService<AccessSecurityStore>()
            .MintTeamMemberOccurrenceSession(project.WorkspaceId, "chief-of-staff", "occ-lesson");
        using var manager = BearerClient(factory, session.Secret, "occ-lesson");
        var receipt = await ReadOk(PostWithSource(manager, $"{basePath}/chief-of-staff/operations/team-member.proposal.accept", "owner-chat",
            new { itemId = proposal.Id, reason = "The measured value supports it." }));

        var lesson = Card(factory, "ALP-8").Improvement!.Lesson!;
        Assert.Equal(("standard", "Reviews are shorter.", "Reviews reuse the build."), (lesson.Decision, lesson.Reason, lesson.StandardText));
        Assert.Contains(":chief-of-staff/session:", lesson.Author);
        Assert.Equal("accepted", Assert.Single(Proposals(factory, project)).State);
        // A lesson that keeps the change creates no card.
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("promotedTaskKey").ValueKind);

        await ReadOk(owner.PostAsJsonAsync($"{basePath}/manager-actions/{receipt.GetProperty("id").GetString()}/undo", new { }));
        Assert.Null(Card(factory, "ALP-8").Improvement!.Lesson);
        Assert.Equal("draft", Assert.Single(Proposals(factory, project)).State);
        Assert.Single(factory.Services.GetRequiredService<AccessSecurityStore>().ControlPlaneAudit
            .ReadNewest(entry => entry.Operation == ImprovementLessonService.RemoveAction, 5));
    }

    [Theory]
    [InlineData("ALP-8", "try-other", 201, null, "improvement-lesson-invalid")]
    [InlineData("ALP-8", "standard", 10, null, "improvement-lesson-invalid")]
    [InlineData("ALP-8", "taken-back", 10, null, "improvement-lesson-invalid")]
    [InlineData("ALP-7", "try-other", 10, null, "improvement-lesson-not-open")]
    [InlineData("ALP-9", "try-other", 10, null, "improvement-lesson-not-open")]
    public async Task A_refused_lesson_keeps_the_rest_of_the_answer(string card, string decision, int reason, string? standard, string code)
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        SeedImprovementCard(factory, "ALP-7", "coding.tests", closed: false);
        SeedImprovementCard(factory, "ALP-8", "review.build", closed: true);
        SeedImprovementCard(factory, "ALP-9", "coding.other", closed: true, lesson: Lesson("standard", 1));

        var report = await AnswerAsync(factory, member, "refused", LessonItem(card, decision, new string('r', reason), standard),
            ScoutDraft("Plain proposal", null, draftCard: false));

        Assert.Equal("Plain proposal", Assert.Single(Proposals(factory, project)).Title);
        Assert.Contains($"Lesson not stored ({code})", report.OpenItems[0].Body);
    }

    [Fact]
    public async Task A_taken_back_lesson_carries_a_draft_card_under_the_normal_rules()
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        StoreLosses(factory, project);
        SeedImprovementCard(factory, "ALP-8", "coding.build", closed: true);
        SeedImprovementCard(factory, "ALP-9", "coding.tests", closed: true);

        var report = await AnswerAsync(factory, member, "taken-back",
            LessonItem("ALP-8", "taken-back", "The value rose.", improvement: new { lossKey = "coding.build", targetMinutesPerCard = 20 }),
            LessonItem("ALP-9", "taken-back", "The value rose.", improvement: new { lossKey = "coding.tests", targetMinutesPerCard = 99 }));

        var proposal = Assert.Single(Proposals(factory, project));
        Assert.Equal((true, "Remove the change", "ALP-8", new SetImprovementRequest("coding.build", 20)),
            (proposal.DraftCard, proposal.DraftTitle, proposal.Lesson!.Card, proposal.Improvement));
        Assert.Contains("Draft card not stored (improvement-target-missing)", report.OpenItems[0].Body);
    }

    [Fact]
    public async Task Scout_grounds_hold_the_lessons_of_90_days_newest_first_within_1500_bytes()
    {
        using var factory = BuildFactory();
        var (_, member) = await ScoutAsync(factory);
        // The order of the keys differs from the order of the lessons.
        foreach (var (key, days) in new[] { ("ALP-1", 30), ("ALP-2", 1), ("ALP-3", 89), ("ALP-4", 5), ("ALP-5", 91), ("ALP-6", 60) })
            SeedImprovementCard(factory, key, "coding.build", closed: true, liveDaysAgo: 120, lesson: Lesson("taken-back", days, new string('r', 200)));

        var grounds = Grounds(factory, member, "lessons").Grounds;

        var lessons = grounds.Sources.Where(source => source.Kind == ImprovementScoutLessons.SourceKind).ToArray();
        string[] expected = ["improvement-lesson:ALP-2", "improvement-lesson:ALP-4", "improvement-lesson:ALP-1", "improvement-lesson:ALP-6", "improvement-lesson:ALP-3"];
        Assert.InRange(lessons.Length, 2, 4);
        Assert.Equal(expected.Take(lessons.Length), lessons.Select(source => source.Ref));
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(lessons, ScoutJson).Length, 1, 1_500);
        Assert.All(expected.Skip(lessons.Length), reference => Assert.Contains(reference, grounds.OmittedSources));
        Assert.DoesNotContain("improvement-lesson:ALP-5", grounds.OmittedSources);
        Assert.StartsWith("ALP-2 ALP-2 title; coding.build: taken-back. rrr", lessons[0].Summary);
    }

    [Theory]
    [InlineData("taken-back", null, false)]
    [InlineData("taken-back", "old", false)]
    [InlineData("taken-back", "new", true)]
    [InlineData("standard", null, true)]
    public async Task A_draft_that_repeats_a_change_that_was_taken_back_needs_new_evidence(string decision, string? evidence, bool stored)
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        StoreLosses(factory, project);
        // The check of ALP-6 closed 12 days ago and that of ALP-7 2 days ago; the lesson is 5 days old.
        SeedImprovementCard(factory, "ALP-6", "coding.lint", closed: true, liveDaysAgo: 20);
        SeedImprovementCard(factory, "ALP-7", "coding.e2e", closed: true, liveDaysAgo: 10);
        SeedImprovementCard(factory, "ALP-8", "coding.model", closed: true, liveDaysAgo: 30, lesson: Lesson(decision, 5));

        var cited = evidence switch { "old" => "improvement-card:ALP-6:closed", "new" => "improvement-card:ALP-7:closed", _ => null };
        var report = await AnswerAsync(factory, member, "repeat",
            ScoutDraft("Faster builds", new { lossKey = "coding.build", targetMinutesPerCard = 20 }, modelCard: "alp-8", cited: cited));

        Assert.Equal(stored, Proposals(factory, project).Count == 1);
        Assert.Equal(!stored, report.OpenItems[0].Body.Contains("Draft card not stored (improvement-already-rejected): Faster builds. ALP-8 was taken back"));
    }

    [Fact]
    public async Task Only_the_right_to_edit_cards_writes_a_lesson()
    {
        using var factory = BuildFactory();
        RegisterAlpha(factory);
        SeedImprovementCard(factory, "ALP-8", "review.build", closed: true);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        async Task<(HttpStatusCode Status, string Body)> Write(string name, string role)
        {
            var invite = security.InviteUser(new InviteUserRequest(name, name, "", null, [new IamGrantRequest(role, IamScope.ForProject("alpha"))]));
            var session = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
            var person = security.AuthenticateSession(session.SessionToken)!;
            // Studio refuses every request of a role that needs a second factor until one is registered.
            if (person.Session.SecondFactorEnrollmentOnly)
                security.ConfirmTotpEnrollment(person, SecondFactorCodes.CurrentTotp(security.BeginTotpEnrollment(person), _clock.GetUtcNow().UtcDateTime));
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
            client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
            client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session.SessionToken}");
            client.DefaultRequestHeaders.Add("X-CSRF-Token", session.CsrfToken);
            using var response = await client.PutAsJsonAsync("/api/tasks/ALP-8/improvement/lesson?project=alpha",
                new { decision = "try-other", reason = "No gain." });
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        // The Product role edits cards in Backlog and Ready only; a measured card is finished.
        foreach (var (name, role) in new[] { ("alpha.viewer", IamRoles.Viewer), ("alpha.product", IamRoles.Contributor) })
        {
            var refused = await Write(name, role);
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.Contains("role-denied", refused.Body);
        }
        Assert.Null(Card(factory, "ALP-8").Improvement!.Lesson);
        var written = await Write("alpha.developer", IamRoles.Developer);
        Assert.True(written.Status == HttpStatusCode.OK, written.Body);
        Assert.Equal("human:alpha.developer", Card(factory, "ALP-8").Improvement!.Lesson!.Author);
    }

    private TaskImprovementLesson Lesson(string decision, int daysAgo, string reason = "It cost more than it saved.") => new()
    {
        Decision = decision, Reason = reason, StandardText = decision == "standard" ? "Build once." : null,
        Author = "human:owner", AtUtc = _clock.GetUtcNow().UtcDateTime.AddDays(-daysAgo),
    };

    private static object LessonItem(string card, string decision, string reason, string? standardText = null, object? improvement = null) => new
    {
        kind = "proposal", title = "What " + reason[..1], body = "The figures of both weeks.", project = "alpha",
        evidence = new[] { new { @ref = "dossier:AGT-1" } }, impact = 3, urgency = 2, confidence = 0.5, fingerprintKey = reason,
        lesson = new { card, decision, reason, standardText }, goalKeys = Array.Empty<string>(),
        draftCard = improvement is not null, improvement, dossierKey = improvement is null ? null : "AGT-1",
        dossierSection = improvement is null ? null : "plan", draftTitle = improvement is null ? null : "Remove the change",
        draftPrompt = improvement is null ? null : "Revert it.",
    };

    private string ClosedCheck(WebApplicationFactory<Program> factory, TeamMemberActivationV1 member, string trigger)
        => Assert.Single(Grounds(factory, member, trigger).Grounds.Sources, source => source.Ref == "improvement-card:ALP-8:closed").Summary;

    private static IReadOnlyList<TeamMemberItemV1> Proposals(WebApplicationFactory<Program> factory, ProjectRecord project)
        => factory.Services.GetRequiredService<TeamMemberItemStore>().List(project.WorkspaceId)
            .Where(item => item.Kind == TeamMemberItemKinds.Proposal).ToList();

    private TaskInfo Card(WebApplicationFactory<Program> factory, string key)
        => factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, Path.Combine(_workspace, "projects", "alpha"))!;
}
