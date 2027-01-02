using System.Text.Json;
using AgentStudio.Dispatch;
using AgentStudio.TeamMembers;
using AgentStudio.Runner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RunSkillSelectorTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("run-skill-selector-").FullName;

    [Fact]
    public void Session_only_sidecars_are_excluded_by_mode_on_cards()
    {
        var package = SkillCatalogueRelationTests.Package("studio/dotnet");
        var sidecar = package.Sidecar! with { SchemaVersion = 2, Triggers = new([], [], ["report"]) };
        Assert.Empty(SkillSidecarValidator.Validate(sidecar));
        var selection = RunSkillSelector.Select("T-1", "coding", null, ["backend/App.cs"],
            [package with { Sidecar = sidecar }]);

        Assert.Equal("excluded-mode", Assert.Single(selection.Receipt.Candidates).Reason);
        Assert.Empty(selection.PromptText);
    }

    [Theory]
    [InlineData("coding", "frontend/src/app/x.component.scss|backend/Features/Tasks/Y.cs", "studio/dotnet|studio/angular|studio/design")]
    [InlineData("coding", "backend/Features/Tasks/Y.cs|Root.cs", "studio/dotnet")]
    [InlineData("concept", "frontend/**", "studio/design")]
    [InlineData("research", "frontend/src/app/x.component.scss|backend/Features/Tasks/Y.cs", "")]
    [InlineData("planning", "backend/Features/Tasks/Y.cs", "")]
    [InlineData("coding", "some/frontend/x.scss|/frontend/x.scss|../frontend/x.scss", "")]
    public void Path_forecast_and_mode_choose_the_prompt_bundle(string mode, string paths, string expected)
    {
        var selection = RunSkillSelector.Select("T-1", mode, Forecast(paths.Split('|')), []);
        Assert.Equal(expected.Split('|', StringSplitOptions.RemoveEmptyEntries),
            selection.Receipt.Candidates.Where(entry => entry.Reason == RunSkillSelection.Included)
                .Select(entry => entry.SkillId));
        Assert.Equal(3, selection.Receipt.Candidates.Count);
        Assert.Equal(new[] { "studio/angular", "studio/design", "studio/dotnet" },
            selection.Packages.Select(package => package.SkillId));
    }

    [Fact]
    public void Undeclared_packages_are_excluded_from_initial_selection_and_delivery_extension()
    {
        var paths = new[] { "tools/studio-op/tools-contract.mjs", "docs/system/domains/tasks.md" };
        var selection = RunSkillSelector.Select("T-1", "coding", Forecast(paths), []);

        foreach (var id in new[] { "studio/operator", "studio/task-api" })
        {
            var installed = Assert.Single(RunSkillSelector.InstalledPackages(), package => package.Sidecar?.Id == id);
            Assert.Null(installed.Error);
            var sidecar = installed.Sidecar!;
            var package = new RunSkillPackage(id, installed.Bundle, sidecar.Triggers.Modes,
                sidecar.Triggers.AnyOf.SelectMany(selector => selector.Paths).ToArray());
            Assert.True(RunSkillPolicy.Matches(package, "coding", paths));
            Assert.False(string.IsNullOrWhiteSpace(package.Text));
            Assert.DoesNotContain(selection.Packages, entry => entry.SkillId == id);
            Assert.DoesNotContain(selection.Receipt.Candidates, entry => entry.SkillId == id);
        }
        Assert.Empty(selection.PromptText);
        Assert.Empty(RunSkillPolicy.Delivery(selection, paths));

        // The same delivery check still extends a declared skill discovered in the diff.
        var extension = Assert.Single(RunSkillPolicy.Delivery(selection, [.. paths, "backend/Features/Tasks/Y.cs"]));
        Assert.Equal(("studio/dotnet", RunSkillSelection.Extension), (extension.SkillId, extension.Reason));
    }

    [Fact]
    public void Brief_paths_and_forecast_produce_an_audited_prompt_in_platform_rule_order()
    {
        var task = Card();
        var store = CreateDispatchStore(task, @"backend\Features\Tasks\Y.cs");
        var service = new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance, dispatch: store);
        const string authored = "Change `frontend/src/app/x.component.scss`. Review the prose terms UI and Angular.";
        var prepared = service.Prepare(task, authored, null, launchCli: "codex");
        var selection = RunSkillSelector.Bind(task, prepared.Skills!, "attempt-1");

        Assert.StartsWith(prepared.SkillPlatformRules!.TrimEnd(), prepared.LaunchPrompt);
        Assert.Contains(selection.Packages.Single(skill => skill.SkillId == "studio/design").Text!, prepared.LaunchPrompt);
        Assert.True(prepared.LaunchPrompt.IndexOf("## Developer skills", StringComparison.Ordinal)
                    < prepared.LaunchPrompt.IndexOf(authored, StringComparison.Ordinal));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "results")));
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        var receipt = json.RootElement;
        Assert.Equal("attempt-1", receipt.GetProperty("attemptId").GetString());
        Assert.Equal("AGT-TEST", receipt.GetProperty("taskKey").GetString());
        Assert.Equal("developer", receipt.GetProperty("roleId").GetString());
        Assert.NotEmpty(receipt.GetProperty("roleRevision").GetString()!);
        Assert.NotEmpty(receipt.GetProperty("forecastId").GetString()!);
        Assert.Equal("base", receipt.GetProperty("forecastBaseSha").GetString());
        Assert.Equal("cited", receipt.GetProperty("forecastConfidence").GetString());
        Assert.All(receipt.GetProperty("candidates").EnumerateArray(), entry =>
        {
            Assert.Equal("included", entry.GetProperty("reason").GetString());
            Assert.Equal("1.0.0", entry.GetProperty("version").GetString());
            Assert.Equal(64, entry.GetProperty("contentDigest").GetString()!.Length);
            Assert.True(entry.GetProperty("tokenCount").GetInt32() > 0);
        });
    }

    [Fact]
    public void Fix_round_reuses_first_selection_after_forecast_and_brief_change()
    {
        var task = Card();
        var store = CreateDispatchStore(task, "backend/Tasks/Y.cs");
        var service = new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance, dispatch: store);
        var first = RunSkillSelector.Bind(task, service.Prepare(task, "Implement the task.", null,
            launchCli: "codex").Skills!, "initial");
        store.Write(task.ProjectName, task.TaskKey, Forecast(["frontend/src/app/x.component.scss"]));
        var fix = RunSkillSelector.Bind(task, service.Prepare(task, "Fix frontend/src/app/x.component.scss.",
            null, launchCli: "codex", rulesOnly: true).Skills!, "review-fix");
        Assert.Equal(first.Receipt.SelectionId, fix.Receipt.SelectionId);
        Assert.Equal("review-fix", fix.Receipt.AttemptId);
        Assert.Equal(first.PromptText, fix.PromptText);
        Assert.Equal(new[] { "included", "excluded-trigger", "excluded-trigger" },
            fix.Receipt.Candidates.Select(entry => entry.Reason));
    }

    [Fact]
    public void Pin_without_retained_text_records_source_missing_and_refuses_a_required_skill()
    {
        var digest = new string('c', 64);
        var pinned = new Dictionary<string, AgentStudio.TeamMembers.PinnedSkillText>
        {
            ["studio/dotnet"] = new("1.0.0", digest, null),
        };
        var selection = RunSkillSelector.Select("T-1", "coding", Forecast(["backend/Features/Tasks/Y.cs"]), [],
            pinned: pinned);

        var entry = selection.Receipt.Candidates.Single(candidate => candidate.SkillId == "studio/dotnet");
        Assert.Equal(("1.0.0", digest, (int?)null, RunSkillSelection.SourceMissing),
            (entry.Version, entry.ContentDigest, entry.TokenCount, entry.Reason));
        Assert.Null(selection.Packages.Single(package => package.SkillId == "studio/dotnet").Text);
        var failure = AiOperatorDecisionGateway.AdmitSkills(selection, selection.Receipt.Candidates);
        Assert.Equal(RunSkillSelection.PinMissing, failure?.Code);

        var task = Card();
        RunSkillSelector.Bind(task, selection, "refused", failure);
        Assert.Null(RunSkillSelector.ReadPin(task));
        var evidence = Assert.Single(Directory.GetFiles(Path.Combine(_folder, "results"), "skill-delivery-*-failed.json"));
        using var json = JsonDocument.Parse(File.ReadAllText(evidence));
        Assert.Equal(RunSkillSelection.PinMissing, json.RootElement.GetProperty("reason").GetString());

        // Without the pin the same missing source is not a pin refusal.
        Assert.Null(RunSkillPolicy.AdmissionFailure(selection with { PinnedSkillIds = [] }, selection.Receipt.Candidates));
    }

    [Fact]
    public void Missing_pinned_text_of_an_optional_skill_does_not_refuse_admission()
    {
        var selection = Selection(("procedure", "task-procedure", 100), ("dotnet", "area-best-practice", 100));
        selection = selection with
        {
            PinnedSkillIds = ["procedure"],
            Receipt = selection.Receipt with
            {
                Candidates = [selection.Receipt.Candidates[0] with { Reason = RunSkillSelection.SourceMissing, TokenCount = null },
                    selection.Receipt.Candidates[1]],
            },
        };
        Assert.Null(RunSkillPolicy.AdmissionFailure(selection, selection.Receipt.Candidates));
    }

    [Fact]
    public void Three_required_skills_fit_in_priority_order()
    {
        var selection = Selection(
            ("angular", "area-best-practice", 979),
            ("design", "role-knowledge", 1402),
            ("dotnet", "area-best-practice", 813));
        var candidates = RunSkillPolicy.ApplyBudget(selection);

        Assert.Equal(new[] { "dotnet", "angular", "design" }, candidates.Select(entry => entry.SkillId));
        Assert.All(candidates, entry => Assert.Equal(RunSkillSelection.Included, entry.Reason));
        Assert.Null(AiOperatorDecisionGateway.AdmitSkillContext(selection, candidates));
    }

    [Theory]
    [InlineData("task-procedure")]
    [InlineData("project-knowledge")]
    public void Optional_skill_over_budget_does_not_refuse_admission(string kind)
    {
        var selection = Selection(
            ("procedure", kind, 4638),
            ("angular", "area-best-practice", 979),
            ("design", "role-knowledge", 1402));
        var candidates = RunSkillPolicy.ApplyBudget(selection);

        Assert.Equal(new[] { "angular", "design", "procedure" }, candidates.Select(entry => entry.SkillId));
        Assert.All(candidates.Take(2), entry => Assert.Equal(RunSkillSelection.Included, entry.Reason));
        Assert.Equal(RunSkillSelection.OmittedBudget, candidates[2].Reason);
        Assert.Null(AiOperatorDecisionGateway.AdmitSkillContext(selection, candidates));
    }

    [Fact]
    public void Required_skill_precedes_a_smaller_optional_skill()
    {
        var selection = Selection(
            ("optional", "task-procedure", 1),
            ("required", "role-knowledge", 6000));
        var candidates = RunSkillPolicy.ApplyBudget(selection);
        Assert.Equal("required", candidates[0].SkillId);
        Assert.Equal(RunSkillSelection.Included, candidates[0].Reason);
        Assert.Equal(RunSkillSelection.OmittedBudget, candidates[1].Reason);
        Assert.Null(RunSkillPolicy.AdmissionFailure(selection, candidates));
    }

    [Fact]
    public void Required_skill_over_budget_is_refused_by_gateway()
    {
        var selection = Selection(
            ("angular", "area-best-practice", 5999),
            ("dotnet", "role-knowledge", 2));
        var candidates = RunSkillPolicy.ApplyBudget(selection);

        Assert.Equal("angular", candidates[1].SkillId);
        Assert.Equal(RunSkillSelection.OmittedBudget, candidates[1].Reason);
        Assert.Equal(RunSkillSelection.Overflow, AiOperatorDecisionGateway.AdmitSkillContext(selection, candidates));
    }

    [Fact]
    public void Optional_size_limit_and_tie_breaks_are_deterministic()
    {
        var selection = Selection(
            ("oversize", "task-procedure", 5001),
            ("b", "project-knowledge", 500),
            ("a", "task-procedure", 500),
            ("limit", "task-procedure", 5000));
        var candidates = RunSkillPolicy.ApplyBudget(selection);

        Assert.Equal(new[] { "a", "b", "limit", "oversize" }, candidates.Select(entry => entry.SkillId));
        Assert.All(candidates.Take(3), entry => Assert.Equal(RunSkillSelection.Included, entry.Reason));
        Assert.Equal(RunSkillSelection.OmittedSize, candidates[3].Reason);
        Assert.Equal(candidates.ToArray(), RunSkillPolicy.ApplyBudget(selection).ToArray());
        var reversed = selection with { Receipt = selection.Receipt with
            { Candidates = selection.Receipt.Candidates.Reverse().ToArray() } };
        Assert.Equal(candidates.ToArray(), RunSkillPolicy.ApplyBudget(reversed).ToArray());
        Assert.Null(RunSkillPolicy.AdmissionFailure(selection, candidates));
    }

    [Fact]
    public void Delivery_records_optional_omissions_and_only_renders_fitting_extensions()
    {
        var selection = Selection(
            ("initial", "area-best-practice", 4000),
            ("procedure", "task-procedure", 4638),
            ("oversize", "project-knowledge", 5001),
            ("small", "role-knowledge", 1000));
        selection = selection with { Receipt = selection.Receipt with
        {
            Candidates = selection.Receipt.Candidates.Select(entry => entry.SkillId == "initial"
                ? entry : entry with { Reason = "excluded-trigger" }).ToArray(),
        } };

        var entries = RunSkillPolicy.Delivery(selection, ["changed.cs"]);

        Assert.Equal(new[] { "small", "procedure", "oversize" }, entries.Select(entry => entry.SkillId));
        Assert.Equal(new[] { RunSkillSelection.Extension, RunSkillSelection.OmittedBudget, RunSkillSelection.OmittedSize },
            entries.Select(entry => entry.Reason));
        Assert.Null(RunSkillPolicy.AdmissionFailure(selection, entries));
        Assert.Contains("small text", selection.ExtensionPrompt(entries));
        Assert.DoesNotContain("procedure text", selection.ExtensionPrompt(entries));
        Assert.DoesNotContain("oversize text", selection.ExtensionPrompt(entries));
        var revised = selection.Revise(entries);
        Assert.Equal(RunSkillSelection.OmittedBudget, revised.Candidates.Single(entry => entry.SkillId == "procedure").Reason);
    }

    [Fact]
    public void Delivery_counts_completed_extensions_against_remaining_allowance()
    {
        var selection = Selection(
            ("initial", "area-best-practice", 4000),
            ("completed", "role-knowledge", 1500),
            ("optional", "project-knowledge", 501));
        selection = selection with { Receipt = selection.Receipt with
        {
            Candidates = [
                selection.Receipt.Candidates[0],
                selection.Receipt.Candidates[1] with { Reason = RunSkillSelection.Extension },
                selection.Receipt.Candidates[2] with { Reason = "excluded-trigger" },
            ],
        } };
        var entries = RunSkillPolicy.Delivery(selection, ["changed.cs"]);
        Assert.Equal(RunSkillSelection.OmittedBudget, Assert.Single(entries).Reason);
        Assert.Null(RunSkillPolicy.AdmissionFailure(selection, entries));
    }

    [Fact]
    public void Three_extensions_are_available_and_a_failure_names_the_missing_skills()
    {
        var selection = Selection(("initial", "area-best-practice", 10), ("late", "area-best-practice", 10),
            ("optional", "task-procedure", 10));
        foreach (var expected in new int?[] { 1, 2, 3, null })
        {
            Assert.Equal(expected, RunSkillPolicy.NextExtension(selection));
            selection = selection with { Receipt = selection.Revise([]) };
        }

        var entries = new[]
        {
            selection.Receipt.Candidates.Single(entry => entry.SkillId == "late") with { Reason = RunSkillSelection.Extension },
            selection.Receipt.Candidates.Single(entry => entry.SkillId == "optional") with { Reason = RunSkillSelection.OmittedBudget },
        };
        Assert.Equal("code (missing skills: late)", RunSkillPolicy.DeliveryFailure("code", entries));
        var overflow = entries[0] with { Reason = RunSkillSelection.OmittedBudget };
        Assert.Equal("code (missing skills: late)", RunSkillPolicy.DeliveryFailure("code", [overflow, entries[1]],
            new("code", "detail", [overflow])));
        Assert.Equal("code", RunSkillPolicy.DeliveryFailure("code", [entries[1]]));
    }

    [Fact]
    public void Legacy_selection_without_role_content_keeps_required_overflow()
    {
        var selection = Selection(("legacy", "task-procedure", 6001)) with { RoleContent = null };
        var candidates = RunSkillPolicy.ApplyBudget(selection);
        Assert.Equal(RunSkillSelection.OmittedBudget, Assert.Single(candidates).Reason);
        Assert.Equal(RunSkillSelection.Overflow, RunSkillPolicy.AdmissionFailure(selection, candidates));
    }

    [Fact]
    public void Required_dependency_is_delivered_with_reason_required_by_inside_the_allowance()
    {
        var catalogue = new[]
        {
            Skill("studio/dotnet", 3000, requires: [new("fixture/core", "^1.0.0")]),
            Skill("fixture/core", 2500),
            Skill("studio/angular", 100, requires: [new("fixture/ui", "~1.0")], paths: ["frontend/**"]),
            Skill("fixture/ui", 200),
        };

        var selection = RunSkillSelector.Select("T-1", "coding", null, ["backend/Features/Tasks/Y.cs"], catalogue);

        var reasons = selection.Receipt.Candidates.ToDictionary(entry => entry.SkillId, entry => entry.Reason);
        Assert.Equal(RunSkillSelection.Included, reasons["studio/dotnet"]);
        Assert.Equal(RunSkillSelection.RequiredBy, reasons["fixture/core"]);
        Assert.Equal("excluded-trigger", reasons["studio/angular"]);
        Assert.Equal(RunSkillSelection.ExcludedDependency, reasons["fixture/ui"]);
        Assert.Equal(2500, selection.Receipt.Candidates.Single(entry => entry.SkillId == "fixture/core").TokenCount);
        Assert.Contains(Text("fixture/core", 2500), selection.PromptText);
        Assert.DoesNotContain(Text("fixture/ui", 200), selection.PromptText);
        Assert.Null(AiOperatorDecisionGateway.AdmitSkills(selection, selection.Receipt.Candidates));

        // The requirement counts against the same allowance as the skill that needs it.
        catalogue[0] = Skill("studio/dotnet", 3600, requires: [new("fixture/core", "^1.0.0")]);
        var overflow = RunSkillSelector.Select("T-1", "coding", null, ["backend/Features/Tasks/Y.cs"], catalogue);
        var failure = AiOperatorDecisionGateway.AdmitSkills(overflow, overflow.Receipt.Candidates);
        Assert.Equal(RunSkillSelection.Overflow, failure?.Code);
        Assert.Equal("studio/dotnet", Assert.Single(failure!.Skills).SkillId);

        // An extension brings the requirement of the extended skill along.
        var extension = RunSkillPolicy.Delivery(selection, ["frontend/src/app/x.component.ts"]);
        Assert.Equal(new[] { ("fixture/ui", RunSkillSelection.Extension), ("studio/angular", RunSkillSelection.Extension) },
            extension.Select(entry => (entry.SkillId, entry.Reason)).Order());
        Assert.Null(RunSkillPolicy.Admit(selection, extension));
    }

    [Fact]
    public void Two_conflicting_matched_skills_fail_admission_naming_both_ids()
    {
        var catalogue = new[]
        {
            Skill("studio/angular", 100, paths: ["frontend/**"], conflictsWith: ["studio/design"]),
            Skill("studio/design", 100, paths: ["frontend/**"]),
            Skill("studio/dotnet", 100),
        };

        var selection = RunSkillSelector.Select("T-1", "coding", null, ["frontend/src/app/x.component.scss"], catalogue);

        Assert.Equal(["studio/angular"], selection.Packages.Single(package => package.SkillId == "studio/design").ConflictsWith);
        var failure = AiOperatorDecisionGateway.AdmitSkills(selection, selection.Receipt.Candidates);
        Assert.Equal(RunSkillSelection.Conflict, failure?.Code);
        Assert.Equal(new[] { "studio/angular", "studio/design" }, failure!.Skills.Select(entry => entry.SkillId));
        Assert.Contains("studio/angular and studio/design", failure.Detail);
        Assert.Equal(RunSkillSelection.Conflict, AiOperatorDecisionGateway.AdmitSkillContext(selection, selection.Receipt.Candidates));

        var task = Card();
        RunSkillSelector.Bind(task, selection, "attempt-1", failure);
        Assert.Null(RunSkillSelector.ReadPin(task));
        var evidence = Directory.GetFiles(TaskPaths.ResultsDir(_folder), "skill-delivery-*-failed.json")
            .Select(file => JsonSerializer.Deserialize<RunSkillDeliveryEvidence>(File.ReadAllText(file),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToArray();
        Assert.Equal(new[] { "studio/angular", "studio/design" },
            evidence.Select(entry => Assert.Single(entry.Receipt.Candidates).SkillId).Order());
        Assert.All(evidence, entry => Assert.Equal(RunSkillSelection.Conflict, entry.Reason));

        // Only one of the two matched: admission passes, and an extension that adds the other fails.
        var single = RunSkillSelector.Select("T-1", "coding", null, ["frontend/src/app/x.component.scss"],
            [catalogue[0], catalogue[1] with { Sidecar = catalogue[1].Sidecar! with
                { Triggers = new([new(["docs/quality/design/**"])], ["coding", "concept"]) } }]);
        Assert.Null(AiOperatorDecisionGateway.AdmitSkills(single, single.Receipt.Candidates));
        var entries = RunSkillPolicy.Delivery(single, ["docs/quality/design/rules.md"]);
        Assert.Equal(RunSkillSelection.Conflict, RunSkillPolicy.Admit(single, entries)?.Code);
    }

    [Fact]
    public void Delivered_skill_whose_requirement_cannot_be_delivered_fails_admission()
    {
        var selection = Selection(("dependent", "area-best-practice", 100), ("required", "area-best-practice", 100));
        selection = selection with
        {
            Receipt = selection.Receipt with
            {
                Candidates = [selection.Receipt.Candidates[0],
                    selection.Receipt.Candidates[1] with { Reason = RunSkillSelection.SourceMissing }],
            },
            Packages = [selection.Packages[0] with { Requires = ["required"] }, selection.Packages[1]],
        };

        var candidates = RunSkillPolicy.ApplyRequirements(selection);
        Assert.Equal(RunSkillSelection.SourceMissing, candidates[1].Reason);
        var failure = RunSkillPolicy.Admit(selection, candidates);
        Assert.Equal(RunSkillSelection.DependencyMissing, failure?.Code);
        Assert.Equal("dependent", Assert.Single(failure!.Skills).SkillId);
    }

    [Fact]
    public void Required_by_overrides_the_optional_kind_of_the_requirement()
    {
        var selection = Selection(("procedure", "task-procedure", 5001), ("dependent", "area-best-practice", 100));
        selection = selection with
        {
            Receipt = selection.Receipt with
            {
                Candidates = [selection.Receipt.Candidates[0] with { Reason = "excluded-trigger" },
                    selection.Receipt.Candidates[1]],
            },
            Packages = [selection.Packages[0], selection.Packages[1] with { Requires = ["procedure"] }],
        };
        selection = selection with { Receipt = selection.Receipt with { Candidates = RunSkillPolicy.ApplyRequirements(selection) } };

        var candidates = RunSkillPolicy.ApplyBudget(selection);
        Assert.Equal(new[] { ("dependent", RunSkillSelection.Included), ("procedure", RunSkillSelection.RequiredBy) },
            candidates.Select(entry => (entry.SkillId, entry.Reason)));
        Assert.Null(RunSkillPolicy.Admit(selection, candidates));
    }

    private static string Text(string id, int tokens) => (id + " ").PadRight(tokens * 4, 'x');

    private static InstalledSkillPackage Skill(string id, int tokens, IReadOnlyList<SkillRequirementV1>? requires = null,
        IReadOnlyList<string>? conflictsWith = null, IReadOnlyList<string>? paths = null) =>
        SkillCatalogueRelationTests.Package(id, requires: requires, conflictsWith: conflictsWith,
            text: Text(id, tokens), paths: paths);

    private static RunSkillSelection Selection(params (string Id, string Kind, int Tokens)[] skills) =>
        new(new("selection", "task", "attempt", "coding", "developer", "revision", null, null, null, 1,
                skills.Select(skill => new RunSkillCandidate(skill.Id, "1.0.0", "digest", skill.Tokens,
                    RunSkillSelection.Included)).ToArray()),
            skills.Select(skill => new RunSkillPackage(skill.Id, skill.Id + " text", ["coding"], ["**/*.cs"])).ToArray())
        {
            RoleContent = JsonSerializer.Serialize(new
            {
                skills = skills.Select(skill => new { id = skill.Id, kind = skill.Kind }),
            }),
        };

    private TaskInfo Card() => new()
    {
        Id = "skill-test", FolderPath = _folder, ProjectName = "Studio", Key = "AGT-TEST",
        TaskKey = "Studio::skill-test", Mode = "coding",
    };

    private DispatchStore CreateDispatchStore(TaskInfo task, string forecastPath)
    {
        var store = new DispatchStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Dispatch:StoragePath"] = Path.Combine(_folder, "dispatch") }).Build());
        store.Write(task.ProjectName, task.TaskKey, Forecast([forecastPath]));
        return store;
    }

    private static TouchForecastV1 Forecast(string[] paths) =>
        new([], paths, [], [], "cited", "index-revision") { IntegrationTip = "base" };

    public void Dispose() => TestTempRoot.TryDelete(_folder);
}
