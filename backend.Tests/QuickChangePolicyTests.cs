using System.Text.RegularExpressions;
using AgentStudio.Tests.Architecture;
using AgentStudio.Deploy;
using AgentStudio.Git;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5565: which changed files may go live as a quick change.</summary>
public sealed class QuickChangePolicyTests
{
    [Fact]
    public void Five_interface_files_are_allowed_and_six_are_refused()
    {
        string[] five = ["frontend/src/app/board/card.html", "src/app/card.scss", "src/assets/logo.svg",
            "public/notes.md", "frontend/src/app/board/card.ts"];
        Assert.True(Evaluate(five).Allowed);

        var six = Evaluate([.. five, "public/hero.webp"]);
        Assert.False(six.Allowed);
        Assert.Contains("6 files", Assert.Single(six.Reasons));
    }

    [Theory]
    [InlineData("frontend/src/a.html")]
    [InlineData("frontend/src/a.scss")]
    [InlineData("frontend/src/a.css")]
    [InlineData("frontend/src/a.ts")]
    [InlineData("src/app/a.svg")]
    [InlineData("src/assets/a.png")]
    [InlineData("public/a.webp")]
    [InlineData("public/a.md")]
    public void Each_interface_ending_is_allowed(string path) => Assert.True(Evaluate([path]).Allowed);

    [Fact]
    public void An_unknown_and_an_empty_list_are_refused()
    {
        Assert.False(QuickChangePolicy.Evaluate(null).Allowed);
        Assert.Contains("no file", Assert.Single(QuickChangePolicy.Evaluate([]).Reasons));
    }

    [Fact]
    public void A_deleted_a_renamed_and_an_unknown_kind_of_change_are_refused()
    {
        Assert.Contains("deleted", Reason(new("D", "src/app/a.ts")));
        Assert.Contains("renamed", Reason(new("R", "src/app/b.ts", "src/app/a.ts")));
        Assert.Contains("does not know", Reason(new("T", "src/app/a.ts")));
    }

    [Theory]
    [InlineData("package.json", "package or lock file")]
    [InlineData("frontend/package-lock.json", "package or lock file")]
    [InlineData("frontend/src/yarn.lock", "package or lock file")]
    [InlineData("backend/Features/Board/Board.cs", "outside the interface folders")]
    [InlineData("backend/src/app/a.ts", "outside the interface folders")]
    [InlineData("docs/readme.md", "outside the interface folders")]
    [InlineData("src/app/data.json", "not a kind of file")]
    [InlineData("src/app/run.js", "not a kind of file")]
    [InlineData(".github/a.md", "starts with a dot")]
    [InlineData("src/app/.hidden/a.ts", "starts with a dot")]
    [InlineData("src/app/../server/a.ts", "starts with a dot")]
    public void Other_files_are_refused_with_their_reason(string path, string reason)
        => Assert.Contains(reason, Reason(new("M", path)));

    [Theory]
    [InlineData("auth", "src/app/OAuth/a.ts")]
    [InlineData("login", "src/app/login-form.html")]
    [InlineData("sign-in", "src/app/Sign-In/a.ts")]
    [InlineData("signin", "src/app/signin/a.ts")]
    [InlineData("security", "src/app/security/a.ts")]
    [InlineData("permission", "src/app/permissions.ts")]
    [InlineData("iam", "src/app/iam/a.ts")]
    [InlineData("role", "src/app/user-roles.ts")]
    [InlineData("delete", "src/app/delete-dialog.html")]
    [InlineData("deletion", "src/app/deletion/a.ts")]
    [InlineData("retention", "src/app/retention.ts")]
    [InlineData("migration", "src/app/Migrations/a.ts")]
    public void Each_excluded_word_is_refused(string word, string path)
    {
        Assert.Contains(word, QuickChangePolicy.ExcludedWords);
        Assert.Contains($"\"{word}\"", Reason(new("M", path)));
    }

