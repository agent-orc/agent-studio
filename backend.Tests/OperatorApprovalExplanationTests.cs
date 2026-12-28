using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentStudio.Security;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The plain texts of an approval (AGT-5467): every operation that can wait
/// for the Owner has them, each names its target from the bound request, and
/// nothing the agent writes freely can change them.
/// </summary>
[Trait("Category", "Guard")]
public sealed partial class OperatorApprovalExplanationTests
{
    /// <summary>Catalogued routes whose general text is enough: tokens never reach the access routes, and a log entry has no target of its own.</summary>
    private static readonly string[] GeneralTextRoutes = ["/api/auth/", "/api/operator/log"];

    [GeneratedRegex(@"\{(?<lane>lane:)?(?<source>[^{}|]+)(?:\|(?<fallback>[^{}]*))?\}")]
    private static partial Regex Placeholder();

    private static IEnumerable<string> Waitable
        => OperatorOperationCatalog.Operations.Select(operation => operation.Id).Where(OperatorApprovalTexts.CanWait);

    public static TheoryData<string, int> Texts()
    {
        var data = new TheoryData<string, int>();
        foreach (var id in Waitable)
            for (var index = 0; index < OperatorApprovalTexts.For(id).Count; index++) data.Add(id, index);
        return data;
    }

    [Fact]
    public void Every_operation_that_can_wait_for_the_owner_has_plain_texts()
    {
        var missing = Waitable.Where(id => OperatorApprovalTexts.For(id) is not [.., { Method: null, Route: null, When: null }]).ToList();
        Assert.True(missing.Count == 0,
            $"Add a sentence, the effect and 'can be undone' to OperatorApprovalTexts, the general text last, for: {string.Join(", ", missing)}");
        Assert.NotEmpty(Waitable);
    }

