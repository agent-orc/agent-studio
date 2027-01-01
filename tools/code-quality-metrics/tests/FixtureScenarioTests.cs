using Xunit;

namespace AgentStudio.CodeQualityMetrics.Tests;

/// <summary>The six small fixture scenarios named in the AGT-5781 acceptance criteria.</summary>
public class FixtureScenarioTests
{
    [Fact]
    public void MeasuresCSharpLinesBranchesPartsAndTestNaming()
    {
        using var fixture = new GitFixture();
        var commit = fixture.Commit("add order service",
            ("ServiceA/Features/Orders/OrderService.cs",
                "namespace ServiceA.Features.Orders;\n\n" +
                "public class OrderService\n{\n" +
                "    public int Classify(int amount)\n    {\n" +
                "        if (amount > 0) return 1;\n" +
                "        if (amount < 0) return -1;\n" +
                "        return 0;\n    }\n}\n"),
            ("ServiceA.Tests/OrderServiceTests.cs",
                "namespace ServiceA.Tests;\nusing ServiceA.Features.Orders;\n" +
                "public class OrderServiceTests\n{\n" +
                "    public void ClassifiesPositiveAmounts()\n    {\n" +
                "        var service = new OrderService();\n    }\n}\n"));

        var result = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, null, null, SkipTrendBackfill: true));

        Assert.Equal(RepositoryState.Measured, result.State);
        var product = Assert.Single(result.Files, f => !f.IsTestFile);
        Assert.Equal("ServiceA/Features/Orders/OrderService.cs", product.Path);
        Assert.Equal("ServiceA", product.Part);
        Assert.Equal("Orders", product.Feature);
        Assert.Equal(2, product.Branches);
        Assert.Contains("ServiceA.Tests/OrderServiceTests.cs", product.TestFilesNamingIt);
    }

    [Fact]
    public void ResolvesTypeScriptPathAliasesFromTsConfig()
    {
        using var fixture = new GitFixture();
        var commit = fixture.Commit("add ts alias import",
            ("frontend/tsconfig.json",
                """{ "compilerOptions": { "baseUrl": "src", "paths": { "@app/*": ["app/*"] } } }"""),
            ("frontend/src/app/widgets/widget.service.ts",
                "export class WidgetService {\n    getName(): string { return \"widget\"; }\n}\n"),
            ("frontend/src/app/consumer/consumer.component.ts",
                "import { WidgetService } from '@app/widgets/widget.service';\n\n" +
                "export class ConsumerComponent {\n    constructor(private service: WidgetService) {}\n}\n"));

        var result = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, null, null, SkipTrendBackfill: true));

        var consumer = Assert.Single(result.Files, f => f.Path.EndsWith("consumer.component.ts", StringComparison.Ordinal));
        Assert.Contains("frontend/src/app/widgets/widget.service.ts", consumer.Uses);
    }

    [Fact]
    public void DetectsARingOfThreeFeatures()
    {
        using var fixture = new GitFixture();
        var commit = fixture.Commit("ring of three",
            ("backend/Features/FeatureA/AThing.cs",
                "namespace Backend.Features.FeatureA;\nusing Backend.Features.FeatureB;\n" +
                "public class AThing { public BThing B = new BThing(); }\n"),
            ("backend/Features/FeatureB/BThing.cs",
                "namespace Backend.Features.FeatureB;\nusing Backend.Features.FeatureC;\n" +
                "public class BThing { public CThing C = new CThing(); }\n"),
            ("backend/Features/FeatureC/CThing.cs",
                "namespace Backend.Features.FeatureC;\nusing Backend.Features.FeatureA;\n" +
                "public class CThing { public AThing A = new AThing(); }\n"));

        var result = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, null, null, SkipTrendBackfill: true));

        var ring = Assert.Single(result.Rings);
        Assert.Equal(["FeatureA", "FeatureB", "FeatureC"], ring.Features.OrderBy(f => f, StringComparer.Ordinal));
    }

    [Fact]
    public void TracksARenamedFileAsNewAtItsNewPathAndGoneAtTheOld()
    {
        using var fixture = new GitFixture();
        var baseCommit = fixture.Commit("add original file",
            ("backend/Features/Billing/OldName.cs", "namespace Backend.Features.Billing;\npublic class OldName { }\n"));
        var commit = fixture.CommitRenaming("rename file",
            [("backend/Features/Billing/NewName.cs", "namespace Backend.Features.Billing;\npublic class NewName { }\n")],
            "backend/Features/Billing/OldName.cs");

        var result = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, baseCommit, null, SkipTrendBackfill: true));

        var renamed = Assert.Single(result.Files, f => !f.IsTestFile);
        Assert.Equal("backend/Features/Billing/NewName.cs", renamed.Path);
        Assert.Equal(FileStatus.New, renamed.Status);
    }

    [Fact]
    public void MeasuresWithoutABaseWhenThereIsNoDeploy()
    {
        using var fixture = new GitFixture();
        var commit = fixture.Commit("solo commit",
            ("backend/Features/Billing/Invoice.cs", "namespace Backend.Features.Billing;\npublic class Invoice { }\n"));

        var result = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, null, null, SkipTrendBackfill: true));

        Assert.Null(result.BaseCommit);
        Assert.Equal(commit, result.Trend[^1].Commit);
        var withHistory = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, null, null));
        Assert.All(withHistory.Trend, point => Assert.Equal(commit, point.Commit));
        Assert.All(result.Parts, part => Assert.Null(part.Base));
        Assert.All(result.Files, file => Assert.Equal(FileStatus.Unchanged, file.Status));
    }

    [Fact]
    public void ReportsNoSupportedCodeForAProjectWithNone()
    {
        using var fixture = new GitFixture();
        var commit = fixture.Commit("docs only", ("README.md", "# Just documentation\n"));

        var result = MeasurementRunner.Run(new MeasurementOptions(fixture.RepoPath, commit, null, null, SkipTrendBackfill: true));

        Assert.Equal(RepositoryState.NoSupportedCode, result.State);
        Assert.Empty(result.Files);
        Assert.Empty(result.Parts);
    }
}
