using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.StudioData;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsInstallationTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Project_teamMembers_of_one_agent_role_have_independent_records()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var agt = projects.SetShortCode(projects.Rename(RegisterAlpha(factory).Id, "AGT").Id, "AGT");
        var website = projects.EnsureProjectForStorage(Path.Combine(_workspace, "projects", "website"),
            "Website", agt.WorkspaceId, _clock);
        var path = $"/api/workspaces/{agt.WorkspaceId}/team-members";
        using var owner = await OwnerClientAsync(factory);

        async Task<TeamMemberActivationV1> Create(ProjectRecord project, int allowance)
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var response = await owner.PostAsJsonAsync($"{path}/instances",
                new TeamMemberCreateRequest("quality-lead", new(TeamMemberPlaces.Project, project.Id),
                    Allowance: new(TokensPerWeek: allowance)));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var instance = (await response.Content.ReadFromJsonAsync<TeamMemberActivationV1>())!;
            Assert.Equal($"{path}/instances/{instance.InstanceId}", response.Headers.Location?.OriginalString);
            var read = (await owner.GetFromJsonAsync<TeamMemberActivationV1>(response.Headers.Location))!;
            Assert.Equal(instance.InstanceId, read.InstanceId);
            Assert.Equal(new(TeamMemberPlaces.Project, project.Id), read.Place);
            Assert.Equal([project.Id], read.Scope.Projects);
            return read;
        }

        var left = await Create(agt, 18_000);
        var right = await Create(website, 21_000);
        Assert.Equal(("Quinn", "@quinn-agt"), (left.Name, left.Handle));
        Assert.Equal(("Quinn", $"@quinn-{website.ShortCode.ToLowerInvariant()}"), (right.Name, right.Handle));
        Assert.StartsWith("prs_", left.InstanceId);
        Assert.NotEqual(left.InstanceId, right.InstanceId);
        Assert.Equal(left.InstanceId, left.TeamMemberId);
        Assert.Equal(right.InstanceId, right.TeamMemberId);

        var security = services.GetRequiredService<AccessSecurityStore>();
        var leftPrincipal = security.FindTeamMemberPrincipal(agt.WorkspaceId, left.InstanceId!)!;
        var rightPrincipal = security.FindTeamMemberPrincipal(agt.WorkspaceId, right.InstanceId!)!;
        Assert.NotEqual(leftPrincipal.Id, rightPrincipal.Id);
        Assert.Equal(left.InstanceId, leftPrincipal.TeamMemberInstanceId);
        Assert.Equal(right.InstanceId, rightPrincipal.TeamMemberInstanceId);
        Assert.Equal([agt.Id], leftPrincipal.TeamMemberProjects);
        Assert.Equal([website.Id], rightPrincipal.TeamMemberProjects);

        using var rejected = await owner.PostAsJsonAsync($"{path}/instances",
            new TeamMemberCreateRequest("quality-lead", left.Place!));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("team-member-place-limit", (await Body(rejected)).GetProperty("error").GetString());
        using var duplicate = await owner.PutAsJsonAsync($"{path}/instances/{right.InstanceId}/identity",
            new TeamMemberRenameRequest(Handle: "@QUINN-AGT"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipts = scheduling.Sweep(agt.WorkspaceId, now, null, [left, right],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [left.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "run-agt")],
                [right.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "run-website")],
            }, _ => new("ok", true, ["runner-a", "runner-b"], false));
        var itemStore = services.GetRequiredService<TeamMemberItemStore>();
        var reportStore = services.GetRequiredService<TeamMemberReportStore>();
        var manuals = receipts.Where(row => row.TriggerRefs.Any(value => value.StartsWith("run-", StringComparison.Ordinal))).ToArray();
        Assert.Equal(2, manuals.Length);
        Assert.Equal(2, manuals.Select(receipt => receipt.Key).Distinct().Count());
        foreach (var (instance, project) in new[] { (left, agt), (right, website) })
        {
            var receipt = Assert.Single(manuals, value => value.InstanceId == instance.InstanceId);
            itemStore.Upsert(agt.WorkspaceId, instance.TeamMemberId, instance.RoleId!, receipt.Key,
                new(TeamMemberItemKinds.Finding, "Review retries", "Two reviews retried.", project.DisplayName,
                    [], 2, 2, 0.8, "review-retries"), 0, now);
            reportStore.SaveStub(agt.WorkspaceId, receipt, instance.Descriptor, itemStore.List(agt.WorkspaceId),
                receipts, now);
        }

        foreach (var (instance, allowance) in new[] { (left, 18_000), (right, 21_000) })
        {
            Assert.Single(itemStore.List(agt.WorkspaceId), value => value.InstanceId == instance.InstanceId);
            var report = Assert.Single(reportStore.List(agt.WorkspaceId), value => value.InstanceId == instance.InstanceId);
            Assert.All(report.OpenItems, item => Assert.Equal(instance.InstanceId, itemStore.Find(agt.WorkspaceId, item.ItemId)!.InstanceId));
            var sheet = (await owner.GetFromJsonAsync<TeamMemberSheetV1>($"{path}/{instance.InstanceId}/sheet"))!;
            Assert.Equal(1, sheet.Windows.Single(window => window.Window == "lifetime").Raised);
            var budget = await owner.GetFromJsonAsync<JsonElement>($"{path}/budget");
            Assert.Equal(allowance, budget.GetProperty("instances").GetProperty(instance.InstanceId!)
                .GetProperty("allowanceTokens").GetInt64());
        }

        await ReadOk(owner.PutAsJsonAsync($"{path}/instances/{left.InstanceId}/identity",
            new TeamMemberRenameRequest("Rémy")));
        var updated = (await owner.GetFromJsonAsync<TeamMemberActivationV1>($"{path}/instances/{left.InstanceId}"))!;
        var unchanged = (await owner.GetFromJsonAsync<TeamMemberActivationV1>($"{path}/instances/{right.InstanceId}"))!;
        Assert.Equal(("Rémy", "@remy-agt"), (updated.Name, updated.Handle));
        Assert.Equal(["activate", "rename"], updated.History.Select(change => change.Action));
        var alias = (await owner.GetFromJsonAsync<TeamMemberActivationV1>($"{path}/instances/{left.Handle}"))!;
        Assert.Equal(updated.InstanceId, alias.InstanceId);
        Assert.Equal(updated.Handle, alias.Handle);
        var search = (await owner.GetFromJsonAsync<TeamMemberActivationV1[]>($"{path}/instances?q=QUINN"))!;
        Assert.Equal(new[] { left.InstanceId, right.InstanceId }.Order(), search.Select(member => member.InstanceId).Order());
        var log = (await owner.GetFromJsonAsync<TeamMemberLogPageV1>($"{path}/instances/{left.Handle}/log"))!;
        var rename = Assert.Single(log.NameHistory);
        Assert.Equal(("rename", "Quinn", "Rémy"), (rename.Action, rename.OldName, rename.NewName));
        Assert.Equal("activate", Assert.Single(unchanged.History).Action);
        Assert.Equal(leftPrincipal.Id, security.FindTeamMemberPrincipal(agt.WorkspaceId, updated.InstanceId!)!.Id);
        var legacy = (await owner.GetFromJsonAsync<TeamMemberListResponse>(path))!;
        Assert.Null(legacy.TeamMembers.Single(entry => entry.Id == "quality-lead").Activation);
        Assert.Equal(2, legacy.Instances.Count);
    }

    [Theory]
    [InlineData("\"V1\"", "Quality · AGT", "Quality 2 · AGT")]
    [InlineData("\"V2\"", "Quinn", "Avery")]
    [InlineData("\"V3\"", "Quinn", "Qing")]
    [InlineData("""{"kind":"V4","theme":"stars"}""", "Achernar", "Achird")]
    [InlineData("""{"kind":"V5","names":["Cypress","Kestrel"],"order":"in-order"}""", "Cypress", "Kestrel")]
    public async Task A_team_file_selects_the_strategy_and_retired_names_stay_reserved(
        string strategy, string firstName, string nextName)
    {
        using var factory = BuildFactory();
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = projects.SetShortCode(RegisterAlpha(factory).Id, "AGT");
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var commit = data.Write(null, new Dictionary<string, string?>
        {
            [scope.Path] = $$"""{"schemaVersion":1,"members":[],"relations":[],"rights":[],"namingStrategy":{{strategy}}}""",
            [TeamMemberNamingSettings.Path] = """{"namingStrategy":{"kind":"V5","names":["Installation default"]}}""",
        }, StudioDataAuthor.Studio, "Test team naming configuration");
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        Assert.Equal(commit, snapshot.CommitSha);

        using var owner = await OwnerClientAsync(factory);
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";
        var request = new TeamMemberCreateRequest("quality-lead", new(TeamMemberPlaces.Project, project.Id));
        var first = await CreateNoteTeamMember(owner, collection, request);
        Assert.Equal(firstName, first.Name);
        Assert.EndsWith("-agt", first.Handle, StringComparison.Ordinal);
        await ReadOk(owner.PostAsJsonAsync($"{collection}/{first.InstanceId}/retire", new TeamMemberChangeRequest()));
        var second = await CreateNoteTeamMember(owner, collection, request);
        Assert.Equal(nextName, second.Name);
        Assert.NotEqual(first.Handle, second.Handle);
        using var reused = await owner.PutAsJsonAsync($"{collection}/{second.InstanceId}/identity",
            new TeamMemberRenameRequest(firstName.ToUpperInvariant()));
        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal("team-member-name-taken", (await Body(reused)).GetProperty("error").GetString());

        var inherited = await CreateNoteTeamMember(owner, collection,
            request with { Place = new(TeamMemberPlaces.Workspace, project.WorkspaceId) });
        Assert.Equal("Installation default", inherited.Name);
        Assert.Equal(commit, data.ReadSnapshot(refreshRemote: false).CommitSha);
    }

    [Fact]
    public async Task Run_logs_are_isolated_paged_and_report_the_first_tampered_entry()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var firstProject = RegisterAlpha(factory);
        var secondProject = projects.EnsureProjectForStorage(Path.Combine(_workspace, "projects", "website"),
            "Website", firstProject.WorkspaceId, _clock);
        var workspace = firstProject.WorkspaceId;
        var path = $"/api/workspaces/{workspace}/team-members/instances";
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        using var owner = await OwnerClientAsync(factory);

        async Task<string> Run(ProjectRecord project)
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            var created = await ReadOk(owner.PostAsJsonAsync(path,
                new TeamMemberCreateRequest("quality-lead", new(TeamMemberPlaces.Project, project.Id))));
            var instance = created.Deserialize<TeamMemberActivationV1>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var id = instance.InstanceId!;
            var now = instance.ActivatedAt.AddMinutes(1);
            var source = "card:" + project.Id;
            var receipt = Assert.Single(scheduling.Sweep(workspace, now, null, [instance],
                new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
                {
                    [id] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, source)],
                }, _ => new("ok", true, ["runner-a"], true)), row => row.TriggerRefs.Contains(source));
            var claim = scheduling.Claim(workspace, receipt.Key, "runner-a", now, "digest", "model",
                sourceIds: [source])!;
            Assert.NotNull(scheduling.Finish(workspace, receipt.Key, "runner-a", claim.ClaimToken!, false,
                "test-failure", 15, 2, null, finishedAt: now.AddMinutes(1)));
            return id;
        }

        var first = await Run(firstProject);
        var second = await Run(secondProject);
        foreach (var (id, project) in new[] { (first, firstProject), (second, secondProject) })
        {
            var page = (await owner.GetFromJsonAsync<TeamMemberLogPageV1>($"{path}/{id}/log?limit=1"))!;
            var end = Assert.Single(page.Entries);
            Assert.Equal((id, 2L, "run-end"), (end.InstanceId, end.Sequence, end.Event.Kind));
            Assert.Equal(2L, page.NextBefore);
            var older = (await owner.GetFromJsonAsync<TeamMemberLogPageV1>($"{path}/{id}/log?before={page.NextBefore}&limit=1"))!;
            var start = Assert.Single(older.Entries);
            Assert.Null(older.NextBefore);
            Assert.Equal(start.Digest, end.PreviousDigest);
            Assert.Equal(["card:" + project.Id], start.Event.SourceIds);
            Assert.True((await owner.GetFromJsonAsync<TeamMemberLogVerificationV1>($"{path}/{id}/log/verify"))!.Valid);
        }

        var file = Path.Combine(_workspace, ".metadata", "team-member-scheduling", workspace + ".json");
        var state = JsonNode.Parse(File.ReadAllText(file))!;
        var entries = state["logs"]![first]!["entries"]!.AsArray();
        var originalModel = entries[0]!["event"]!["model"]!.GetValue<string>();
        entries[0]!["event"]!["model"] = "tampered";
        File.WriteAllText(file, state.ToJsonString());
        var invalid = (await owner.GetFromJsonAsync<TeamMemberLogVerificationV1>($"{path}/{first}/log/verify"))!;
        Assert.False(invalid.Valid);
        Assert.Equal(1L, invalid.FirstBrokenSequence);
        Assert.Equal(entries[0]!["event"]!["occurrenceKey"]!.GetValue<string>(), invalid.OccurrenceKey);
        Assert.True((await owner.GetFromJsonAsync<TeamMemberLogVerificationV1>($"{path}/{second}/log/verify"))!.Valid);

        entries[0]!["event"]!["model"] = originalModel;
        entries.RemoveAt(1);
        File.WriteAllText(file, state.ToJsonString());
        var truncated = (await owner.GetFromJsonAsync<TeamMemberLogVerificationV1>($"{path}/{first}/log/verify"))!;
        Assert.Equal(new TeamMemberLogVerificationV1(false, 2, null), truncated);
    }

}