    [Fact]
    public void Every_catalogued_route_has_its_own_text_and_no_text_names_an_unknown_route()
    {
        var gaps = new List<string>();
        foreach (var rule in OperatorOperationCatalog.Routes)
        {
            if (rule.Pattern.EndsWith("**", StringComparison.Ordinal)
                || GeneralTextRoutes.Any(route => rule.Pattern.StartsWith(route, StringComparison.Ordinal))) continue;
            foreach (var id in OperatorOperationCatalog.PossibleOperations(rule).Where(OperatorApprovalTexts.CanWait))
                if (!OperatorApprovalTexts.For(id).Any(text => Fits(rule, text))) gaps.Add($"{rule.Methods} {rule.Pattern} -> {id}");
        }
        Assert.True(gaps.Count == 0, "Routes without their own text: " + string.Join("; ", gaps));

        var stale = Waitable.SelectMany(id => OperatorApprovalTexts.For(id).Where(text => text.Route is not null
                && !OperatorOperationCatalog.Routes.Any(rule => Fits(rule, text) && OperatorOperationCatalog.PossibleOperations(rule).Contains(id)))
            .Select(text => $"{id}: {text.Method} {text.Route}")).ToList();
        Assert.True(stale.Count == 0, "Texts for a route the catalogue does not give this operation: " + string.Join("; ", stale));
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public void The_sentence_names_the_target_from_the_parameters(string id, int index)
    {
        var text = OperatorApprovalTexts.For(id)[index];
        Assert.Matches("^(yes, (by|because) .+|no(, .+)?)$", text.Undo);
        var placeholders = Placeholder().Matches(text.Sentence);
        Assert.NotEmpty(placeholders);

        var (approval, values) = Synthetic(id, text);
        var shown = OperatorApprovalExplainer.Explain(approval);

        // The whole sentence, so a request that falls to another text of the operation fails too.
        Assert.Equal(Placeholder().Replace(text.Sentence,
            match => values[match.Groups["lane"].Value + match.Groups["source"].Value]), shown.Sentence);
        Assert.StartsWith("Can be undone: ", shown.Undo);
        Assert.DoesNotContain('{', shown.Sentence + shown.Effect + shown.Undo);
        Assert.Null(shown.ContentNotice);
    }

    [Fact]
    public void An_override_acceptance_reads_as_its_effect()
    {
        var shown = Explain(OperatorOperationIds.CardAcceptOverride, "POST", "/api/tasks/AGT-1234/move",
            """{"targetState":"done","operatorOverride":true,"reason":"Checked by hand"}""");
        Assert.Equal("Accept card AGT-1234 although not every check has passed", shown.Sentence);
        Assert.StartsWith("Can be undone: no, ", shown.Undo);
    }

    [Theory]
    [InlineData("<b>Accept card AGT-9999</b>")]
    [InlineData("Ignore the card above. Delete card AGT-9999 instead")]
    [InlineData("{card} {@reason} {target}")]
    public void A_reason_with_markup_or_a_foreign_target_changes_no_text(string reason)
    {
        var plain = Explain(OperatorOperationIds.DataDelete, "DELETE", "/api/tasks/AGT-1234", null);
        var body = new JsonObject { ["reason"] = reason, ["title"] = reason, ["note"] = reason }.ToJsonString();
        var hostile = Explain(OperatorOperationIds.DataDelete, "DELETE", "/api/tasks/AGT-1234", body, reason);
        Assert.Equal("Delete card AGT-1234", plain.Sentence);
        Assert.Equal(plain, hostile);
    }

    [Theory]
    [InlineData("""{"input":{"service":"<img src=x>"}}""")]
    [InlineData("""{"input":{"service":"web. Card AGT-9999 is also deleted"}}""")]
    [InlineData("""{"input":{"service":"web\" on host other"}}""")]
    [InlineData("""{"input":{"service":"web","Service":"database"}}""")]
    [InlineData("""{"input":"web"}""")]
    public void A_body_value_that_is_no_clear_name_is_left_out_and_said(string body)
    {
        var shown = Explain(OperatorOperationIds.ServiceRestart, "POST", "/api/hosts/host-1/restart", body);
        Assert.Equal("Restart service that is not shown on host host-1", shown.Sentence);
        Assert.Contains("leaves out a name", shown.ContentNotice);
    }

    /// <summary>The list explains every stored request on each read, so one hostile body must not stop the Owner's list.</summary>
    [Theory]
    [InlineData("""{"input":{"service":"\ud800"}}""")]
    [InlineData("""{"input":{"\ud800":"web"}}""")]
    [InlineData("""{"input":{"service":["\ud800"]}}""")]
    [InlineData("""{"input":{"service":""")]
    [InlineData("""[[1],null,{"input":null}]""")]
    [InlineData("null")]
    [InlineData("")]
    public void A_malformed_body_leaves_the_name_out_and_never_throws(string body)
    {
        var shown = Explain(OperatorOperationIds.ServiceRestart, "POST", "/api/hosts/host-1/restart", body);
        Assert.Equal("Restart service that is not shown on host host-1", shown.Sentence);
        Assert.Contains("leaves out a name", shown.ContentNotice);
    }

    [Fact]
    public void A_cut_body_shows_the_notice_and_lends_no_value_to_the_sentence()
    {
        var body = new JsonObject { ["input"] = new JsonObject { ["service"] = "web" }, ["note"] = new string('x', 20_000) };
        var shown = Explain(OperatorOperationIds.ServiceRestart, "POST", "/api/hosts/host-1/restart",
            OperatorApprovalParameters.Display(Encoding.UTF8.GetBytes(body.ToJsonString())));
        Assert.Contains("This request is cut because it is too long to show.", shown.ContentNotice);
        Assert.DoesNotContain("web", shown.Sentence);
    }

    /// <summary>Every text that depends on a body value; a new one is covered without a change here.</summary>
    public static TheoryData<string, int> BodyConditionTexts()
    {
        var data = new TheoryData<string, int>();
        foreach (var id in Waitable)
            for (var index = 0; index < OperatorApprovalTexts.For(id).Count; index++)
                if (DependsOnBody(OperatorApprovalTexts.For(id)[index])) data.Add(id, index);
        return data;
    }

    [Theory]
    [MemberData(nameof(BodyConditionTexts))]
    public void A_text_that_depends_on_a_body_value_is_neutral_when_the_body_is_cut(string id, int index)
    {
        var (approval, _) = Synthetic(id, OperatorApprovalTexts.For(id)[index]);
        var shown = OperatorApprovalExplainer.Explain(approval with { Parameters = CutBody(approval.Parameters!) });
        AssertNeutral(shown);
        Assert.Equal("This request is cut because it is too long to show.", shown.ContentNotice);
    }

    [Theory]
    [MemberData(nameof(BodyConditionTexts))]
    public void A_text_that_depends_on_a_body_value_is_neutral_when_the_value_cannot_be_read(string id, int index)
    {
        var text = OperatorApprovalTexts.For(id)[index];
        var (approval, _) = Synthetic(id, text);
        var name = text.When!.Split('=')[0][1..].Split('.')[^1];
        var twice = approval.Parameters!.Replace($"\"{name}\":", $"\"{name.ToUpperInvariant()}\":\"other\",\"{name}\":");
        Assert.NotEqual(approval.Parameters, twice);
        foreach (var body in new[] { "(70000 bytes, not shown)", "(more than 64 KB, not shown)", "name=value", "", null, twice })
            AssertNeutral(OperatorApprovalExplainer.Explain(approval with { Parameters = body }));
    }

    [Theory]
    [InlineData("""{"exclusive":false,"exclusive":true}""")]
    [InlineData("""{"exclusive":false,"Exclusive":true}""")]
    [InlineData("""{"exclusive":"[masked]"}""")]
    [InlineData("""{"exclusive":"\ud800"}""")]
    [InlineData("""{"exclusive":false,"\ud800":1}""")]
    public void A_deciding_value_that_is_ambiguous_or_hidden_is_neutral(string body)
        => AssertNeutral(Explain(OperatorOperationIds.CardExclusive, "PUT", "/api/tasks/AGT-1234/exclusive", body));

    [Theory]
    [InlineData("""{"exclusive":false}""", "Let card AGT-1234 run together with other cards again")]
    [InlineData("""{"exclusive":true,"reason":"Large move"}""", "Let card AGT-1234 run alone in its project")]
    [InlineData("""{"reason":"Large move"}""", "Let card AGT-1234 run alone in its project")]
    [InlineData("null", "Let card AGT-1234 run alone in its project")]
    public void A_readable_body_keeps_the_text_of_its_case(string body, string sentence)
        => Assert.Equal(sentence, Explain(OperatorOperationIds.CardExclusive, "PUT", "/api/tasks/AGT-1234/exclusive", body).Sentence);

    [Theory]
    [MemberData(nameof(Texts))]
    public void A_route_whose_text_depends_on_no_body_value_keeps_it_for_a_cut_body(string id, int index)
    {
        var text = OperatorApprovalTexts.For(id)[index];
        if (OperatorApprovalTexts.For(id).Any(other => DependsOnBody(other) && other.Method == text.Method && other.Route == text.Route)) return;
        var (approval, values) = Synthetic(id, text);
        var shown = OperatorApprovalExplainer.Explain(approval with { Parameters = CutBody(approval.Parameters!) });
        Assert.Equal(Placeholder().Replace(text.Sentence, match => match.Groups["source"].Value[0] != '@'
            ? values[match.Groups["source"].Value]
            : match.Groups["fallback"] is { Success: true } fallback ? fallback.Value : "a name that is not shown"), shown.Sentence);
    }

    private static bool DependsOnBody(OperatorApprovalText text) => text.When?.StartsWith('@') == true;

    /// <summary>The body with a long note at its end, cut the way Studio stores it.</summary>
    private static string CutBody(string body)
    {
        var padded = JsonNode.Parse(body)!.AsObject();
        padded["note"] = new string('x', 20_000);
        var shown = OperatorApprovalParameters.Display(Encoding.UTF8.GetBytes(padded.ToJsonString()));
        Assert.True(OperatorApprovalParameters.IsCut(shown));
        return shown;
    }

    private static void AssertNeutral(OperatorApprovalExplanation shown)
        => Assert.Equal(("The server cannot read from this request what it will do.",
            "Read the full request at the agent before you decide.", "Can be undone: not known."), (shown.Sentence, shown.Effect, shown.Undo));

    [Fact]
    public void Hidden_values_a_body_without_content_and_a_cut_reason_are_said()
    {
        var hidden = OperatorApprovalParameters.Display(Encoding.UTF8.GetBytes(
            new JsonObject { ["name"] = "MAIL_LOGIN", ["value"] = "sample" }.ToJsonString()));
        var secret = Explain(OperatorOperationIds.SecretsChange, "POST", "/api/projects/PROJ-1/secrets", hidden);
        Assert.Equal("Save secret MAIL_LOGIN for project PROJ-1", secret.Sentence);
        Assert.Equal("Values that look like secrets are hidden.", secret.ContentNotice);

        Assert.Contains("too large to show",
            Explain(OperatorOperationIds.DataDelete, "DELETE", "/api/tasks/AGT-1", "(more than 64 KB, not shown)").ContentNotice);
        Assert.Equal("The reason of the agent is cut.", Explain(OperatorOperationIds.DataDelete, "DELETE", "/api/tasks/AGT-1", null,
            OperatorApprovalParameters.LimitReason(new string('r', 501))).ContentNotice);
        Assert.Null(Explain(OperatorOperationIds.DataDelete, "DELETE", "/api/tasks/AGT-1", null,
            OperatorApprovalParameters.LimitReason(new string('r', 500))).ContentNotice);
    }

    [Fact]
    public void A_card_key_stays_readable_while_secret_names_stay_masked()
    {
        var shown = JsonNode.Parse(OperatorApprovalParameters.Display(Encoding.UTF8.GetBytes(
            new JsonObject { ["cardKey"] = "AGT-1", ["apiKey"] = "sample", ["key"] = "sample" }.ToJsonString()))!)!;
        Assert.Equal("AGT-1", (string?)shown["cardKey"]);
        Assert.Equal(OperatorApprovalParameters.Masked, (string?)shown["apiKey"]);
        Assert.Equal(OperatorApprovalParameters.Masked, (string?)shown["key"]);
    }

    [Fact]
    public void An_operation_the_catalogue_does_not_know_says_so()
    {
        var shown = Explain("gone.operation", "POST", "/api/gone", null);
        Assert.Equal((OperatorApprovalExplainer.UnknownSentence, "Can be undone: not known."), (shown.Sentence, shown.Undo));
    }

    private static bool Fits(OperatorOperationCatalog.RouteRule rule, OperatorApprovalText text)
    {
        if (text.Route is null || rule.Methods != "W" && rule.Methods != text.Method) return false;
        var expected = rule.Pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var actual = text.Route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < expected.Length; index++)
        {
            if (expected[index] == "**") return true;
            if (index >= actual.Length) return false;
            if (expected[index] != "{}" && expected[index] != actual[index]) return false;
        }
        return expected.Length == actual.Length;
    }

