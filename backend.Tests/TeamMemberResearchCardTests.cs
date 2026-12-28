using System.Net;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TeamMemberResearchCardTests(MagazineEndpointTests.Host host)
    : IClassFixture<MagazineEndpointTests.Host>
{
    private const string TeamMember = "security-officer";
    private ProjectRegistry Projects => host.Services.GetRequiredService<ProjectRegistry>();
    private TaskScannerService Scanner => host.Services.GetRequiredService<TaskScannerService>();
    private string Root(string workspace) => $"/api/workspaces/{workspace}/team-members";
    private string PathFor(string teamMember = TeamMember) => $"{Root(host.AlphaWorkspaceId)}/{teamMember}/research-card";
    private TeamMemberResearchCardRequest Request(string? project = null)
        => new(project ?? host.AlphaId, new(2026, 11, 21), new(2026, 11, 27), Guid.NewGuid());

    [Fact]
    public async Task Concurrent_retries_return_one_ready_research_card_and_a_new_commission_gets_its_own_key()
    {
        var project = Projects.EnsureProjectForStorage(Path.Combine(host.Workspace, "projects", "second-alpha"),
            "Second Alpha", host.AlphaWorkspaceId, host.Clock);
        var picker = await host.Send("GET", $"{Root(host.AlphaWorkspaceId)}/research-card-projects", null, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, picker.Status);
        using var options = JsonDocument.Parse(picker.Body);
        Assert.Contains(options.RootElement.EnumerateArray(), row => row.GetProperty("id").GetString() == host.AlphaId);
        Assert.Contains(options.RootElement.EnumerateArray(), row => row.GetProperty("id").GetString() == project.Id);
        Assert.DoesNotContain(options.RootElement.EnumerateArray(), row => row.GetProperty("id").GetString() == host.BetaId);

        var request = Request(project.Id);
        var replies = await Task.WhenAll(Send(request), Send(request));
        var key = Key(replies[0]);
        Assert.Equal(key, Key(replies[1]));
        Assert.Equal(key, Key(await Send(request)));
        var task = Assert.Single(Scanner.ScanWatchPathRaw(project.StorageLocation));
        Assert.Equal(key, task.Key);
        Assert.Equal(TaskStates.Ready, task.State);
        Assert.Equal(TaskModes.Research, task.Mode);
        Assert.False(task.AllowWebAccess);
        Assert.True(task.NoBranchExpected);
        var declaration = Assert.IsType<AgentStudio.TaskServer.Contracts.MagazineDeliverableDeclaration>(task.MagazineDeliverable);
        Assert.Equal(($"workspace:{host.AlphaWorkspaceId}", TeamMember, TeamMember),
            (declaration.Scope, declaration.TeamMemberId, declaration.RoleId));
        Assert.Equal((request.Start, request.End), (declaration.ReportingWindow!.Start, declaration.ReportingWindow.End));
        var prompt = File.ReadAllText(Path.Combine(task.FolderPath, "prompt.md"));
        var catalogue = host.Services.GetRequiredService<TeamMemberCatalogue>();
        Assert.Contains(catalogue.Find(TeamMember)!.Descriptor.Charter, prompt, StringComparison.Ordinal);
        foreach (var expected in new[] { "2026-11-21 to 2026-11-27", "Evidence limits", "security.code",
                     "results/report.html", "results/article.md", "results/article.json", "results/items.json" })
            Assert.Contains(expected, prompt, StringComparison.Ordinal);

        var team = host.Services.GetRequiredService<TeamMemberActivationStore>().List(host.AlphaWorkspaceId);
        Assert.Null(team.TeamMembers.Single(entry => entry.Id == TeamMember).Activation);
        Assert.Null(host.Services.GetRequiredService<AccessSecurityStore>().FindTeamMemberPrincipal(host.AlphaWorkspaceId, TeamMember));
        Assert.Empty(host.Services.GetRequiredService<TeamMemberSchedulingService>().Receipts(host.AlphaWorkspaceId)
            .Where(receipt => receipt.TeamMemberId == TeamMember));

        Assert.Equal(HttpStatusCode.Conflict, (await Send(request with { End = request.End.AddDays(7) })).Status);
        var later = request with { Start = request.Start.AddDays(7), End = request.End.AddDays(7), RequestId = Guid.NewGuid() };
        Assert.NotEqual(key, Key(await Send(later)));
        Assert.Equal(2, Scanner.ScanWatchPathRaw(project.StorageLocation).Count);
    }

    [Fact]
    public async Task Retry_after_a_storage_failure_creates_and_confirms_one_card()
    {
        var project = Projects.EnsureProjectForStorage(Path.Combine(host.Workspace, "projects", "failure-alpha"),
            "Failure Alpha", host.AlphaWorkspaceId, host.Clock);
        var next = project.NextTaskKeySeq;
        var obstructed = TaskStorageLayout.JobDir(project.StorageLocation, next, $"{project.ShortCode}-{next}");
        Directory.CreateDirectory(Path.GetDirectoryName(obstructed)!);
        File.WriteAllText(obstructed, "Block the first card folder.");
        var request = Request(project.Id);
        try
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await Send(request)).Status);
        }
        finally
        {
            File.Delete(obstructed);
        }

        var key = Key(await Send(request));
        Assert.Equal(key, Key(await Send(request)));
        Assert.Equal(key, Assert.Single(Scanner.ScanWatchPathRaw(project.StorageLocation)).Key);
    }

    [Fact]
    public async Task Refused_commissions_leave_no_card()
    {
        var request = Request();
        var alpha = Projects.FindById(host.AlphaId)!;
        var before = Scanner.ScanWatchPathRaw(alpha.StorageLocation).Count;
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(request with { ProjectId = host.BetaId })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(request with { Start = request.End.AddDays(1) })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send("POST", PathFor("unknown"), request, host.OwnerSession)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send("POST", PathFor(), request, host.AlphaViewerSession)).Status);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        const string username = "research.admin";
        var member = security.CreateUser(new CreateUserRequest(username, username, StudioRoles.Operator, [host.AlphaId], null));
        var login = security.Login(username, member.TemporaryPassword, username + "|test");
        security.ChangePassword(security.AuthenticateSession(login.SessionToken)!,
            new ChangePasswordRequest(member.TemporaryPassword, "a scoped research test passphrase"));
        var session = new MagazineEndpointTests.Session(login.SessionToken, login.CsrfToken);
        var denied = await host.Send("POST", PathFor(), request, session);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Contains("magazine-scope-denied", denied.Body, StringComparison.Ordinal);

        var workspace = host.Services.GetRequiredService<WorkspaceRegistry>().Create("Empty workspace", clock: host.Clock);
        var picker = await host.Send("GET", $"{Root(workspace.Id)}/research-card-projects", null, host.OwnerSession);
        Assert.Equal(HttpStatusCode.OK, picker.Status);
        Assert.Equal("[]", picker.Body);
        Assert.Equal(before, Scanner.ScanWatchPathRaw(alpha.StorageLocation).Count);
    }

    [Fact]
    public async Task Retired_catalogue_entry_is_ineligible()
    {
        const string teamMember = "documentation-editor";
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.AuthenticateSession(host.OwnerSession.Token)!;
        var secret = security.BeginTotpEnrollment(owner);
        var code = SecondFactorCodes.CurrentTotp(secret, host.Clock.GetUtcNow().UtcDateTime);
        var recovery = security.ConfirmTotpEnrollment(owner, code);
        var activate = $"{Root(host.AlphaWorkspaceId)}/{teamMember}/activate";
        await security.ConfirmRequestAsync(owner, recovery[0], HttpMethod.Post, activate, new { });
        var activated = await host.Send("POST", activate, new { }, host.OwnerSession);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
        var retired = await host.Send("POST", $"{Root(host.AlphaWorkspaceId)}/{teamMember}/retire", new { }, host.OwnerSession);
        Assert.True(retired.Status == HttpStatusCode.OK, retired.Body);
        var response = await host.Send("POST", PathFor(teamMember), Request(), host.OwnerSession);
        Assert.Equal(HttpStatusCode.Conflict, response.Status);
    }

    private Task<MagazineEndpointTests.Reply> Send(TeamMemberResearchCardRequest request)
        => host.Send("POST", PathFor(), request, host.OwnerSession);

    private static string Key(MagazineEndpointTests.Reply reply)
    {
        Assert.True(reply.Status == HttpStatusCode.OK, reply.Body);
        using var body = JsonDocument.Parse(reply.Body);
        return body.RootElement.GetProperty("taskKey").GetString()!;
    }
}
