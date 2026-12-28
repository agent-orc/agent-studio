using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Drift;
using AgentStudio.Instructions;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Runner;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The Instructions catalogue (AGT-4787): all four types, owner resolution,
/// overrides, the team member link, the release history producer, the shipped
/// owner data, and the read routes (which must not start Git).
/// </summary>
public sealed class InstructionCatalogTests
{
    private const string OwnerMapJson = """
        {
          "schemaVersion": 1,
          "defaults": { "skill": "documentation-editor", "agent-doc": "chief-of-staff", "charter": "self" },
          "owners": {
            "skill:.agents/skills/demo/SKILL.md": "design-lead",
            "charter:presenter": "chief-of-staff"
          }
        }
        """;

    [Fact]
    public void Catalogue_lists_all_four_types_with_their_owners()
    {
        using var home = new InstructionTestHome();
        home.WriteDefault("code-review-step.md", "Review the diff.", owner: "quality-lead");
        home.WriteRepoFile(".agents/skills/demo/SKILL.md", "---\nname: demo-skill\ndescription: Demo workflow.\n---\n# Demo\n");
        home.WriteRepoFile(".agents/skills/README.md", "# Skills index\n");
        home.WriteRepoFile("docs/system/cli/skills/cli-demo.md", "# CLI demo\n");
        home.WriteRepoFile("docs/system/cli/skills/README.md", "# CLI skills\n");
        home.WriteRepoFile("frontend/AGENTS.md", "# Frontend\n");

        var catalog = home.CreateCatalog().GetCatalog();
        var byId = catalog.Items.ToDictionary(item => item.Id);

        Assert.Equal(
            [InstructionTypes.AgentDoc, InstructionTypes.Charter, InstructionTypes.Prompt, InstructionTypes.Skill],
            catalog.Items.Select(item => item.Type).Distinct().Order(StringComparer.Ordinal));

        var prompt = byId["prompt:code-review-step.md"];
        Assert.Equal(("quality-lead", InstructionOwnerSources.PromptCompanion), (prompt.Owner, prompt.OwnerSource));
        Assert.Equal("Quality lead", prompt.OwnerTitle);
        Assert.Equal("prompts/runtime/code-review-step.md", prompt.Path);
        Assert.False(prompt.IsOverride);

        var skill = byId["skill:.agents/skills/demo/SKILL.md"];
        Assert.Equal(("design-lead", InstructionOwnerSources.OwnerMap), (skill.Owner, skill.OwnerSource));
        Assert.Equal(("demo-skill", "Demo workflow."), (skill.Title, skill.Description));
        var cliSkill = byId["skill:docs/system/cli/skills/cli-demo.md"];
        Assert.Equal(("documentation-editor", InstructionOwnerSources.TypeDefault), (cliSkill.Owner, cliSkill.OwnerSource));
        Assert.DoesNotContain(catalog.Items, item => item.Path?.EndsWith("README.md", StringComparison.Ordinal) == true);

        Assert.Equal("chief-of-staff", byId["agent-doc:AGENTS.md"].Owner);
        Assert.Equal("chief-of-staff", byId["agent-doc:frontend/AGENTS.md"].Owner);

        var charter = byId["charter:quality-lead"];
        Assert.Equal(("quality-lead", InstructionOwnerSources.TypeDefault), (charter.Owner, charter.OwnerSource));
        Assert.Equal("backend/Policies/team-members/quality-lead.team-member.json", charter.Path);
        Assert.False(string.IsNullOrWhiteSpace(charter.Revision));
        Assert.Equal(("chief-of-staff", InstructionOwnerSources.OwnerMap),
            (byId["charter:presenter"].Owner, byId["charter:presenter"].OwnerSource));
        Assert.Equal(new TeamMemberCatalogue().Entries.Count, catalog.Items.Count(item => item.Type == InstructionTypes.Charter));

        Assert.All(catalog.Items, item => Assert.Null(item.ProductState));
        Assert.Contains(catalog.Owners, owner => owner.Id == "quality-lead");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Installed_packages_are_listed_once_with_embedded_content_and_version(bool checkout)
    {
        using var home = new InstructionTestHome();
        var packages = RunSkillSelector.InstalledPackages();
        if (checkout)
        {
            foreach (var package in packages)
                home.WriteRepoFile($".agents/skills/{package.Package}/SKILL.md", "# Checkout copy");
            home.WriteRepoFile(".agents/skills/demo/SKILL.md", "# Demo");
        }
        else
        {
            Directory.Delete(home.RepoRoot, recursive: true);
        }

        using var factory = home.CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var response = await client.GetAsync("/api/admin/instructions");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var skills = doc.RootElement.GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "skill")
            .ToDictionary(item => item.GetProperty("id").GetString()!);
        Assert.Equal(packages.Count + (checkout ? 1 : 0), skills.Count);
        foreach (var (folder, label) in new[] { ("operator", "2.0.0"), ("operator-deploy", "1.0.0"), ("task-api", "1.0.0") })
        {
            var version = skills[$"skill:.agents/skills/{folder}/SKILL.md"].GetProperty("version");
            Assert.Equal(label, version.GetProperty("label").GetString());
            Assert.Equal("package", version.GetProperty("source").GetString());
        }
        foreach (var package in packages)
        {
            var metadata = package.Sidecar!;
            var id = $"skill:.agents/skills/{package.Package}/SKILL.md";
            var item = skills[id];
            var content = package.MainText!;
            var version = item.GetProperty("version");
            Assert.Equal(metadata.Version, version.GetProperty("label").GetString());
            Assert.Equal("package", version.GetProperty("source").GetString());
            Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
                version.GetProperty("id").GetString());
            if (metadata.OwnerRoleId is { } owner && new TeamMemberCatalogue().Find(owner) is not null)
            {
                Assert.Equal(metadata.OwnerRoleId, item.GetProperty("owner").GetString());
                Assert.Equal("package", item.GetProperty("ownerSource").GetString());
            }
            Assert.NotEqual("Checkout copy", item.GetProperty("title").GetString());
        }

