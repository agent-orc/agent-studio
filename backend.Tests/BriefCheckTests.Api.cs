using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.Tests;

public sealed partial class BriefCheckTests
{
    [Theory]
    [InlineData("/summary", "Adds a CSV export for operators.")]
    [InlineData("/files/prompt.md", Brief + "\n- Export as CSV.")]
    [InlineData(null, null)]
    [InlineData("/files/prompt.md", Brief + "\n- Export as CSV.", IamRoles.Admin)]
    [InlineData(null, null, IamRoles.Admin)]
    [InlineData("/files/prompt.md", Brief + "\n- Export as CSV.", IamRoles.Developer)]
    public async Task Studio_op_promotion_rechecks_only_when_the_summary_or_brief_changed(string? editRoute, string? text, string? accessRole = null)
    {
        var model = new FakeModel(CliTypes.Codex, FindingsReply);
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = ProjectName,
                ["WatchPaths:0:Path"] = WatchPath,
                ["WatchPaths:0:RootPath"] = _root,
                ["Security:Profile"] = "networked",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = Path.Combine(_root, "secrets.kek"),
                ["Secrets:KeyEnvironmentVariable"] = "AGENT_STUDIO_TEST_UNSET_KEK_" + Guid.NewGuid().ToString("N"),
                [BriefCheckEntry.EnabledKey] = "true",
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<CliOneShotRegistry>();
                services.AddSingleton(new CliOneShotRegistry([model]));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        var services = factory.Services;
        var security = services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = security.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        var owner = security.AuthenticateSession(bootstrap.SessionToken)!;
        string secret;
        if (accessRole is null)
            (_, secret) = security.CreateApiToken(new CreateApiTokenRequest("studio-op", StudioRoles.Operator, [ProjectName]), owner.User.Id);
        else
        {
            var account = security.CreateServiceAccount(new CreateServiceAccountRequest("studio-op", null,
                [new IamGrantRequest(accessRole, IamScope.ForProject(ProjectName))]), owner.User.Id);
            secret = security.CreateServiceAccountToken(account.Id, new CreateServiceAccountTokenRequest(null, null)).Secret;
            Assert.Null(security.AuthenticateServiceAccount(secret, recordOperatorUse: false)!.Origin);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        services.GetRequiredService<BriefCheckEntry>().SetWorkerRunning(true);
        var id = services.GetRequiredService<TaskMutationService>().CreateJob(new CreateTaskRequest
        {
            Title = "Export button",
            Summary = "Adds the export button for operators.",
            PromptMarkdown = Brief,
            TargetState = TaskStates.Ready,
            WatchPath = WatchPath,
            Agent = CliTypes.Codex,
            CliType = CliTypes.Codex,
        })!;
        var worker = services.GetRequiredService<BriefCheckService>();
        await Task.WhenAll(worker.Tick(CancellationToken.None));
        var scanner = services.GetRequiredService<TaskScannerService>();
        TaskInfo ReadCard() => scanner.FindJob(id, WatchPath)!;
        var held = ReadCard();
        Assert.True(held.BriefCheck?.Status == BriefCheckStatuses.Findings, held.BriefCheck?.Detail);
        Assert.Equal((TaskStates.Preparation, BriefCheckStatuses.Findings, 1),
            (held.State, held.BriefCheck!.Status, model.Calls));
        model.Reply = PassReply;

        var taskRoute = $"/api/tasks/{held.Key ?? held.Id}";
        var project = $"?project={ProjectName}";
        async Task WriteCard(HttpMethod method, string route, object body)
        {
            using var attention = await client.PostAsync(taskRoute + "/attention" + project, null);
            Assert.True(attention.IsSuccessStatusCode, await attention.Content.ReadAsStringAsync());
            var revision = (await attention.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetString();
            using var request = new HttpRequestMessage(method, taskRoute + route + project)
            { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("If-Match", revision);
            using var response = await client.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        if (editRoute is not null)
            await WriteCard(HttpMethod.Put, editRoute,
                editRoute == "/summary" ? (object)new { summary = text } : new { content = text });
        await WriteCard(HttpMethod.Post, "/move", new { targetState = TaskStates.Ready });
        var promoted = ReadCard();
        Assert.Equal(TaskStates.Ready, promoted.State);
        Assert.True(BriefCheckGate.Holds(promoted));
        var hasOperatorAuthority = accessRole != IamRoles.Developer;
        if (editRoute is not null && hasOperatorAuthority)
        {
            Assert.Equal(BriefCheckStatuses.Pending, promoted.BriefCheck!.Status);
            Assert.Equal(BriefCheckGate.Hash(editRoute == "/summary" ? text : held.Summary,
                editRoute == "/files/prompt.md" ? text : Brief), promoted.BriefCheck.Hash);
            Assert.Equal(1, model.Calls);
        }
        var timeline = services.GetRequiredService<TimelineLog>();
        var promotion = timeline.ReadAll(promoted.FolderPath).Last(item => item.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal(security.AuthenticateServiceAccount(secret, recordOperatorUse: false)!.ActorId, promotion.Actor);
        if (hasOperatorAuthority)
            Assert.Equal(LaneChangeCauses.Promoted, promotion.Details![LaneChangeCauses.DetailKey]);
        else
        {
            Assert.False(promotion.Details!.ContainsKey(LaneChangeCauses.DetailKey));
            Assert.Equal(BriefCheckEntry.IneligibleActorDetail, promotion.Details[LaneChangeCauses.DetailQualifierKey]);
        }

        await Task.WhenAll(worker.Tick(CancellationToken.None));
        var settled = ReadCard();
        if (editRoute is null || !hasOperatorAuthority)
        {
            Assert.Equal(BriefCheckStatuses.Findings, promoted.BriefCheck!.Status);
            Assert.Equal((TaskStates.Preparation, BriefCheckStatuses.Findings, 1),
                (settled.State, settled.BriefCheck!.Status, model.Calls));
            Assert.Equal(held.BriefCheck.Hash, settled.BriefCheck.Hash);
            Assert.Equal(held.BriefCheck.CheckedAt, settled.BriefCheck.CheckedAt);
            return;
        }

        Assert.Equal((TaskStates.Ready, BriefCheckStatuses.Pass, 2),
            (settled.State, settled.BriefCheck!.Status, model.Calls));
        Assert.NotEqual(held.BriefCheck.Hash, promoted.BriefCheck!.Hash);
        Assert.Equal(promoted.BriefCheck.Hash, settled.BriefCheck.Hash);
        Assert.Empty(settled.BriefCheck.Findings);
        Assert.Contains(JsonSerializer.Serialize(text), model.Last!.Prompt);
        Assert.False(BriefCheckGate.Holds(settled));
    }
}
