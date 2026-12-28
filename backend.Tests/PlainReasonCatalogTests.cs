using System.Reflection;
using System.Text.RegularExpressions;
using AgentStudio.Integration;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Tests.Architecture;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5405: every code the backend can write as a reason has a sentence in the one catalog.</summary>
public sealed class PlainReasonCatalogTests
{
    private static readonly Regex Slug = new("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$");
    private static readonly Regex Constant = new(@"const string (\w+)\s*=\s*""([^""]*)""");
    private static readonly Regex Class = new(@"\bclass (\w+)");
    private static readonly Regex Token = new(@"""([a-z][a-z0-9]*(?:-[a-z0-9]+)+)""|\b([A-Z]\w+)\.([A-Z]\w+)\b");

    /// <summary>The classes that hold nothing but codes of a reason.</summary>
    private static readonly Type[] CodeClasses =
    [
        typeof(HumanReviewEscalationCategories), typeof(GateFailureParkCategories), typeof(AcceptedIntegrationFailureCodes),
        typeof(LaneChangeCauses), typeof(CompletionAdmissionStages),
    ];

    private static readonly Lazy<IReadOnlyList<(string File, string Text)>> Sources = new(() =>
        new[] { "backend", "orchestration-decisions", "contracts" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(CSharpSourceScanner.RepoRoot(), folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin")
                && Path.GetFileName(file) != "PlainReasonCatalog.cs")
            .Select(file => (Path.GetFileName(file), File.ReadAllText(file))).ToArray());

    [Fact]
    public void Every_code_of_the_code_classes_has_a_sentence()
    {
        var codes = CodeClasses.SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(field => field.IsLiteral && field.Name is not (nameof(LaneChangeCauses.DetailKey) or nameof(LaneChangeCauses.DetailQualifierKey)))
            .Select(field => field.GetRawConstantValue()).OfType<string>().Where(code => Slug.IsMatch(code)).ToArray();
        Assert.True(codes.Length > 90, $"Only {codes.Length} codes were read.");
        AssertCovered(codes.Select(code => (code, "code class")));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_code_of_a_move_to_a_parked_lane_has_a_sentence()
    {
        var constants = new Dictionary<(string Class, string Name), string>();
        foreach (var (_, text) in Sources.Value)
        {
            var classes = Class.Matches(text);
            foreach (Match constant in Constant.Matches(text))
                if (classes.LastOrDefault(owner => owner.Index < constant.Index) is { } owner)
                    constants[(owner.Groups[1].Value, constant.Groups[1].Value)] = constant.Groups[2].Value;
        }
        var found = new List<(string Code, string Source)>();
        foreach (var (file, text) in Sources.Value)
        foreach (Match argument in Regex.Matches(text, @"\b(?:transitionDetail|parkDetail):\s*|\bEscalateAsync\("))
        {
            var call = Call(text, argument);
            var lanes = Regex.Matches(call, @"\bTaskStates\.(\w+)").Select(lane => lane.Groups[1].Value).ToArray();
            // A call that names only other lanes parks no card.
            if (lanes.Length > 0 && !lanes.Any(lane => lane is nameof(TaskStates.Escalated) or nameof(TaskStates.HumanReview))) continue;
            var value = argument.Value.StartsWith("EscalateAsync", StringComparison.Ordinal) ? call : Argument(text, argument.Index + argument.Length);
            foreach (Match token in Token.Matches(value))
            {
                var code = token.Groups[1].Success ? token.Groups[1].Value
                    : constants.GetValueOrDefault((token.Groups[2].Value, token.Groups[3].Value));
                if (code is not null && Slug.IsMatch(code) && token.Groups[2].Value is not (nameof(TaskStates) or nameof(TimelineActors)))
                    found.Add((code, file));
            }
        }
        Assert.True(found.DistinctBy(row => row.Code).Count() > 25, $"Only {found.Count} codes were read.");
        AssertCovered(found);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_stop_code_of_the_decision_page_has_a_sentence()
    {
        var text = Sources.Value.Single(source => source.File == "DecisionDeskReadModel.cs").Text;
        var start = text.IndexOf("DeskStop? Stop(", StringComparison.Ordinal);
        var codes = Regex.Matches(text[start..text.IndexOf("ReadFollowUps(HttpContext", start, StringComparison.Ordinal)], @"""([a-z]+(?:-[a-z]+)+)""")
            .Select(match => (match.Groups[1].Value, "DecisionDeskReadModel.cs")).ToArray();
        Assert.True(codes.Length >= 4);
        AssertCovered(codes);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_fixed_message_still_exists_in_the_sources()
    {
        foreach (var message in PlainReasonCatalog.Messages)
        {
            var words = message.FirstWords.Split('*').MaxBy(part => part.Length)!.Trim(' ', '\'', ':');
            Assert.True(Sources.Value.Any(source => source.Text.Contains(words, StringComparison.Ordinal)), $"No source writes '{words}'.");
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_rejection_of_the_commit_attribution_guard_has_a_sentence()
    {
        var text = Sources.Value.Single(source => source.File == "RemoteCommitAttributionGuard.cs").Text;
        var rejections = Regex.Matches(text, @"Rejected\(\s*\$""((?:[^""\\]|\\.)*?)""").Select(match =>
            Regex.Replace(match.Groups[1].Value, @"\{[^}]*\}", "AIP-22")).ToArray();
        Assert.True(rejections.Length >= 4, string.Join('\n', rejections));
        Assert.All(rejections, rejection => Assert.Contains(PlainReasonCatalog.Messages, message => message.Matches(rejection)));
        Assert.Equal(rejections.Length, rejections.Select(PlainReason.Of).Distinct().Count());
    }

    [Fact]
    public void Sentences_are_short_and_free_of_codes()
    {
        var sentences = PlainReasonCatalog.Codes.Values.Concat(PlainReasonCatalog.AgentCodes.Values)
            .Concat(PlainReasonCatalog.Messages.Select(message => message.Sentence)).Append(PlainReasonCatalog.WaitsForOtherCard).ToArray();
        Assert.All(sentences, sentence =>
        {
            Assert.InRange(sentence.Length, 10, PlainReason.Limit);
            Assert.EndsWith(".", sentence);
            // A sentence in the reader's words passes its own cleaning unchanged.
            Assert.Equal(sentence, PlainReason.Of(sentence));
            Assert.DoesNotMatch(@"[a-z]_[a-z]|[a-z]-[a-z]+-[a-z]", sentence);
        });
        foreach (var readiness in AcceptanceReadinessClasses.All)
        {
            if (readiness == AcceptanceReadinessClasses.Ready) Assert.Null(PlainReasonCatalog.Missing(readiness));
            else Assert.InRange(PlainReasonCatalog.Missing(readiness)!.Length, 10, PlainReasonCatalog.MissingLimit);
        }
    }

    private static void AssertCovered(IEnumerable<(string Code, string Source)> codes)
    {
        var missing = codes.Where(row => !PlainReasonCatalog.Codes.ContainsKey(row.Code)).Distinct().ToArray();
        Assert.True(missing.Length == 0, "Codes without a sentence: " + string.Join(", ", missing.Select(row => $"{row.Code} ({row.Source})")));
    }

    /// <summary>The whole call around a named argument, or the argument list after an opening bracket.</summary>
    private static string Call(string text, Match argument)
    {
        var start = argument.Index;
        if (argument.Value.EndsWith('(')) start += argument.Length;
        else
            for (var depth = 0; start > 0; start--)
            {
                if (text[start - 1] == ')') depth++;
                else if (text[start - 1] == '(' && depth-- == 0) break;
            }
        return text[start..End(text, start, stopAtComma: false)];
    }

    private static string Argument(string text, int start) => text[start..End(text, start, stopAtComma: true)];

    private static int End(string text, int start, bool stopAtComma)
    {
        var depth = 0;
        for (var end = start; end < text.Length; end++)
        {
            if (text[end] is '(' or '[' or '{') depth++;
            else if (text[end] is ')' or ']' or '}' && depth-- == 0 || stopAtComma && depth == 0 && text[end] == ',') return end;
        }
        return text.Length;
    }
}
