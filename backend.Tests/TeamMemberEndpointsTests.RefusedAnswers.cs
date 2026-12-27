using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5408: an answer with a wrong format gets one second try, and its text is kept.</summary>
public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "MachineBound")]
    public async Task First_wrong_format_keeps_the_run_claimed_and_the_second_answer_decides(bool corrected)
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        using var owner = await OwnerClientAsync(factory);
        var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
        var path = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var member = await CreateNoteTeamMember(owner, path + "/instances",
            new("improvement-scout", new(TeamMemberPlaces.Project, project.Id)));
        var security = services.GetRequiredService<AccessSecurityStore>();
        var enrolled = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "retry-runner", [RunnerScopes.Claim, RunnerScopes.Completion], null, null)).Code);
        using var runner = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        runner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", enrolled.Secret);
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var admitted = Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [member.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "manual:retry")],
            }, _ => new("ok", true, [enrolled.Runner.Id], true)));
        var grounds = occurrences.BuildGrounds(admitted, member, now);
        var claim = scheduling.Claim(project.WorkspaceId, admitted.Key, enrolled.Runner.Id, now,
            TeamMemberOccurrenceService.GroundsDigest(grounds), "model")!;
        occurrences.SaveGrounds(claim.ClaimToken!, grounds);
        TeamMemberOccurrenceReceipt Receipt() => scheduling.Receipts(project.WorkspaceId).Single(row => row.Key == claim.Key);
        Task<HttpResponseMessage> Complete(string answer, long input) => runner.PostAsJsonAsync("/api/runner/team-members/complete",
            new TeamMemberLeaseCompletion(enrolled.Runner.Id, project.WorkspaceId, claim.Key, claim.ClaimToken!, true, answer, input, 20, "model"));

        // 40 KB of two-byte letters: the cut at 16 KB must not split a letter.
        var refusedText = $$"""{"items":"{{new string('ä', 20 * 1024)}}"}""";
        using (var first = await Complete(refusedText, 100))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, first.StatusCode);
            Assert.Equal(new TeamMemberLeaseRefusal(false, "response-schema-invalid", true, "$.items: list expected"),
                await first.Content.ReadFromJsonAsync<TeamMemberLeaseRefusal>());
        }
        Assert.Equal((TeamMemberOccurrenceStates.Claimed, 120L), (Receipt().State, Receipt().Tokens));
        Assert.DoesNotContain(services.GetRequiredService<AgentMessageBusStore>().Query(_workspace, null,
            new AgentMessageQuery(CorrelationId: claim.Key)), message => message.Summary == "Team member occurrence failed");

        using (var second = await Complete(corrected ? """{"items":[]}""" : "{}", 250))
        {
            Assert.Equal(corrected ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, second.StatusCode);
            if (!corrected)
            {
                var refusal = await Body(second);
                Assert.Equal("response-schema-invalid", refusal.GetProperty("error").GetString());
                Assert.False(refusal.TryGetProperty("retry", out _));
            }
        }
        Assert.Equal(corrected ? (TeamMemberOccurrenceStates.Completed, null, 270L)
            : (TeamMemberOccurrenceStates.Failed, "response-schema-invalid", 270L), (Receipt().State, Receipt().Reason, Receipt().Tokens));
        Assert.Equal(corrected ? 1 : 0, (await ReadReportsAsync(owner, path)).Count(report => report.OccurrenceKey == claim.Key && report.IsCompleted));
        using (var late = await Complete("{}", 300))
            Assert.NotEqual(TeamMemberOccurrenceStates.Claimed, Receipt().State);

        var sheet = (await owner.GetFromJsonAsync<TeamMemberSheetV1>($"{path}/{member.TeamMemberId}/sheet"))!;
        var answers = Assert.Single(sheet.Sessions, row => row.Key == claim.Key).RefusedAnswers;
        Assert.Equal(corrected ? ["$.items: list expected"] : ["$.items: list expected", "$.items: list expected, field is missing"],
            answers.Select(answer => answer.Detail));
        var stored = await owner.GetAsync(answers[0].Url);
        Assert.Equal("text/plain", stored.Content.Headers.ContentType?.MediaType);
        var text = await stored.Content.ReadAsStringAsync();
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 16 * 1024 - 1, 16 * 1024);
        Assert.StartsWith(text, refusedText, StringComparison.Ordinal);
        using (var unknown = await owner.GetAsync($"{path}/{member.TeamMemberId}/refused-answers/{Guid.NewGuid():N}"))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // The stored text follows the rule of the member's reports: without workspace.read both are closed.
        var invitation = security.InviteUser(new InviteUserRequest("answer.viewer", "Answer Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        async Task ExpectAsync(HttpStatusCode expected)
        {
            foreach (var route in new[] { path + "/reports", answers[0].Url! })
                using (var response = await scoped.GetAsync(route))
                    Assert.Equal(expected, response.StatusCode);
        }
        await ExpectAsync(HttpStatusCode.OK);
        foreach (var binding in security.PrincipalBindings(IamPrincipalKind.User, invitation.User.Id).Bindings)
            security.RemoveBinding(binding.Id, "another-owner");
        await ExpectAsync(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(3_100, false)]
    public async Task Fleet_session_gets_a_second_try_only_inside_its_input_limit(long input, bool retries)
    {
        using var factory = BuildFactory();
        var (workspace, activation, now) = await ActivateFleetAsync(factory);
        var (occurrences, scheduling, _, _, _) = FleetStores(factory, workspace);
        var admitted = ScheduleFleet(scheduling, workspace, activation, now);
        var grounds = new TeamMemberGroundsV1(1, admitted.Key, activation.TeamMemberId, FleetOperatorPolicy.RoleId,
            workspace, activation.DescriptorRevision, activation.DescriptorDigest, [], admitted.TriggerRefs)
            { ActivationRevision = activation.ActivationRevision };
        var claim = scheduling.Claim(workspace, admitted.Key, "runner", now, TeamMemberOccurrenceService.GroundsDigest(grounds), "model")!;
        occurrences.SaveGrounds(claim.ClaimToken!, grounds);
        // A folder that takes no file must not stop the session.
        var folder = Path.Combine(_workspace, ".metadata", "team-member-grounds");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var completion = new TeamMemberLeaseCompletion("runner", workspace, claim.Key, claim.ClaimToken!,
            true, "[]", input, 20, "model", UsageMetered: true);
        try { Assert.Equal((false, "response-schema-invalid"), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default)); }
        finally
        {
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(retries ? "$: object expected" : null, occurrences.RetryDetail(completion));
        Assert.Null(occurrences.RetryDetail(completion with { ClaimToken = Guid.NewGuid().ToString("N") }));
        var receipt = Assert.Single(scheduling.Receipts(workspace));
        Assert.Equal(retries ? TeamMemberOccurrenceStates.Claimed : TeamMemberOccurrenceStates.Failed, receipt.State);
        Assert.Equal("$: object expected", Assert.Single(receipt.RefusedAnswers!).Detail);
        if (!retries) return;

        // A runner that ignores the retry: the time limit ends the run and its tokens stay counted.
        var expired = Assert.Single(scheduling.Sweep(workspace, now.AddMinutes(6), null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => new("ok", true, ["runner"], true)));
        Assert.Equal((TeamMemberOccurrenceStates.Failed, "team-member-lease-expired", input + 20),
            (expired.State, expired.Reason, expired.Tokens));
    }
}
