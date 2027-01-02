using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Hiring_quotes_a_tool_free_trial_and_only_an_owner_can_hire()
    {
        _clock.Advance(TimeSpan.FromDays(24));
        var provider = new HiringProvider();
        using var factory = BuildFactory(hiringTrialEndpoint: "http://127.0.0.1:8080/responses",
            configureServices: services => services.AddHttpClient(HiringTrials.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => provider));
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
        var projectRoute = $"/api/projects/{project.Id}/team";
        var route = projectRoute + "/hiring";
        var instances = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var lead = await CreateNoteTeamMember(owner, instances, new("cost-controller", new(TeamMemberPlaces.Project, project.Id)));
        await ReadOk(owner.PostAsJsonAsync(projectRoute + "/publish", new TeamEditorDraft(new(1, [lead.InstanceId!], [], []), null)));
        var brief = await Post<HiringBrief>("/brief", null);
        Assert.Equal("People partner", brief.Partner);
        Assert.NotNull(brief.Gap);
        var answers = brief.Suggested! with
        {
            RoleId = "documentation-editor", ReportsTo = lead.InstanceId!, RhythmDays = 1,
            Focus = "Reduce repeat review findings", Limits = "Never move a card.", WeeklyBudgetUsd = 2,
        };
        var shortlist = await Post<HiringShortlist>("/shortlist", answers);
        Assert.Equal(new[] { "lean", "balanced", "thorough" }, shortlist.Candidates.Select(candidate => candidate.Id));
        Assert.Equal(3, shortlist.Candidates.Select(candidate => candidate.Name).Distinct().Count());
        var candidate = shortlist.Candidates[1];
        var selection = new HiringSelection(shortlist.Id, candidate.Id);
        var approvals = services.GetRequiredService<AccessSecurityStore>();
        var invitation = approvals.InviteUser(new InviteUserRequest("hiring.viewer", "Hiring Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = approvals.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        scoped.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        scoped.DefaultRequestHeaders.Add("X-CSRF-Token", (await scoped.GetFromJsonAsync<AuthStatusResponse>("/api/auth/status"))!.CsrfToken!);
        using var denied = await scoped.PostAsJsonAsync(route + "/hire", selection);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var data = services.GetRequiredService<StudioDataRepository>();
        var before = data.ReadSnapshot(false).CommitSha;
        var activations = services.GetRequiredService<TeamMemberActivationStore>();
        var reports = services.GetRequiredService<TeamMemberReportStore>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var reportCount = reports.List(project.WorkspaceId).Count;
        var goalService = services.GetRequiredService<GoalService>();
        var priorGoals = goalService.List(project.Id)!.Count;
        var quote = await Post<HiringTrial>("/trial/quote", selection);
        Assert.Equal("quoted", quote.State);
        Assert.True(quote.EstimatedUsd > 0);
        Assert.Equal(0, provider.Calls);
        using var wrong = await owner.PostAsJsonAsync(route + "/trial", new { selection.Id, selection.Candidate, estimatedUsd = -1 });
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal(0, provider.Calls);
        var approval = new { selection.Id, selection.Candidate, quote.EstimatedUsd };
        var trial = await Post<HiringTrial>("/trial", approval);
        Assert.Equal("completed", trial.State);
        Assert.Contains("Sample", trial.Report);
        Assert.Equal(trial, await Post<HiringTrial>("/trial", approval));
        Assert.Equal(1, provider.Calls);
        Assert.Equal(before, data.ReadSnapshot(false).CommitSha);
        Assert.Equal(priorGoals, goalService.List(project.Id)!.Count);
        Assert.Single(activations.Instances(project.WorkspaceId));
        Assert.Equal(reportCount, reports.List(project.WorkspaceId).Count);
        Assert.Empty(scheduling.Receipts(project.WorkspaceId));

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var hired = await Post<HiringResult>("/hire", selection);
        Assert.Equal((candidate.Name, TeamMemberStates.Shadow), (hired.Member.Name, hired.Member.State));
        Assert.Contains(hired.Team.Definition.Relations, relation => relation == new TeamRelation(TeamRelation.ReportsTo, hired.Member.Id, lead.InstanceId!));
        var draft = Assert.Single(goalService.List(project.Id)!.Items, goal => goal.Owner == hired.Member.Handle);
        Assert.Equal((GoalContracts.Draft, answers.Focus), (draft.State, draft.Title));
        Assert.Equal(hired.Member.Id, (await Post<HiringResult>("/hire", selection)).Member.Id);
        Assert.False(approvals.HasLiveTeamMemberGrant(project.WorkspaceId, hired.Member.Id, "team-member.proposal.draft"));

        _clock.Advance(TimeSpan.FromDays(8));
        using var returningOwner = await OwnerClientAsync(factory);
        var member = activations.FindInstance(project.WorkspaceId, hired.Member.Id)!;
        Assert.True(approvals.HasLiveTeamMemberGrant(project.WorkspaceId, member.InstanceId!, "team-member.report.publish"));
        Assert.Equal(TeamMemberStates.Shadow, member.State);
        using var beforeReport = await returningOwner.PostAsJsonAsync(route + "/review", new HiringReview(member.InstanceId!, "absent", "keep"));
        Assert.Equal(HttpStatusCode.Conflict, beforeReport.StatusCode);

        var report = await RunRegularReport(member);
        await ReadOk(returningOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var adjust = await returningOwner.PostAsJsonAsync(route + "/review",
            new HiringReview(member.InstanceId!, report.Id, "adjust", "A0", 1, 2, "owner", "Never write settings."));
        Assert.True(adjust.IsSuccessStatusCode, await adjust.Content.ReadAsStringAsync());
        var adjusted = activations.FindInstance(project.WorkspaceId, member.InstanceId!)!;
        Assert.Equal(("A0", "owner", "Never write settings.", TeamMemberStates.Shadow),
            (adjusted.Attributes.Autonomy, adjusted.Hiring!.ReportsTo, adjusted.Hiring.Limits, adjusted.State));
        using var obsolete = await returningOwner.PostAsJsonAsync(route + "/review",
            new HiringReview(member.InstanceId!, report.Id, "keep"));
        Assert.Equal(HttpStatusCode.Conflict, obsolete.StatusCode);

        _clock.Advance(TimeSpan.FromDays(8));
        using var reviewingOwner = await OwnerClientAsync(factory);
        var eligible = await RunRegularReport(adjusted);
        await ReadOk(reviewingOwner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var keep = await reviewingOwner.PostAsJsonAsync(route + "/review", new HiringReview(member.InstanceId!, eligible.Id, "keep"));
        Assert.True(keep.IsSuccessStatusCode, await keep.Content.ReadAsStringAsync());
        var kept = activations.FindInstance(project.WorkspaceId, member.InstanceId!)!;
        Assert.Equal((TeamMemberStates.Active, "A0"), (kept.State, kept.Attributes.Autonomy));

        async Task<TeamMemberReportRecordV1> RunRegularReport(TeamMemberActivationV1 activation)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var receipt = Assert.Single(scheduling.Sweep(project.WorkspaceId, now, null, [activation],
                new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>(), _ => new("ok", true, ["runner"], true)));
            Assert.Equal("base-rhythm", receipt.WakeCause);
            var occurrence = services.GetRequiredService<TeamMemberOccurrenceService>();
            var grounds = occurrence.BuildGrounds(receipt, activation, now);
            var digest = TeamMemberOccurrenceService.GroundsDigest(grounds);
            var claimed = scheduling.Claim(project.WorkspaceId, receipt.Key, "runner", now, digest, candidate.Model)!;
            occurrence.SaveGrounds(claimed.ClaimToken!, grounds);
            var shadows = new TeamMemberOccurrenceResponseV1([])
            {
                Status = "watch", StatusReason = "Documentation needs review.",
                Figures = [new("Review rounds", 2, "rounds", "card:alpha-card"),
                    new("Draft goals", 1, "goals", "goals"), new("Test regressions", 0, "tests", "card:alpha-card")],
                WouldHaveDone = [new("card-move", "Move the documentation card."), new("message", "Notify the lead.")],
                ShadowNotes = ["Look for repeated review comments."],
            };
            var output = JsonSerializer.Serialize(shadows, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var completed = new TeamMemberLeaseCompletion("runner", project.WorkspaceId, receipt.Key, claimed.ClaimToken!,
                true, output, 100, 40, candidate.Model);
            Assert.Equal((true, null), await occurrence.CompleteAsync(completed, now, default));
            var published = Assert.Single(reports.List(project.WorkspaceId), row => row.OccurrenceKey == receipt.Key && row.IsCompleted);
            Assert.Equal("shadow", published.State);
            Assert.Equal(shadows.WouldHaveDone, published.WouldHaveDone);
            Assert.Equal(shadows.ShadowNotes, published.ShadowNotes);
            Assert.Empty(services.GetRequiredService<TeamMemberItemStore>().List(project.WorkspaceId));
            return published;
        }

        async Task<T> Post<T>(string path, object? body)
        {
            using var response = await owner.PostAsJsonAsync(route + path, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected sealed class HiringProvider : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Null(request.Headers.Authorization);
            var prompt = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.Equal(0, prompt.GetProperty("tools").GetArrayLength());
            Assert.False(prompt.GetProperty("store").GetBoolean());
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    status = "completed", model = prompt.GetProperty("model").GetString(),
                    usage = new { input_tokens = 200, output_tokens = 100 },
                    output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Sample documentation report." } } } },
                }),
            };
        }
    }
}
