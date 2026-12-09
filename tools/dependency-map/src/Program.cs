using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace AgentStudio.DependencyMap;

internal static class Program
{
    private const string Usage = """
        Usage: dotnet run --project tools/dependency-map/src -- --config <split.json> [options]

          --repo <dir>             Repository root (default: current directory).
          --config <file>          The cut: areas per target project, threshold, pins.
          --plan <file>            Write the versioned plan (file, target project, score, reason).
          --summary <file>         Write the Markdown summary of the plan.
          --facts <file>           Write the per-file facts the plan was built from.
          --from-facts <file>      Plan from facts written by --facts instead of loading the solution.
          --previous-plan <file>   Keep the projects of a reviewed plan for the files it lists.
          --edges <file>           Write area-to-area reference counts as CSV.
          --edges-scope <scope>    production (default), tests, or all.

        Measure backend cut-plan data:
          dotnet run --project tools/dependency-map/src -- measure-production
            --inputs <file> --project-dir <dir> --repo <dir> --out <dir>
            [--generators] [--threads <count>] [--consumers <name=file,...>]

        Test planning exits with code 0 when every test file has a target project, 1 when files are
        unplaced, 2 for invalid arguments or a solution that cannot be loaded.
        """;

    public static async Task<int> Main(string[] args)
    {
        // The plan, the summary and the edges must read the same on every host.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Options options;
        try
        {
            if (args is ["measure-production", .. var measurementArgs])
                return Production.ProductionMeasurement.Run(measurementArgs);

            options = Options.Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        try
        {
            return await RunAsync(options, CancellationToken.None);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or FileNotFoundException)
        {
            Console.Error.WriteLine($"dependency-map: {error.Message}");
            return 2;
        }
    }

    private static async Task<int> RunAsync(Options options, CancellationToken ct)
    {
        var repo = Path.GetFullPath(options.Repo);
        var config = SplitConfig.Load(options.Config);
        if (options.FromFacts is { } saved)
        {
            var known = JsonSerializer.Deserialize<List<FileFacts>>(await File.ReadAllTextAsync(saved, ct), SplitConfig.Json)
                ?? throw new InvalidDataException($"{saved} is empty");
            return await WriteAsync(options, config, repo, known, solution: null, testProjects: [], ct);
        }
        var clock = Stopwatch.StartNew();
        using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string> { ["Configuration"] = "Debug" });
        var failures = new List<string>();
        using var _ = workspace.RegisterWorkspaceFailedHandler(failure =>
        {
            if (failure.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure) lock (failures) failures.Add(failure.Diagnostic.Message);
        });
        var solution = await workspace.OpenSolutionAsync(Path.Combine(repo, config.Solution), cancellationToken: ct);
        Console.Error.WriteLine($"Loaded {solution.Projects.Count()} projects in {clock.Elapsed.TotalSeconds:F0} s");
        foreach (var failure in failures.Distinct().Take(20)) Console.Error.WriteLine($"  workspace: {failure}");

        var collector = new FactCollector(repo, config);
        var testProjects = TestProjects(solution, collector);
        if (testProjects.Count == 0)
            throw new InvalidOperationException($"No project of {config.Solution} lives under {config.TestsRoot}/");

        // A .cs file under the tests root that no project compiles is an orphan.
        // Analyse it with the support project if it exists, so the plan can place it.
        var compiled = testProjects.SelectMany(project => project.Documents).Select(document => document.FilePath)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var orphans = Directory.EnumerateFiles(Path.Combine(repo, config.TestsRoot), "*.cs", SearchOption.AllDirectories)
            .Where(path => collector.IsTestSource(path) && !compiled.Contains(path))
            .Order(StringComparer.Ordinal).ToList();
        if (orphans.Count > 0)
        {
            var host = testProjects.FirstOrDefault(project => project.FilePath == Path.Combine(repo, config.ProjectFile(config.SupportProject.Name)))
                ?? testProjects[0];
            foreach (var orphan in orphans)
            {
                solution = solution.AddDocument(DocumentId.CreateNewId(host.Id), Path.GetFileName(orphan),
                    SourceText.From(await File.ReadAllTextAsync(orphan, ct)), filePath: orphan);
            }
            testProjects = TestProjects(solution, collector);
            Console.Error.WriteLine($"Analysing {orphans.Count} orphan file(s) with {host.Name}");
        }

        var facts = await collector.CollectTestsAsync(testProjects,
            orphans.Select(collector.Relative).ToHashSet(StringComparer.Ordinal), ct);
        Console.Error.WriteLine($"Analysed {facts.Count} test files in {clock.Elapsed.TotalSeconds:F0} s");
        return await WriteAsync(options, config, repo, facts, solution, testProjects, ct);
    }