    [Fact]
    public void Server_changes_need_the_scope_and_the_patch_and_count_with_every_other_file()
    {
        GitPathChange server = new("M", "backend/Features/Tasks/Title.cs");
        Assert.False(QuickChangePolicy.Evaluate([server]).Allowed);
        Assert.False(QuickChangePolicy.Evaluate([server], QuickScopes.InterfaceAndServer).Allowed);
        Assert.True(Server([server]).Allowed);
        Assert.True(Server([new("A", "backend/Features/Title.cs")]).Allowed);
        Assert.False(Server([server], "+const string path = \"/changed\";").Allowed);
        Assert.False(Server([new("M", "backend/Features/ProjectGraph/ProjectGraphModels.cs")]).Allowed);
        Assert.False(Server([server, .. Enumerable.Range(1, 5).Select(i => new GitPathChange("A", $"src/app/{i}.spec.ts"))]).Allowed);
        Assert.False(Server([server], "-app.MapPost(\"/one\", Run);\n+app.MapGet(\"/two\", Run);").Allowed);
        foreach (var name in QuickChangePolicy.ExcludedWords)
            Assert.False(Server([new("M", $"backend/Features/Tasks/{name}File.cs")]).Allowed);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void The_inventory_contains_the_stores_and_the_files_that_define_their_JSON_records()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var features = Path.Combine(root, "backend", "Features");
        var files = Directory.EnumerateFiles(features, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(file => file.Split('/')[2] is not ("Deploy" or "Security" or "Git"))
            .ToDictionary(file => file, file => File.ReadAllText(Path.Combine(root, file)));
        var stores = files.Where(pair =>
            {
                if (Path.GetFileName(pair.Key).Contains("Store", StringComparison.Ordinal)) return true;
                var text = pair.Value;
                return Regex.IsMatch(text, @"JsonSerializer\.(Serialize|Deserialize)|WriteAllText|WriteJson\(|JsonFile\.")
                    && Regex.IsMatch(text, @"\brecord\s+(?:class\s+|struct\s+)?\w+")
                    && Regex.IsMatch(text, @"File\.|\.json""|\.jsonl""|DurableFile\.|AtomicFile\.");
            }).ToArray();
        // A store may serialize a contract declared in another file.
        var types = stores.SelectMany(store => Regex.Matches(store.Value,
                @"JsonSerializer\.Deserialize(?:Async)?<([^\n(;]+)>\s*\("))
            .SelectMany(match => Regex.Matches(match.Groups[1].Value, @"\b[A-Z]\w{4,}\b"))
            .Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        var definitions = files.Where(pair => Regex.Matches(pair.Value,
                @"^\s*public\s+(?:(?:sealed|partial|readonly)\s+)*(?:class|record(?:\s+(?:class|struct))?)\s+(\w+)",
                RegexOptions.Multiline).Any(match => types.Contains(match.Groups[1].Value)));
        var protectedFiles = stores.Concat(definitions).Select(pair => pair.Key).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(protectedFiles, QuickChangePolicy.StoredFiles.Order(StringComparer.Ordinal).ToArray());
        Assert.All(protectedFiles, path => Assert.False(Server([new("M", path)]).Allowed));
    }

    [Theory]
    [InlineData("backend/Features/Security/A.cs")]
    [InlineData("backend/Features/Deploy/A.cs")]
    [InlineData("backend/Features/Git/A.cs")]
    [InlineData("backend/Features/Tasks/A.csproj")]
    [InlineData("backend/Features/Tasks/packages.lock.json")]
    [InlineData("backend/Features/Tasks/.hidden/A.cs")]
    public void Server_boundaries(string path) => Assert.False(Server([new("M", path)]).Allowed);

    [Fact]
    public void A_fragment_with_no_readable_mapping_context_cannot_go_quickly()
        => Assert.False(Server([new("M", "backend/Features/Tasks/Title.cs")], "+    handler);").Allowed);

    [Theory]
    [InlineData("var methods = new[] { \"GET\" };\napp.MapMethods(pattern, methods, Run);", "GET", "POST")]
    [InlineData("app.MapPost(pattern, Run);\nint Run(int id) => id;", "int id", "long id")]
    [InlineData("app.MapPost(\n    pattern, Run);\nreturn 1;", "return 1", "return 2")]
    [InlineData("class Board { [Microsoft.AspNetCore.Mvc.HttpGetAttribute] int Run() => 1; }", "1", "2")]
    public void The_whole_file_that_maps_routes_is_refused(string source, string original, string replacement)
    {
        const string file = "backend/Features/Tasks/Map.cs";
        var result = QuickChangePolicy.Evaluate([new("M", file)], QuickScopes.InterfaceAndServer,
            _ => new($"-{original}\n+{replacement}", source, source.Replace(original, replacement)));
        var reason = Assert.Single(result.Reasons);
        Assert.Contains(file, reason);
        Assert.Contains("maps routes", reason);
    }

    [Theory]
    [InlineData("app.Map(pattern, Run);")]
    [InlineData("app.MapGet(pattern, Run);")]
    [InlineData("app.MapPost(pattern, Run);")]
    [InlineData("app.MapPut(pattern, Run);")]
    [InlineData("app.MapPatch(pattern, Run);")]
    [InlineData("app.MapDelete(pattern, Run);")]
    [InlineData("app.MapMethods(pattern, methods, Run);")]
    [InlineData("app.MapGroup(pattern);")]
    [InlineData("app.MapFallback(Run);")]
    [InlineData("app.MapHub<Chat>(pattern);")]
    [InlineData("[Route(pattern)] class Board { }")]
    public void A_mapping_on_either_side_excludes_the_file(string mapping)
    {
        foreach (var (before, after) in new[] { (mapping, ""), ("", mapping) })
        {
            var result = QuickChangePolicy.Evaluate([new("M", "backend/Features/Tasks/Board.cs")],
                QuickScopes.InterfaceAndServer, _ => new("+// edit", before, after));
            Assert.Contains("maps routes", Assert.Single(result.Reasons));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("app.MapGet(pattern, );")]
    [InlineData("#if OTHER\napp.MapGet(pattern, Run);\n#endif")]
    public void Missing_or_ambiguous_route_sources_cannot_clear_a_method(string? routes)
    {
        const string file = "backend/Features/Tasks/Board.cs";
        var result = QuickChangePolicy.Evaluate([new("M", file)], QuickScopes.InterfaceAndServer,
            _ => new("+int Run() => 2;", "", "class Board { int Run() => 2; }"),
            () => routes is null ? null : [routes]);
        Assert.Contains("could not check", Assert.Single(result.Reasons));
    }

    [Fact]
    public void An_ordinary_method_in_a_file_without_routes_can_go_quickly()
    {
        var result = QuickChangePolicy.Evaluate([new("M", "backend/Features/Tasks/Board.cs")],
            QuickScopes.InterfaceAndServer, _ => new("-return 1;\n+return 2;",
                "class Board { int Count() => 1; }", "class Board { int Count() => 2; }"),
            () => ["app.MapGet(pattern, Board.Show);"]);
        Assert.True(result.Allowed);
    }

    private static QuickChangeVerdict Server(GitPathChange[] changes, string lines = "+return 1;")
        => QuickChangePolicy.Evaluate(changes, QuickScopes.InterfaceAndServer, _ => new(lines, "", lines[1..]));

    private static QuickChangeVerdict Evaluate(IEnumerable<string> paths)
        => QuickChangePolicy.Evaluate(paths.Select(path => new GitPathChange("M", path)).ToArray());

    private static string Reason(GitPathChange change) => Assert.Single(QuickChangePolicy.Evaluate([change]).Reasons);
}
