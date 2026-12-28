using System.Reflection;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using Xunit;

namespace AgentStudio.Tests.Architecture;

/// <summary>
/// AGT-5464: a second-factor confirmation is given for one catalogued action
/// and admits only that one. The guard lists every call that spends or
/// requires a confirmation and fails for one that does not name its action.
/// A method that only passes the action on (<c>string action</c>) is a gate as
/// well, so its callers are checked in turn.
/// </summary>
[Trait("Category", "Guard")]
public sealed partial class StepUpPurposeGuardTests
{
    private const string Catalogue = "backend/Features/Security/StepUp/StepUpPurpose.cs";
    private const string BrowserCatalogue = "frontend/src/app/models/step-up.model.ts";
    private static readonly string[] Gates = ["ConsumeStepUpLocked", "RequireEnrollmentStepUpLocked", "ConsumeOwnerStepUp"];

    private sealed record Call(string File, int Line, string Text, string? Action);

    [Fact]
    public void Every_caller_names_the_action_it_admits()
    {
        var calls = Census();
        var census = string.Join("\n  ", calls.Select(call => $"{call.File}:{call.Line}  {call.Action ?? "NO ACTION"}  {call.Text}"));
        // A scanner that finds nothing would pass as well.
        Assert.True(calls.Count >= 20, $"Expected the known callers, found {calls.Count}:\n  {census}");
        Assert.True(calls.All(call => call.Action is not null),
            "Name the StepUpActions entry this call admits. The confirmation dialog must name the same one.\n  " + census);
    }

    [Fact]
    public void The_catalogue_lists_each_action_once_and_each_one_is_used()
    {
        var constants = typeof(StepUpActions).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral).ToDictionary(field => field.Name, field => (string)field.GetRawConstantValue()!);
        Assert.Equal(constants.Count, constants.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(constants.Values.Order(StringComparer.Ordinal), StepUpActions.All.Order(StringComparer.Ordinal));
        var used = Census().Select(call => call.Action).ToHashSet();
        Assert.Empty(constants.Keys.Where(name => !used.Contains(name)));
    }

    [Fact]
    public void The_browser_names_the_same_actions()
    {
        var root = CSharpSourceScanner.RepoRoot();
        var source = CSharpSourceScanner.Read(Path.Combine(root, BrowserCatalogue));
        var list = BrowserList().Match(source);
        Assert.True(list.Success, $"{BrowserCatalogue} no longer declares STEP_UP_ACTIONS.");
        Assert.Equal(StepUpActions.All.Order(StringComparer.Ordinal),
            QuotedValue().Matches(list.Groups["body"].Value).Select(match => match.Groups["value"].Value).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("ConsumeStepUpLocked(next, owner, StepUpActions.TeamGrantsRenew, \"Verify.\");", "TeamGrantsRenew")]
    [InlineData("ConsumeStepUpLocked(next, owner, \"Verify.\");", null)]
    [InlineData("ConsumeStepUpLocked(next, owner, \"team-grants.renew\", \"Verify StepUpActions.TeamGrantsRenew.\");", null)]
    [InlineData("security.ConsumeOwnerStepUp(\n    owner, StepUpActions.BenchRunStart,\n    \"Verify.\");", "BenchRunStart")]
    [InlineData("ConsumeStepUpLocked(next, owner, action, \"Verify.\");", null)]
    public void The_scanner_reads_the_action_of_a_call(string call, string? action)
        => Assert.Equal(action, Assert.Single(Calls("Sample.cs", $"void Run()\n{{\n    {call}\n}}\n")).Action);

    [Fact]
    public void A_forwarded_action_counts_only_from_a_gate()
    {
        const string source = """
            internal void ConsumeOwnerStepUp(HumanPrincipal owner, string action, string message)
            {
                ConsumeStepUpLocked(next, owner, action, message);
            }

            internal void Forward(HumanPrincipal owner, string action)
            {
                ConsumeStepUpLocked(next, owner, action, "Verify.");
            }
            """;
        Assert.Equal(["forwarded", null], Calls("Sample.cs", source).Select(call => call.Action));
    }

    private static List<Call> Census()
    {
        var root = CSharpSourceScanner.RepoRoot();
        return CSharpSourceScanner.SourceFiles(root, "backend")
            .Select(path => (File: CSharpSourceScanner.Relative(root, path), Path: path))
            .Where(source => source.File != Catalogue)
            .SelectMany(source => Calls(source.File, CSharpSourceScanner.Read(source.Path)))
            .ToList();
    }

    private static IEnumerable<Call> Calls(string file, string source)
    {
        if (!Gates.Any(gate => source.Contains(gate, StringComparison.Ordinal))) yield break;
        var code = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        var methods = CSharpSourceScanner.Methods(code).ToList();
        foreach (Match match in GateCall().Matches(code))
        {
            var end = ArgumentsEnd(code, match.Index + match.Length - 1);
            var arguments = code[(match.Index + match.Length)..end];
            // The gate's own declaration states parameter types, a call does not.
            if (arguments.Contains("HumanPrincipal ", StringComparison.Ordinal)) continue;
            var enclosing = methods.Where(method => method.Start <= match.Index && match.Index < method.End)
                .OrderByDescending(method => method.Start).FirstOrDefault()?.Name;
            var named = CataloguedAction().Match(arguments);
            var action = named.Success ? named.Groups["name"].Value
                : Forwarded().IsMatch(arguments) && Gates.Contains(enclosing) ? "forwarded" : null;
            yield return new Call(file, CSharpSourceScanner.LineAt(code, match.Index),
                Regex.Replace(source[match.Index..Math.Min(end + 1, source.Length)], @"\s+", " "), action);
        }
    }

    private static int ArgumentsEnd(string code, int open)
    {
        var depth = 0;
        for (var index = open; index < code.Length; index++)
        {
            if (code[index] == '(') depth++;
            else if (code[index] == ')' && --depth == 0) return index;
        }
        return code.Length;
    }

    [GeneratedRegex(@"\b(?:ConsumeStepUpLocked|RequireEnrollmentStepUpLocked|ConsumeOwnerStepUp)\s*\(")]
    private static partial Regex GateCall();

    [GeneratedRegex(@"\bStepUpActions\.(?<name>\w+)")]
    private static partial Regex CataloguedAction();

    [GeneratedRegex(@",\s*action\s*(?:,|$)")]
    private static partial Regex Forwarded();

    [GeneratedRegex(@"export const STEP_UP_ACTIONS = \{(?<body>.*?)\} as const;", RegexOptions.Singleline)]
    private static partial Regex BrowserList();

    [GeneratedRegex("'(?<value>[^']+)'")]
    private static partial Regex QuotedValue();
}