    private static async Task<int> WriteAsync(Options options, SplitConfig config, string repo,
        IReadOnlyList<FileFacts> facts, Solution? solution, IReadOnlyList<Project> testProjects, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var previous = options.PreviousPlan is null ? default : Reports.ReadPlacements(options.PreviousPlan);
        var plan = new Planner(config).Build(facts, previous.Projects, previous.Reasons);
        var commit = Git(repo, "rev-parse", "HEAD");
        if (options.Plan is { } planPath)
            await File.WriteAllTextAsync(planPath, Reports.PlanJson(config, plan, facts, commit).ToJsonString(SplitConfig.Json) + "\n", ct);
        if (options.Summary is { } summaryPath)
            await File.WriteAllTextAsync(summaryPath, Reports.Summary(config, plan, facts, commit), ct);
        if (options.Facts is { } factsPath)
            await File.WriteAllTextAsync(factsPath, Reports.FactsJson(facts) + "\n", ct);

        if (options.Edges is { } edgesPath)
        {
            if (solution is null) throw new InvalidOperationException("--edges needs the solution; drop --from-facts");
            var collector = new FactCollector(repo, config);
            var areas = new AreaClassifier(config);
            var placements = plan.Files.ToDictionary(file => file.Path, file => file.Project, StringComparer.Ordinal);
            var production = solution.Projects
                .Where(project => project.FilePath is { } file && !areas.IsTestPath(collector.Relative(file))
                    && !project.Name.EndsWith(".Tests", StringComparison.Ordinal))
                .ToList();
            var edges = new List<AreaEdge>();
            if (options.EdgesScope is "production" or "all")
                edges.AddRange(await collector.CollectEdgesAsync(production, areas.Classify, ct));
            if (options.EdgesScope is "tests" or "all")
                edges.AddRange(await collector.CollectEdgesAsync(testProjects,
                    path => placements.TryGetValue(path, out var project) ? "tests:" + project : null, ct));
            await File.WriteAllTextAsync(edgesPath, Reports.EdgesCsv(edges), ct);
            Console.Error.WriteLine($"Wrote {edges.Count} area edges in {clock.Elapsed.TotalSeconds:F0} s");
        }

        foreach (var project in config.Projects)
        {
            var files = plan.Files.Where(file => file.Project == project.Name).ToList();
            Console.WriteLine($"{project.Name,-12} {files.Count,5} files {files.Sum(file => file.Lines),8:N0} lines");
        }
        foreach (var entry in plan.Unplaced) Console.Error.WriteLine($"unplaced: {entry.Path}: {entry.Reason}");
        var errors = facts.Sum(file => file.Errors);
        if (errors > 0) Console.Error.WriteLine($"warning: {errors} compiler error(s) in {facts.Count(file => file.Errors > 0)} file(s); see the summary");
        return plan.Unplaced.Count == 0 ? 0 : 1;
    }

    private static List<Project> TestProjects(Solution solution, FactCollector collector)
        => solution.Projects
            .Where(project => collector.IsUnderTestsRoot(project.FilePath))
            .OrderBy(project => project.FilePath, StringComparer.Ordinal)
            .ToList();

    private static string? Git(string repo, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private sealed record Options
    {
        public string Repo { get; init; } = ".";
        public required string Config { get; init; }
        public string? Plan { get; init; }
        public string? Summary { get; init; }
        public string? Facts { get; init; }
        public string? FromFacts { get; init; }
        public string? PreviousPlan { get; init; }
        public string? Edges { get; init; }
        public string EdgesScope { get; init; } = "production";

        public static Options Parse(IReadOnlyList<string> args)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Count)
                    throw new ArgumentException($"Expected --option value, got {name}");
                values[name[2..]] = args[++i];
            }
            var known = new[] { "repo", "config", "plan", "summary", "facts", "from-facts", "previous-plan", "edges", "edges-scope" };
            if (values.Keys.FirstOrDefault(key => !known.Contains(key)) is { } unknown)
                throw new ArgumentException($"Unknown option --{unknown}");
            if (!values.TryGetValue("config", out var config)) throw new ArgumentException("--config is required");
            var scope = values.GetValueOrDefault("edges-scope", "production");
            if (scope is not ("production" or "tests" or "all"))
                throw new ArgumentException($"--edges-scope must be production, tests, or all, not {scope}");
            return new Options
            {
                Repo = values.GetValueOrDefault("repo", "."),
                Config = config,
                Plan = values.GetValueOrDefault("plan"),
                Summary = values.GetValueOrDefault("summary"),
                Facts = values.GetValueOrDefault("facts"),
                FromFacts = values.GetValueOrDefault("from-facts"),
                PreviousPlan = values.GetValueOrDefault("previous-plan"),
                Edges = values.GetValueOrDefault("edges"),
                EdgesScope = scope,
            };
        }
    }
}
