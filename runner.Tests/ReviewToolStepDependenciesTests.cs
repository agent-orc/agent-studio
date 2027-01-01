using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-4654: which review tool steps may run side by side.</summary>
public sealed class ReviewToolStepDependenciesTests
{
    private const string ReleaseScript = """
        #!/usr/bin/env bash
        set -euo pipefail
        # Match the configuration of the published server and worker projects.
        for project in \
          backend/OrchestratorApi.csproj \
          runner/AgentRunner.csproj \
          task-server/TaskServer.csproj; do
          dotnet build "$project" --configuration Release --no-restore -p:UseSharedCompilation=false
        done
        """;

    private const string FrontendWrapper = """
        #!/bin/sh
        set -eu
        repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
        cd "$repo_root/frontend"
        exec corepack npm "$@"
        """;

    private static readonly Dictionary<string, string> Scripts = new(StringComparer.Ordinal)
    {
        ["scripts/check-release-build.sh"] = ReleaseScript,
        ["scripts/npm-frontend.sh"] = FrontendWrapper,
    };

    // The command shapes of a recent review of this repository (AGT-4644 evidence).
    internal static IReadOnlyList<ReviewCommandDto> RepositoryPlan() =>
    [
        Shell("verify-1", "build-tests", "dotnet build -maxcpucount:2 -nodeReuse:false agent-taskboard.sln --no-restore"),
        Shell("verify-2", "build-tests", "bash scripts/check-release-build.sh"),
        Shell("verify-3", "build-tests", "bash scripts/npm-frontend.sh run build"),
        Shell("verify-4", "lint", "bash scripts/npm-frontend.sh run lint"),
        Shell("verify-5", "build-tests", Test("backend.Tests/OrchestratorApi.Tests.csproj",
            "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard|Category=ReviewBase)")),
        Shell("verify-6", "build-tests", Test("runner.Tests/AgentRunner.Tests.csproj",
            "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)")),
        Shell("verify-7", "build-tests", Test("backend.Tests/OrchestratorApi.Tests.csproj",
            "((Category!=MachineBound)&(FullyQualifiedName~TeamMemberEndpointsTests))&(Category!=Guard&FullyQualifiedName!~.Architecture.&Category!=ReviewBase)")),
        Shell("verify-8", "build-tests", "bash scripts/npm-frontend.sh run test:ci -- --include src/app/app.spec.ts"),
        new ReviewCommandDto("code-quality", "code-quality", "claude", ["-p"], ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: "review"),
    ];

    internal static ReviewCommandDto Shell(string step, string aspect, string script)
        => new(step, aspect, "sh", ["-lc", script], CompareToBaseline: true);

    internal static string Test(string project, string filter)
        => "dotnet test -maxcpucount:2 -nodeReuse:false --logger \"console;verbosity=normal\" " +
           "--logger \"trx;LogFilePrefix=review-timing\" --blame-hang-timeout 10m --blame-hang-dump-type none " +
           $"{project} --no-build --filter \"{filter}\"";

