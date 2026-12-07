namespace AgentStudio.DependencyMap;

/// <summary>References from one source file into one area.</summary>
/// <param name="References">Every resolved name that points into the area.</param>
/// <param name="Types">Distinct types of the area that the file names.</param>
internal sealed record AreaUse(int References, int Types);

/// <summary>What the Roslyn pass learned about one test source file.</summary>
internal sealed record FileFacts
{
    /// <summary>Repository-relative path with forward slashes.</summary>
    public required string Path { get; init; }

    public int Lines { get; init; }

    /// <summary>Metadata names of the types declared in the file.</summary>
    public IReadOnlyList<string> DeclaredTypes { get; init; } = [];

    /// <summary>Metadata names of the partial types the file declares a part of.</summary>
    public IReadOnlyList<string> PartialTypes { get; init; } = [];

    /// <summary>Simple names of the classes that declare test methods here.</summary>
    public IReadOnlyList<string> TestClasses { get; init; } = [];

    public int Tests { get; init; }

    /// <summary>Test methods that carry <c>[Trait("Category", "Guard")]</c> directly or through their class.</summary>
    public int GuardTests { get; init; }

    /// <summary>The file sits in an <c>Architecture</c> folder or namespace.</summary>
    public bool Architecture { get; init; }

    public IReadOnlyList<string> CollectionDefinitions { get; init; } = [];

    public IReadOnlyList<string> CollectionMembers { get; init; } = [];

    /// <summary>Production area to the references the file makes into it.</summary>
    public IReadOnlyDictionary<string, AreaUse> Areas { get; init; } = new Dictionary<string, AreaUse>();

    /// <summary>Other test files whose types this file uses, with the number of references.</summary>
    public IReadOnlyDictionary<string, int> TestDependencies { get; init; } = new Dictionary<string, int>();

    /// <summary>Production types named like a test class of the file (<c>FooTests</c> tests <c>Foo</c>), with their area.</summary>
    public IReadOnlyDictionary<string, string> Subjects { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<string> ExternAliases { get; init; } = [];

    /// <summary><c>global using</c> directives; they apply to the whole project that compiles the file.</summary>
    public int GlobalUsings { get; init; }

    /// <summary>Compiler errors in the file; its references may be incomplete.</summary>
    public int Errors { get; init; }

    /// <summary>The file belongs to no loaded project and was analysed as an orphan.</summary>
    public bool Orphan { get; init; }
}

/// <summary>An area-to-area edge: <paramref name="Source"/> names <paramref name="Target"/>.</summary>
internal sealed record AreaEdge(string Source, string Target, int References, int Types, int Files);

/// <summary>The target project the planner chose for one file.</summary>
internal sealed record Placement
{
    public required string Path { get; init; }
    public required string Project { get; init; }
    public required string TargetPath { get; init; }
    public required string Reason { get; init; }
    public string? MainArea { get; init; }

    /// <summary>Share of the main area in the file's feature-area references, 0 to 1.</summary>
    public double Score { get; init; }

    public int Lines { get; init; }

    /// <summary>The project of the previous plan, when it differs or the file is new.</summary>
    public string? PreviousProject { get; init; }

    public bool New { get; init; }
}

/// <summary>An xUnit collection and the project that keeps it together.</summary>
internal sealed record CollectionPlacement(string Name, IReadOnlyList<string> Definitions,
    IReadOnlyList<string> Members, string Project);

/// <summary>A file the planner could not place; the move must not run.</summary>
internal sealed record Unplaced(string Path, string Reason);

internal sealed record Plan(
    IReadOnlyList<Placement> Files,
    IReadOnlyList<CollectionPlacement> Collections,
    IReadOnlyList<Unplaced> Unplaced,
    IReadOnlyList<string> Shared);
