using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

internal static class ReviewRepositoryCompatibilityFixture
{
    internal static void Write(string root, string field)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, ".agent-studio")).FullName;
        File.WriteAllText(Path.Combine(directory, "prepare"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(directory, "project.yml"), $$"""
            schemaVersion: 1
            stack: [custom]
            {{field}}: true
            commands:
              prepare: .agent-studio/prepare
              build: [echo build]
              test:
                - dotnet test Checks.csproj
              lint: []
            testSuites:
              - id: checks
                category: routine
                expectedDurationSeconds: 1
                command: dotnet test Checks.csproj
            """);
        File.WriteAllText(Path.Combine(directory, "test-quarantine.json"), $$"""
            { "tests": [], "{{field}}": true }
            """);
        File.WriteAllText(Path.Combine(directory, "review-base.json"), $$"""
            [{ "suite": "checks", "paths": ["*"], "requiredClasses": ["Example.KnownTests"], "{{field}}": true }]
            """);
    }

    internal static void AssertRead(ReviewPlanDto plan, string field)
    {
        Assert.Contains(plan.Commands, command => command.RequiredTests?.Classes.Contains("Example.KnownTests") == true);
        foreach (var file in new[] { "project.yml", "test-quarantine.json", "review-base.json" })
            Assert.Single(plan.SuiteSelection!.Reasons, reason => reason.Contains(file) && reason.Contains(field)
                && reason.Contains("reader version"));
    }
}