        using var detail = await client.GetAsync("/api/admin/instructions/detail?id=" +
            Uri.EscapeDataString("skill:.agents/skills/studio-angular/SKILL.md"));
        detail.EnsureSuccessStatusCode();
        using var detailDoc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal(packages.Single(package => package.Package == "studio-angular").MainText, detailDoc.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void Versions_come_from_kept_prompt_numbers_charter_revisions_or_content_digests_without_git()
    {
        using var home = new InstructionTestHome();
        const string kept = "code-review-step.md";
        const string unkept = "commit-message.md";
        home.WriteDefault(kept, "Review the diff.", owner: "quality-lead");
        home.WriteDefault(unkept, "Write the message.", owner: "quality-lead");
        home.WriteRepoFile(".agents/skills/demo/SKILL.md", "# Demo\n");
        var store = home.CreateVersionStore();
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        store.KeepVersion(StudioVersionKinds.Prompt, kept, RuntimePromptService.ContentSha("Review the first diff."), at, "Review the first diff.");
        store.KeepVersion(StudioVersionKinds.Prompt, kept, RuntimePromptService.ContentSha("Review the diff."), at.AddDays(1), "Review the diff.");
        home.CreateAdmin().SaveOverride(unkept, "Local message.");

        var catalog = home.CreateCatalog(versions: store).GetCatalog();
        var byId = catalog.Items.ToDictionary(item => item.Id);

        Assert.Equal(new InstructionVersion("v2", "sha256:" + RuntimePromptService.ContentSha("Review the diff."),
            InstructionVersionSources.Kept), byId["prompt:" + kept].Version);
        Assert.Equal(Digest("Write the message."), byId["prompt:" + unkept].Version);
        Assert.Equal(Digest("Local message."), byId[InstructionIds.GlobalOverride(unkept)].Version);
        Assert.Equal(Digest("# Demo\n"), byId["skill:.agents/skills/demo/SKILL.md"].Version);
        Assert.Equal(Digest("# Agents\n"), byId["agent-doc:AGENTS.md"].Version);
        var charter = byId["charter:quality-lead"];
        Assert.Equal(new InstructionVersion(charter.Revision!, charter.Revision!, InstructionVersionSources.Revision), charter.Version);
        Assert.All(catalog.Items, item => Assert.False(string.IsNullOrWhiteSpace(item.Version?.Label)));

        // Without the Studio database every prompt still has its content digest.
        Assert.Equal(Digest("Review the diff."), home.CreateCatalog().GetCatalog().Items.Single(item => item.Id == "prompt:" + kept).Version);

        static InstructionVersion Digest(string content)
        {
            var digest = RuntimePromptService.ContentSha(content);
            return new InstructionVersion(digest[..7], "sha256:" + digest, InstructionVersionSources.Digest);
        }
    }

    [Fact]
    public void Owner_map_resolves_explicit_entries_then_type_defaults_then_nobody()
    {
        var map = new InstructionOwnerMap(OwnerMapJson);

        Assert.Equal(new InstructionOwner("design-lead", InstructionOwnerSources.OwnerMap),
            map.Resolve("skill:.agents/skills/demo/SKILL.md", InstructionTypes.Skill));
        Assert.Equal(new InstructionOwner("documentation-editor", InstructionOwnerSources.TypeDefault),
            map.Resolve("skill:other/SKILL.md", InstructionTypes.Skill));
        Assert.Equal(new InstructionOwner("surveyor", InstructionOwnerSources.TypeDefault),
            map.Resolve("charter:surveyor", InstructionTypes.Charter, "surveyor"));
        Assert.Equal(InstructionOwner.None, map.Resolve("prompt:x.md", InstructionTypes.Prompt));
        Assert.Throws<InvalidOperationException>(() => new InstructionOwnerMap("""{ "schemaVersion": 2 }"""));
    }

    [Fact]
    public void Overrides_show_as_such_with_their_own_or_the_inherited_owner()
    {
        using var home = new InstructionTestHome();
        const string name = "review-aspect-code-quality.md";
        home.WriteDefault(name, "Default prompt", owner: "quality-lead");
        var settings = home.CreateProjectSettings();
        settings.SetPipelineStep("Alpha", "aspect-code-quality", new PipelineStepSetting { Prompt = "Alpha prompt" });
        var admin = home.CreateAdmin(settings);

        admin.SaveOverride(name, "Global override");
        var inherited = home.CreateCatalog(settings).GetCatalog().Items
            .Single(item => item.Id == InstructionIds.GlobalOverride(name));
        Assert.True(inherited.IsOverride);
        Assert.Equal(InstructionOverrideScopes.Global, inherited.OverrideScope);
        Assert.Equal("prompt:" + name, inherited.OverrideOf);
        Assert.Equal(("quality-lead", InstructionOwnerSources.Inherited), (inherited.Owner, inherited.OwnerSource));

        admin.SaveOverride(name, "Global override v2", owner: "design-lead");
        admin.RebaselineOverride(name);
        admin.SaveOverride(name, "Global override v3");
        var catalog = home.CreateCatalog(settings);
        var own = catalog.GetCatalog().Items.Single(item => item.Id == InstructionIds.GlobalOverride(name));
        Assert.Equal(("design-lead", InstructionOwnerSources.Override), (own.Owner, own.OwnerSource));
        Assert.Equal("design-lead", admin.GetDetail(name)!.OverrideOwner);
        Assert.Equal("Global override v3", catalog.GetDetail(own.Id)!.Content);

        var project = catalog.GetCatalog().Items.Single(item => item.Id == InstructionIds.ProjectOverride("Alpha", "aspect-code-quality"));
        Assert.Equal((InstructionOverrideScopes.Project, "Alpha", "aspect-code-quality"),
            (project.OverrideScope, project.OverrideProject, project.OverrideStep));
        Assert.Equal(("quality-lead", InstructionOwnerSources.Inherited), (project.Owner, project.OwnerSource));
        Assert.Equal("Alpha prompt", catalog.GetDetail(project.Id)!.Content);

        // The shipped prompt keeps its own row and owner beside the overrides.
        Assert.Equal("quality-lead", catalog.GetCatalog().Items.Single(item => item.Id == "prompt:" + name).Owner);
    }

    [Fact]
    public void A_prompt_review_keeps_the_owner_in_the_companion()
    {
        using var home = new InstructionTestHome();
        const string name = "recurring-output-pattern-review.md";
        home.WriteDefault(name, "Review recurring output.", owner: "improvement-scout");

        var result = home.CreateAdmin().Review(name, "tester");

        Assert.Equal("improvement-scout", result!.Metadata.Owner);
        using var companion = JsonDocument.Parse(File.ReadAllText(home.CompanionPath(name)));
        Assert.Equal("improvement-scout", companion.RootElement.GetProperty("owner").GetString());
        Assert.Equal("improvement-scout", home.CreateAdmin().GetCatalog().Items.Single().Owner);
    }

    [Fact]
    public void TeamMember_link_lists_owned_instructions_and_what_its_runs_read()
    {
        using var home = new InstructionTestHome();
        home.WriteDefault("code-review-step.md", "Review.", owner: "quality-lead");
        home.WriteDefault(RuntimePromptService.RunnerFreshStart, "Start.", owner: "reliability-engineer");
        home.WriteDefault(RuntimePromptService.ModeFramingReadOnly, "Read only.", owner: "reliability-engineer");
        home.WriteDefault(RuntimePromptService.ModeFramingResearch, "Research.", owner: "reliability-engineer");
        home.WriteDefault(RuntimePromptService.SummaryProtocol, "Summary.", owner: "reliability-engineer");
        var catalog = home.CreateCatalog();

        var quality = catalog.GetTeamMemberInstructions("quality-lead")!;

        var ownedPackages = RunSkillSelector.InstalledPackages()
            .Where(package => package.Sidecar!.OwnerRoleId == "quality-lead")
            .Select(package => $"skill:.agents/skills/{package.Package}/SKILL.md");
        Assert.Equal(ownedPackages.Concat(["charter:quality-lead", "prompt:code-review-step.md"]).Order(StringComparer.Ordinal),
            quality.Owned.Select(item => item.Id).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["charter:quality-lead", "prompt:runner-fresh-start.md", "prompt:mode-framing-readonly.md",
             "prompt:mode-framing-research.md", "prompt:summary-protocol.md"],
            quality.Reads.Select(read => read.Item.Id));
        Assert.All(quality.Reads, read => Assert.False(string.IsNullOrWhiteSpace(read.Reason)));
        Assert.Contains(catalog.GetTeamMemberInstructions("reliability-engineer")!.Owned,
            item => item.Id == "prompt:summary-protocol.md");
        Assert.Null(catalog.GetTeamMemberInstructions("no-such-team-member"));
    }

    [Fact]
    public void Product_states_come_from_one_batched_read_live_on_prod_or_changed_on_develop_after_it()
    {
        using var home = new InstructionTestHome();
        const string changed = "code-review-step.md";
        home.WriteDefault(changed, "Review the diff.", owner: "quality-lead");
        home.WriteRepoFile(".agents/skills/demo/SKILL.md", "# Demo\n");
        home.CreateAdmin().SaveOverride(changed, "Local override");

        // The real AGT-4785 projection: c1 added both files and runs on Production
        // in release r1; c2 changed the prompt on develop after that release.
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var c1 = new Git.PathChangeCommit(new string('1', 40), at.AddHours(1),
            [".agents/skills/demo/SKILL.md", "prompts/runtime/" + changed]);
        var c2 = new Git.PathChangeCommit(new string('2', 40), at.AddHours(2), ["prompts/runtime/" + changed]);
        var r1 = new Deploy.ProductRelease("r1", "2026.12.01.1", c1.Sha, at.AddHours(3), "0.9.5", "v0.9.5", 0);
        var paths = new Deploy.PathHistoryBuilder();
        paths.Reset(c2.Sha, [c2, c1]);
        paths.AddReachable(c1.Sha, [c1.Sha]);
        var facts = new Deploy.ProductStateFacts("studio", at.AddDays(1), "develop", c2.Sha,
            [new Deploy.ProductEnvironment("production", "PROD", "production", 0, r1, at.AddHours(4))],
            [new Deploy.ProductReleaseFact(r1, [])], new Dictionary<string, Deploy.CardDeploymentView>(),
            new Dictionary<string, Deploy.StudioCardLiveState>(), null, paths.Snapshot());
        var requests = new List<IReadOnlyList<string>>();
        var states = new InstructionProductStates(() => "studio", (project, requested) =>
        {
            requests.Add(requested);
            return new Deploy.ProductStateResponse(project, Deploy.ProductStateAvailability.Complete, null, at, "develop",
                c2.Sha, facts.Environments, [], [], [],
                requested.Select(path => Deploy.ProductStateProjection.File(facts, path)).ToArray());
        });

        var catalog = home.CreateCatalog(productStates: states).GetCatalog();
        var byId = catalog.Items.ToDictionary(item => item.Id);

        var request = Assert.Single(requests);
        Assert.Equal(catalog.Items.Count(item => !item.IsOverride && item.Path is not null), request.Count);
        Assert.Equal(new InstructionProductStateStatus("studio", Deploy.ProductStateAvailability.Complete, null),
            catalog.ProductStates);

        var live = byId["skill:.agents/skills/demo/SKILL.md"].ProductState!;
        Assert.Equal((Deploy.ProductStates.Live, false, "r1"), (live.State, live.ChangedAfterRelease, live.Release?.Id));
        var production = Assert.Single(live.Environments);
        Assert.Equal((Deploy.ProductEnvironmentStates.Live, at.AddHours(4)), (production.State, production.SinceUtc));

        var onDevelop = byId["prompt:" + changed].ProductState!;
        Assert.Equal((Deploy.ProductStates.OnDevelop, true, "r1"),
            (onDevelop.State, onDevelop.ChangedAfterRelease, onDevelop.Release?.Id));
        Assert.Equal(Deploy.ProductEnvironmentStates.Older, Assert.Single(onDevelop.Environments).State);
        Assert.Equal(new Deploy.ProductChange(c2.Sha, c2.AtUtc), onDevelop.LastChange);

        // An override lives outside the repository and has no product state.
        Assert.Null(byId[InstructionIds.GlobalOverride(changed)].ProductState);

        // Detail and team member answers carry the same entries, again one read each.
        var detail = home.CreateCatalog(productStates: states).GetDetail("prompt:" + changed)!;
        Assert.True(detail.Item.ProductState!.ChangedAfterRelease);
        Assert.Equal(["prompts/runtime/" + changed], requests[^1]);
        var teamMember = home.CreateCatalog(productStates: states).GetTeamMemberInstructions("quality-lead")!;
        Assert.True(teamMember.Owned.Single(item => item.Id == "prompt:" + changed).ProductState!.ChangedAfterRelease);
        Assert.Equal(3, requests.Count);
    }

    [Fact]
    public void Without_a_source_project_or_with_a_failing_read_the_catalogue_carries_no_product_state()
    {
        using var home = new InstructionTestHome();
        home.WriteDefault("code-review-step.md", "Review.", owner: "quality-lead");
        var states = new InstructionProductStates(() => null,
            (_, _) => throw new InvalidOperationException("No source project, no read."));

        var catalog = home.CreateCatalog(productStates: states).GetCatalog();

        Assert.Null(catalog.ProductStates);
        Assert.All(catalog.Items, item => Assert.Null(item.ProductState));

        // A failing read leaves the catalogue readable and says why the states are missing.
        var failing = new InstructionProductStates(() => "studio",
            (_, _) => throw new IOException("facts unreadable"));
        var degraded = home.CreateCatalog(productStates: failing).GetCatalog();
        Assert.Equal(Deploy.ProductStateAvailability.Unavailable, degraded.ProductStates?.Availability);
        Assert.Contains("facts unreadable", degraded.ProductStates?.Detail);
        Assert.All(degraded.Items, item => Assert.Null(item.ProductState));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void History_names_the_first_release_that_contains_each_change()
    {
        using var home = new InstructionTestHome();
        home.InitGit();
        home.WriteRepoFile("prompts/runtime/code-review-step.md", "v1");
        home.WriteRepoFile("AGENTS.md", "# Agents v1\n");
        var first = home.Commit("first prompt");
        home.Git("tag", "v1.0.0");
        home.WriteRepoFile("prompts/runtime/code-review-step.md", "v2");
        var second = home.Commit("second prompt");
        home.Git("tag", "v1.1.0");
        home.WriteRepoFile("prompts/runtime/code-review-step.md", "v3");
        var third = home.Commit("third prompt");

        var history = new InstructionHistoryService(home.RepoRoot,
            NullLogger<InstructionHistoryService>.Instance, new FakeTimeProvider());
        Assert.Equal("pending", history.Read().State);
        Assert.True(history.RequestRefresh()!.Wait(TimeSpan.FromSeconds(60)));

        var snapshot = history.Read().Snapshot!;
        Assert.True(snapshot.Available);
        Assert.True(snapshot.ReleasesKnown);
        Assert.Equal(
            new (string, string?, string)[]
            {
                (third, null, "third prompt"), (second, "v1.1.0", "second prompt"), (first, "v1.0.0", "first prompt"),
            },
            snapshot.For("prompts/runtime/code-review-step.md").Select(entry => (entry.Sha, entry.Release, entry.Subject)));
        Assert.Equal(first, Assert.Single(snapshot.For("AGENTS.md")).Sha);
    }

    [Fact]
    public void History_is_unavailable_without_a_git_checkout_and_parses_release_names()
    {
        using var home = new InstructionTestHome();
        var history = new InstructionHistoryService(home.RepoRoot,
            NullLogger<InstructionHistoryService>.Instance, new FakeTimeProvider());
        Assert.True(history.RequestRefresh()!.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal("unavailable", history.Read().State);

        var releases = InstructionHistoryService.ParseReleases(["aaa", "bbb", "ccc"], "v0.9.5~12^2~3\nbbb\ntags/v0.2.0\n");
        Assert.Equal("v0.9.5", releases["aaa"]);
        Assert.False(releases.ContainsKey("bbb"));
        Assert.Equal("v0.2.0", releases["ccc"]);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Shipped_owners_name_catalogue_teamMembers_and_map_entries_name_shipped_instructions()
    {
        var teamMembers = new TeamMemberCatalogue();
        var root = DriftRepoRootLocator.Resolve();
        var companions = Directory.EnumerateFiles(Path.Combine(root, "prompts", "runtime"), "*.md.meta.json").ToList();
        Assert.NotEmpty(companions);
        foreach (var companion in companions)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(companion));
            if (!json.RootElement.TryGetProperty("owner", out var owner) || owner.ValueKind == JsonValueKind.Null) continue;
            Assert.True(teamMembers.Find(owner.GetString()!) is not null,
                $"{Path.GetFileName(companion)} names unknown owner '{owner.GetString()}'.");
        }

        var map = new InstructionOwnerMap();
        Assert.All(map.NamedOwners, owner => Assert.True(teamMembers.Find(owner) is not null, $"Unknown owner '{owner}'."));
        foreach (var id in map.ExplicitIds)
        {
            var separator = id.IndexOf(':');
            var (type, key) = (id[..separator], id[(separator + 1)..]);
            if (type == InstructionTypes.Charter)
                Assert.True(teamMembers.Find(key) is not null, $"Owner map names unknown charter '{id}'.");
            else
                Assert.True(type is InstructionTypes.Skill or InstructionTypes.AgentDoc
                    && File.Exists(Path.Combine(root, key)), $"Owner map entry '{id}' names no shipped instruction.");
        }
    }

    [Fact]
    public async Task Read_routes_answer_from_files_and_refuse_unknown_ids_and_owners()
    {
        using var home = new InstructionTestHome();
        home.WriteRepoFile(".agents/skills/demo/SKILL.md", "# Demo\n");
        home.WriteDefault("code-review-step.md", "Review.", owner: "quality-lead");
        using var factory = home.CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using (var catalog = await client.GetAsync("/api/admin/instructions"))
        {
            Assert.Equal(HttpStatusCode.OK, catalog.StatusCode);
            using var doc = JsonDocument.Parse(await catalog.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToList();
            Assert.Contains("prompt:code-review-step.md", ids);
            Assert.Contains("skill:.agents/skills/demo/SKILL.md", ids);
            Assert.Contains("agent-doc:AGENTS.md", ids);
            Assert.Contains("charter:quality-lead", ids);
        }

        using (var detail = await client.GetAsync("/api/admin/instructions/detail?id=" +
            Uri.EscapeDataString("skill:.agents/skills/demo/SKILL.md")))
        {
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using var doc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal("# Demo\n", doc.RootElement.GetProperty("content").GetString());
        }

        using (var teamMember = await client.GetAsync("/api/admin/instructions/team-members/quality-lead"))
        {
            Assert.Equal(HttpStatusCode.OK, teamMember.StatusCode);
            using var doc = JsonDocument.Parse(await teamMember.Content.ReadAsStringAsync());
            Assert.Contains(doc.RootElement.GetProperty("owned").EnumerateArray(),
                item => item.GetProperty("id").GetString() == "prompt:code-review-step.md");
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/admin/instructions/detail?id=skill:missing.md")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/admin/instructions/detail")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/admin/instructions/team-members/nobody")).StatusCode);

        using var unknownOwner = await client.PutAsync("/api/admin/prompts/code-review-step.md",
            new StringContent("""{ "content": "x", "owner": "nobody" }""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownOwner.StatusCode);
        Assert.False(File.Exists(Path.Combine(home.OverrideDir, "code-review-step.md")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Read_routes_serve_history_without_starting_git_on_the_request()
    {
        using var home = new InstructionTestHome();
        home.InitGit();
        home.WriteRepoFile(".agents/skills/demo/SKILL.md", "# Demo\n");
        var sha = home.Commit("add demo skill");
        home.Git("tag", "v2.0.0");
        using var factory = home.CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        // The git read guard is strict in this assembly: a Git start inside
        // one of these GET requests would fail it with a 500.
        JsonElement skill = default;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            using var response = await client.GetAsync("/api/admin/instructions");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.GetProperty("history").GetProperty("state").GetString() == "ready")
            {
                skill = doc.RootElement.GetProperty("items").EnumerateArray()
                    .Single(item => item.GetProperty("id").GetString() == "skill:.agents/skills/demo/SKILL.md").Clone();
                break;
            }
            await Task.Delay(200);
        }
        Assert.Equal(JsonValueKind.Object, skill.ValueKind);
        Assert.Equal(sha, skill.GetProperty("lastChange").GetProperty("sha").GetString());
        Assert.Equal("v2.0.0", skill.GetProperty("lastChange").GetProperty("release").GetString());
        var version = skill.GetProperty("version");
        Assert.Equal(("v1", sha, InstructionVersionSources.Git),
            (version.GetProperty("label").GetString(), version.GetProperty("id").GetString(), version.GetProperty("source").GetString()));

        using var detail = await client.GetAsync("/api/admin/instructions/detail?id=" +
            Uri.EscapeDataString("skill:.agents/skills/demo/SKILL.md"));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var detailDoc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal("v2.0.0", detailDoc.RootElement.GetProperty("history")[0].GetProperty("release").GetString());
    }

    private sealed class InstructionTestHome : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"instruction-catalog-tests-{Guid.NewGuid():N}");

        public InstructionTestHome()
        {
            Directory.CreateDirectory(DefaultDir);
            Directory.CreateDirectory(OverrideDir);
            Directory.CreateDirectory(RepoRoot);
            WriteRepoFile("AGENTS.md", "# Agents\n");
        }

        public string RepoRoot => Path.Combine(_root, "repo");
        public string OverrideDir => Path.Combine(_root, "overrides");
        private string DefaultDir => Path.Combine(_root, "defaults");

        public void WriteDefault(string name, string content, string owner)
        {
            File.WriteAllText(Path.Combine(DefaultDir, name), content);
            // clock-independent: the review date is companion data the catalogue only carries through.
            File.WriteAllText(CompanionPath(name), $$"""
                { "owner": "{{owner}}", "lastReviewedAt": "2026-12-01T00:00:00Z", "reviewedBy": "test", "status": "current", "findings": [] }
                """);
        }

        public string CompanionPath(string name) => Path.Combine(DefaultDir, name + ".meta.json");

        public void WriteRepoFile(string relative, string content)
        {
            var path = Path.Combine(RepoRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void InitGit() => Git("init", "-q");

        public string Commit(string message)
        {
            Git("add", "-A");
            Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", message);
            return Git("rev-parse", "HEAD").Trim();
        }

        public string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {error}");
            return output;
        }

        private IConfiguration Configuration() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PromptTemplates:RuntimePath"] = DefaultDir,
                ["PromptTemplates:OverridePath"] = OverrideDir,
                ["TaskRepository"] = _root,
                ["Instructions:RepositoryRoot"] = RepoRoot,
            })
            .Build();

        public ProjectSettingsService CreateProjectSettings() =>
            new(NullLogger<ProjectSettingsService>.Instance, Configuration());

        private RuntimePromptService Prompts() => new(Configuration(), NullLogger<RuntimePromptService>.Instance);

        private static PromptReviewService Reviews(RuntimePromptService prompts, ProjectSettingsService settings) =>
            new(prompts, settings, NullLogger<PromptReviewService>.Instance);

        public PromptAdminService CreateAdmin(ProjectSettingsService? settings = null)
        {
            var prompts = Prompts();
            return new PromptAdminService(prompts, Reviews(prompts, settings ?? CreateProjectSettings()),
                NullLogger<PromptAdminService>.Instance);
        }

        public StudioDecisionStore CreateVersionStore()
        {
            var config = Configuration();
            return new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        }

        public InstructionCatalogService CreateCatalog(ProjectSettingsService? settings = null,
            InstructionProductStates? productStates = null, StudioDecisionStore? versions = null)
        {
            var prompts = Prompts();
            var reviews = Reviews(prompts, settings ?? CreateProjectSettings());
            return new InstructionCatalogService(prompts, reviews,
                new PromptAdminService(prompts, reviews, NullLogger<PromptAdminService>.Instance),
                new TeamMemberCatalogue(), new InstructionOwnerMap(OwnerMapJson),
                new InstructionHistoryService(RepoRoot, NullLogger<InstructionHistoryService>.Instance, new FakeTimeProvider()),
                Configuration(), productStates, versions);
        }

        public WebApplicationFactory<Program> CreateFactory()
        {
            var workspace = Path.Combine(_root, "workspace");
            var project = Path.Combine(workspace, "projects", "alpha");
            Directory.CreateDirectory(project);
            return new TestHostFactory().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = workspace,
                    ["WatchPaths:0:Name"] = "alpha",
                    ["WatchPaths:0:Path"] = project,
                    ["WatchPaths:0:RootPath"] = RepoRoot,
                    ["WatchPaths:0:RepositoryPath"] = RepoRoot,
                    ["PromptTemplates:RuntimePath"] = DefaultDir,
                    ["PromptTemplates:OverridePath"] = OverrideDir,
                    ["PromptTelemetry:Path"] = Path.Combine(_root, "prompt-calls.jsonl"),
                    ["Instructions:RepositoryRoot"] = RepoRoot,
                }));
            });
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }
}