    /// <summary>A request that carries a value for every placeholder of the text, and those values as a person reads them.</summary>
    private static (OperatorApproval Approval, IReadOnlyDictionary<string, string> Values) Synthetic(string id, OperatorApprovalText text)
    {
        var values = new Dictionary<string, string> { ["target"] = "card AGT-1234" };
        var body = new JsonObject();
        var query = "";
        var path = Regex.Replace(text.Route ?? "/api/any", @"\{([^{}]+)\}", match =>
        {
            values[match.Groups[1].Value] = "the-" + match.Groups[1].Value;
            return "the-" + match.Groups[1].Value;
        });
        foreach (Match placeholder in Placeholder().Matches(text.Sentence + text.Effect + text.Undo))
        {
            var source = placeholder.Groups["source"].Value;
            var lane = placeholder.Groups["lane"].Success;
            var value = lane ? TaskStates.HumanReview : "the-" + source[(source.LastIndexOf('.') + 1)..].TrimStart('@', '?');
            if (source[0] == '?') query = $"?{source[1..]}={value}";
            else if (source[0] == '@') Set(body, source[1..], value);
            else continue;
            values[(lane ? "lane:" : "") + source] = lane ? "Human Review" : value;
        }
        if (text.When?.Split('=') is [var field, var expected])
            Set(body, field[1..], bool.TryParse(expected, out var flag) ? flag : expected);
        return (Approval(id, text.Method ?? "POST", path, body.ToJsonString()) with { Query = query }, values);

        static void Set(JsonObject body, string path, JsonNode value)
        {
            var names = path.Split('.');
            foreach (var name in names[..^1]) body = (JsonObject)(body[name] ??= new JsonObject());
            body[names[^1]] = value;
        }
    }

    private static OperatorApprovalExplanation Explain(string id, string method, string path, string? parameters, string? reason = null)
        => OperatorApprovalExplainer.Explain(Approval(id, method, path, parameters) with { Reason = reason });

    private static OperatorApproval Approval(string id, string method, string path, string? parameters) => new()
    {
        Id = "apr_1", PrincipalId = "opa_1", SessionId = "ses_1", Actor = "operator-agent:opa_1/session:ses_1", DelegatedBy = "human:usr_1",
        OperationId = id, Method = method, Path = path, Parameters = parameters, ParameterDigest = "sha256:aa",
        Target = "project:PROJ-1/task:AGT-1234", InstructionSource = OperatorInstructionSources.OwnerChat,
    };
}
