using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Personas;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class PersonaEndpointsTests
{
    [Fact]
    public async Task Project_personas_of_one_agent_role_have_independent_records()
    {
        using var factory = BuildFactory();
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var agt = projects.Rename(RegisterAlpha(factory).Id, "AGT");
        var website = projects.EnsureProjectForStorage(Path.Combine(_workspace, "projects", "website"),
            "Website", agt.WorkspaceId, _clock);
        var path = $"/api/workspaces/{agt.WorkspaceId}/personas";
        using var owner = await OwnerClientAsync(factory);

        async Task<PersonaActivationV1> Create(ProjectRecord project, int allowance)
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var response = await owner.PostAsJsonAsync($"{path}/instances",
                new PersonaCreateRequest("quality-lead", new(PersonaPlaces.Project, project.Id),
                    Allowance: new(TokensPerWeek: allowance)));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var instance = (await response.Content.ReadFromJsonAsync<PersonaActivationV1>())!;
            Assert.Equal($"{path}/instances/{instance.InstanceId}", response.Headers.Location?.OriginalString);
            var read = (await owner.GetFromJsonAsync<PersonaActivationV1>(response.Headers.Location))!;
            Assert.Equal(instance.InstanceId, read.InstanceId);
            Assert.Equal(new(PersonaPlaces.Project, project.Id), read.Place);
            Assert.Equal([project.Id], read.Scope.Projects);
            return read;
        }

        var left = await Create(agt, 18_000);
        var right = await Create(website, 21_000);
        Assert.Equal(("Quality · AGT", "@quality-agt"), (left.DisplayName, left.Handle));
        Assert.Equal(("Quality · Website", "@quality-website"), (right.DisplayName, right.Handle));
        Assert.StartsWith("prs_", left.InstanceId);
        Assert.NotEqual(left.InstanceId, right.InstanceId);
        Assert.Equal(left.InstanceId, left.PersonaId);
        Assert.Equal(right.InstanceId, right.PersonaId);

        var security = services.GetRequiredService<AccessSecurityStore>();
        var leftPrincipal = security.FindPersonaPrincipal(agt.WorkspaceId, left.InstanceId!)!;
        var rightPrincipal = security.FindPersonaPrincipal(agt.WorkspaceId, right.InstanceId!)!;
        Assert.NotEqual(leftPrincipal.Id, rightPrincipal.Id);
        Assert.Equal(left.InstanceId, leftPrincipal.PersonaInstanceId);
        Assert.Equal(right.InstanceId, rightPrincipal.PersonaInstanceId);
        Assert.Equal([agt.Id], leftPrincipal.PersonaProjects);
        Assert.Equal([website.Id], rightPrincipal.PersonaProjects);

        using var rejected = await owner.PostAsJsonAsync($"{path}/instances",
            new PersonaCreateRequest("quality-lead", left.Place!));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("persona-place-limit", (await Body(rejected)).GetProperty("error").GetString());
        using var duplicate = await owner.PutAsJsonAsync($"{path}/instances/{right.InstanceId}/identity",
            new PersonaRenameRequest(Handle: "@QUALITY-AGT"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var scheduling = services.GetRequiredService<PersonaSchedulingService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipts = scheduling.Sweep(agt.WorkspaceId, now, null, [left, right],
            new Dictionary<string, IReadOnlyList<PersonaTrigger>>
            {
                [left.InstanceId!] = [new(now, PersonaSchedulingService.ManualRunTrigger, "run-agt")],
                [right.InstanceId!] = [new(now, PersonaSchedulingService.ManualRunTrigger, "run-website")],
            }, _ => new("ok", true, ["runner-a", "runner-b"], false, false));
        var itemStore = services.GetRequiredService<PersonaItemStore>();
        var reportStore = services.GetRequiredService<PersonaReportStore>();
        var manuals = receipts.Where(row => row.TriggerRefs.Any(value => value.StartsWith("run-", StringComparison.Ordinal))).ToArray();
        Assert.Equal(2, manuals.Length);
        Assert.Equal(2, manuals.Select(receipt => receipt.Key).Distinct().Count());
        foreach (var (instance, project) in new[] { (left, agt), (right, website) })
        {
            var receipt = Assert.Single(manuals, value => value.InstanceId == instance.InstanceId);
            itemStore.Upsert(agt.WorkspaceId, instance.PersonaId, instance.RoleId!, receipt.Key,
                new(PersonaItemKinds.Finding, "Review retries", "Two reviews retried.", project.DisplayName,
                    [], 2, 2, 0.8, "review-retries"), 0, now);
            reportStore.SaveStub(agt.WorkspaceId, receipt, instance.Descriptor, itemStore.List(agt.WorkspaceId),
                receipts, now);
        }

        foreach (var (instance, allowance) in new[] { (left, 18_000), (right, 21_000) })
        {
            Assert.Single(itemStore.List(agt.WorkspaceId), value => value.InstanceId == instance.InstanceId);
            var report = Assert.Single(reportStore.List(agt.WorkspaceId), value => value.InstanceId == instance.InstanceId);
            Assert.All(report.OpenItems, item => Assert.Equal(instance.InstanceId, itemStore.Find(agt.WorkspaceId, item.ItemId)!.InstanceId));
            var sheet = (await owner.GetFromJsonAsync<PersonaSheetV1>($"{path}/{instance.InstanceId}/sheet"))!;
            Assert.Equal(1, sheet.Windows.Single(window => window.Window == "lifetime").Raised);
            var budget = await owner.GetFromJsonAsync<JsonElement>($"{path}/budget");
            Assert.Equal(allowance, budget.GetProperty("instances").GetProperty(instance.InstanceId!)
                .GetProperty("allowanceTokens").GetInt64());
        }

        await ReadOk(owner.PutAsJsonAsync($"{path}/instances/{left.InstanceId}/identity",
            new PersonaRenameRequest("Quality · Delivery")));
        var updated = (await owner.GetFromJsonAsync<PersonaActivationV1>($"{path}/instances/{left.InstanceId}"))!;
        var unchanged = (await owner.GetFromJsonAsync<PersonaActivationV1>($"{path}/instances/{right.InstanceId}"))!;
        Assert.Equal("Quality · Delivery", updated.DisplayName);
        Assert.Equal(["activate", "rename"], updated.History.Select(change => change.Action));
        Assert.Equal("activate", Assert.Single(unchanged.History).Action);
        Assert.Equal(leftPrincipal.Id, security.FindPersonaPrincipal(agt.WorkspaceId, updated.InstanceId!)!.Id);
        var legacy = (await owner.GetFromJsonAsync<PersonaListResponse>(path))!;
        Assert.Null(legacy.Personas.Single(entry => entry.Id == "quality-lead").Activation);
        Assert.Equal(2, legacy.Instances.Count);
    }
}