    [Theory]
    [InlineData("verify-5", "verify-1", "verify-2")]
    [InlineData("verify-8", "verify-3")]
    public void Studio_replays_only_the_builds_of_the_pending_suite(string stepId, params string[] expected)
    {
        var tools = RepositoryPlan().Where(command => !ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .Select(command => command with
            {
                VerifyKind = command.StepId switch
                {
                    "verify-1" or "verify-2" or "verify-3" => "Build",
                    "verify-4" => "Lint",
                    _ => "Test",
                },
            }).ToArray();
        var plan = new ReviewPlanDto(ReviewToolStepDependencies.Mark(tools, Scripts.GetValueOrDefault), ["build-tests"]);
        var hits = tools.Where(command => command.StepId != stepId)
            .Select(command => command.StepId).ToArray();

        var kept = ReviewVerifyReceiptReuse.WithoutBuildsOfExecutedTests(plan.Commands, plan, hits);
        Assert.Equal(expected, hits.Except(kept));
        Assert.Equal(expected, ReviewToolStepDependencies.PrerequisiteBuilds(plan, stepId).Select(build => build.StepId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Repository_plan_runs_frontend_and_lint_beside_the_dotnet_build_and_tests_after_it(bool legacy)
    {
        var marked = ReviewToolStepDependencies.Mark(RepositoryPlan(), name =>
            !legacy && name == "scripts/check-release-build.sh"
                ? ReleaseScript.Replace(" -p:UseSharedCompilation=false", "")
                : Scripts.GetValueOrDefault(name));
        var dependsOn = marked.Where(command => command.DependsOn is not null)
            .ToDictionary(command => command.StepId, command => command.DependsOn!);

        Assert.Empty(dependsOn["verify-1"]);
        Assert.Equal(["verify-1"], dependsOn["verify-2"]);
        Assert.Empty(dependsOn["verify-3"]);
        Assert.Equal(["verify-3"], dependsOn["verify-4"]);
        Assert.Equal(["verify-1", "verify-2"], dependsOn["verify-5"]);
        Assert.Equal(["verify-1", "verify-2"], dependsOn["verify-6"]);
        // The second run of the same test project waits for the first.
        Assert.Equal(["verify-1", "verify-2", "verify-5"], dependsOn["verify-7"]);
        Assert.Equal(["verify-3", "verify-4"], dependsOn["verify-8"]);
        // Agent aspects already run after every tool step and stay unmarked.
        Assert.Null(marked.Single(command => command.StepId == "code-quality").DependsOn);
        Assert.True(ReviewToolStepDependencies.AllowsOverlap(marked));
    }

    [Fact]
    public void Unreadable_or_unknown_script_keeps_the_serial_order_around_it()
    {
        var marked = ReviewToolStepDependencies.Mark(RepositoryPlan(), _ => null);
        var dependsOn = marked.Where(command => command.DependsOn is not null)
            .ToDictionary(command => command.StepId, command => command.DependsOn!);

        Assert.Equal(["verify-1"], dependsOn["verify-2"]);
        Assert.Equal(["verify-1", "verify-2"], dependsOn["verify-3"]);
        Assert.Equal(["verify-1", "verify-2", "verify-3"], dependsOn["verify-4"]);
        Assert.Equal(ReviewToolStepDependencies.StepArea.Opaque,
            ReviewToolStepDependencies.Classify(Shell("x", "build-tests", "bash scripts/base-product-start.sh")).Area);
    }

    [Theory]
    [InlineData("dotnet test backend.Tests/Api.Tests.csproj --filter X", ReviewToolStepDependencies.StepArea.DotNetBuild)]
    [InlineData("dotnet test backend.Tests/Api.Tests.csproj --no-build", ReviewToolStepDependencies.StepArea.DotNetTest)]
    [InlineData("dotnet build -maxcpucount:2 -nodeReuse:false app.sln", ReviewToolStepDependencies.StepArea.DotNetBuild)]
    [InlineData("dotnet run --project tools/x", ReviewToolStepDependencies.StepArea.Opaque)]
    [InlineData("npm run lint", ReviewToolStepDependencies.StepArea.Node)]
    [InlineData("npm run e2e", ReviewToolStepDependencies.StepArea.Opaque)]
    [InlineData("docker compose up -d", ReviewToolStepDependencies.StepArea.Opaque)]
    [InlineData("dotnet build app.sln && npm run build", ReviewToolStepDependencies.StepArea.Opaque)]
    [InlineData("git status --short", ReviewToolStepDependencies.StepArea.Opaque)]
    public void Steps_are_classified_conservatively(string script, ReviewToolStepDependencies.StepArea area)
        => Assert.Equal(area, ReviewToolStepDependencies.Classify(Shell("x", "build-tests", script)).Area);

    [Theory]
    [InlineData("dotnet build app.sln && test -f frontend/dist/index.html")]
    [InlineData("dotnet build app.sln; test -f frontend/dist/index.html")]
    [InlineData("dotnet build app.sln | tee frontend/dist/check.log")]
    [InlineData("dotnet build app.sln > frontend/dist/check.log")]
    [InlineData("dotnet build app.sln\ntest -f frontend/dist/index.html")]
    [InlineData("dotnet build \"$(cat frontend/dist/project.txt)\"")]
    [InlineData("printf 'dotnet build app.sln'")]
    [InlineData("bash scripts/check-release-build.sh")]
    public void A_command_that_may_read_frontend_output_waits_for_the_frontend_build(string check)
    {
        var plan = new[]
        {
            Shell("frontend", "build-tests", "npm run build"),
            Shell("check", "build-tests", check),
            Shell("build", "build-tests", "dotnet build app.sln"),
        };

        var marked = ReviewToolStepDependencies.Mark(plan, _ => ReleaseScript + "\ntest -f frontend/dist/index.html");

        Assert.Equal(["frontend"], marked[1].DependsOn);
        Assert.Equal(["check"], marked[2].DependsOn);
    }

    [Fact]
    public void Unmarked_and_invalid_marks_resolve_to_the_serial_order()
    {
        var legacy = RepositoryPlan();
        var resolved = ReviewToolStepDependencies.Resolve(legacy);
        Assert.Equal(["verify-1", "verify-2", "verify-3"], resolved["verify-4"]);
        Assert.False(ReviewToolStepDependencies.AllowsOverlap(legacy));

        // A mark naming a later or unknown step is not trusted.
        var invalid = legacy.Select(command => command.StepId switch
        {
            "verify-3" => command with { DependsOn = ["verify-8"] },
            "verify-4" => command with { DependsOn = ["missing"] },
            _ => command with { DependsOn = command.ExecutionKind == ReviewCommandKinds.Tool ? [] : null },
        }).ToArray();
        var guarded = ReviewToolStepDependencies.Resolve(invalid);
        Assert.Equal(["verify-1", "verify-2"], guarded["verify-3"]);
        Assert.Equal(["verify-1", "verify-2", "verify-3"], guarded["verify-4"]);
        Assert.Empty(guarded["verify-5"]);
    }

    [Fact]
    public void Plan_without_marks_keeps_its_json_and_library_digest()
    {
        var command = Shell("verify-1", "build-tests", "dotnet build app.sln");
        Assert.DoesNotContain("dependsOn", JsonSerializer.Serialize(command, JsonSerializerOptions.Web),
            StringComparison.OrdinalIgnoreCase);

        var marked = ReviewToolStepDependencies.Mark(RepositoryPlan(), Scripts.GetValueOrDefault);
        var plan = new ReviewPlanDto(marked.Where(item => item.ExecutionKind == ReviewCommandKinds.Tool).ToArray(),
            ["build-tests", "lint"], LibraryVersion: ReviewLibraryStepPolicy.Version);
        var sealedPlan = ReviewLibraryStepPolicy.Seal(plan, new string('a', 40));
        var roundTrip = JsonSerializer.Deserialize<ReviewPlanDto>(
            JsonSerializer.Serialize(sealedPlan, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;

        Assert.True(ReviewLibraryStepPolicy.ValidPlan(roundTrip, new string('a', 40)));
        // Only an executor that reads the mark is handed the sealed plan.
        Assert.Contains(ReviewCapabilities.ToolStepDependencies, ReviewLibraryStepPolicy.RequiredCapabilities(roundTrip));
        var current = ReviewLibraryStepPolicy.RequiredCapabilities(roundTrip).ToHashSet(StringComparer.Ordinal);
        Assert.True(ReviewLibraryStepPolicy.Supports(roundTrip, current));
        current.Remove(ReviewCapabilities.ToolStepDependencies);
        Assert.Equal([ReviewCapabilities.ToolStepDependencies], ReviewLibraryStepPolicy.MissingCapabilities(roundTrip, current));
        var unmarked = ReviewLibraryStepPolicy.Seal(new ReviewPlanDto([command], ["build-tests"],
            LibraryVersion: ReviewLibraryStepPolicy.Version), new string('a', 40));
        Assert.DoesNotContain(ReviewCapabilities.ToolStepDependencies, ReviewLibraryStepPolicy.RequiredCapabilities(unmarked));
        Assert.Equal(["verify-1"], roundTrip.Commands.Single(item => item.StepId == "verify-2").DependsOn);
        // The mark is part of the sealed command: changing it breaks the seal.
        var tampered = roundTrip with
        {
            Commands = roundTrip.Commands.Select(item => item.StepId == "verify-2" ? item with { DependsOn = [] } : item).ToArray(),
        };
        Assert.False(ReviewLibraryStepPolicy.ValidPlan(tampered, new string('a', 40)));
    }

    [Fact]
    public void Execution_cpu_share_rewrites_only_the_frozen_cap()
    {
        string[] shell = ["-lc", "dotnet build -maxcpucount:2 -nodeReuse:false app.sln"];
        Assert.Equal(["-lc", "dotnet build -maxcpucount:3 -nodeReuse:false app.sln"],
            ReviewPlanResourcePolicy.ForEnvelope(shell, 3));
        string[] direct = ["build", "-maxcpucount:2", "-nodeReuse:false", "app.sln"];
        Assert.Equal(["build", "-maxcpucount:1", "-nodeReuse:false", "app.sln"],
            ReviewPlanResourcePolicy.ForEnvelope(direct, 1));
        string[] other = ["-lc", "npm run build"];
        Assert.Same(other, ReviewPlanResourcePolicy.ForEnvelope(other, 3));
    }
}
