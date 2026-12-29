using AgentStudio.Cli;
using AgentStudio.Diagnostics;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Orchestrator;
using AgentStudio.Pipeline;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5682: every place that hides keys by <see cref="CredentialPattern"/>
/// keeps ordinary words and hides keys. The credentials are put together at
/// runtime, so this file holds no value that a push scanner would recognise.
/// </summary>
public sealed class CredentialPatternTests
{
    /// <summary>The text a place stores or sends, and whether it reports a hidden secret; null when it reports none ever.</summary>
    private sealed record Hidden(string Text, bool? Reported);

    private static readonly Dictionary<string, Func<string, Hidden>> Places = new(StringComparer.Ordinal)
    {
        ["prompt boundary check"] = text =>
        {
            var check = OrchestratorPromptBoundary.Check(PipelineCatalogue.SummaryAssessmentStepId, text);
            Assert.Null(check.Failure);
            return new(check.Prompt, check.Prompt.Contains("[omission: secret]", StringComparison.Ordinal));
        },
        ["prompt boundary redaction"] = text => new(OrchestratorPromptBoundary.Redact(text), null),
        ["context digest"] = text => Digest(project: "alpha", reason: text),
        ["context digest project name"] = text => Digest(project: text, reason: "none"),
        ["review evidence window"] = text => ReviewEvidence("[agent] " + text + "\n[agent] [[TASK_DONE]]"),
        ["review evidence signal"] = text => ReviewEvidence(
            "[agent] [[TASK_NEEDS_INPUT: " + text.Replace('\n', ' ') + "]]"),
        ["post-abort review"] = text =>
        {
            var bounded = PostAbortReviewStepService.BoundEvidence(AbortRequest(text));
            return new(bounded.CliOutputTail, bounded.Omissions.Contains("cliOutputTail:secret"));
        },
        ["abort output tail"] = text =>
        {
            var tail = ProjectRunner.BuildCliOutputTail([new() { Text = text }]);
            return new(tail, tail.Contains("[omitted: secret]", StringComparison.Ordinal));
        },
        ["review decision input"] = text =>
        {
            var grounds = ReviewInputDecisionGatewayTests.SubmitSummary(text).Grounds;
            return new(string.Concat(grounds.Facts.Where(fact => fact.Id.StartsWith("review.summary.", StringComparison.Ordinal))
                .Select(fact => fact.Value)), grounds.Omissions.Any(item => item.Reason == "secret"));
        },
        ["decision grounds"] = text =>
        {
            var input = DecisionGroundsPolicyTests.Input();
            var grounds = DecisionGroundsPolicy.Freeze(input with
            {
                Facts = [.. input.Facts, input.Facts[0] with { Id = "log.line", Value = text }],
            });
            return new(grounds.Facts.Single(fact => fact.Id == "log.line").Value,
                grounds.Omissions.Any(item => item.Reason == "secret"));
        },
        ["model selection ledger"] = text => new(ModelSelectionLedger.Redact(text)!, null),
        ["backend log"] = text => new(LogRedactor.Scrub(text), null),
    };

    private static readonly string[] Words =
    [
        "task-class-routing/", "risk-assessment-report", "disk-cleanup-service", "mask-detection-model",
        "Task-Complexity-Overview",
    ];

    private static readonly string[] KeyKinds = ["ant-oat01-", "proj-", "svcacct-"];

    /// <summary>
    /// Literal and escaped delimiters that can stand directly before a key.
    /// </summary>
    private static readonly string[] Before =
    [
        "", "first line\n", "used ", "\"", "'", "key=", "key:", "https://host/", "(", "[",
        @"first line\n", @"used\t", @"\u0022", @"\u000a", @"\u0009", @"\u005b",
        @"\x22", @"\x0A", @"\x09", @"\x5B", "%22", "%0A", "%09", "%5B", "\u001b[32m",
    ];

    public static TheoryData<string> PlaceNames => new(Places.Keys);

    [Theory, MemberData(nameof(PlaceNames))]
    public void Escaped_word_characters_keep_the_word_readable(string place)
    {
        foreach (var before in new[] { @"\u0061", @"\x61", "%61", @"\u005A", @"\x30", "%39", @"\u005f", @"\x2D" })
        {
            var word = before + "sk-class-routing/";
            var hidden = Places[place]($"see {word} now");
            Assert.Contains(word, hidden.Text);
            Assert.NotEqual(true, hidden.Reported);
        }
    }

    [Theory, MemberData(nameof(PlaceNames))]
    public void Ordinary_words_stay_and_report_no_secret(string place)
    {
        foreach (var word in Words)
        {
            var hidden = Places[place]($"see {word} now");
            Assert.Contains($"see {word} now", hidden.Text);
            Assert.NotEqual(true, hidden.Reported);
        }
    }

    [Theory, MemberData(nameof(PlaceNames))]
    public void Keys_are_hidden_and_reported(string place)
    {
        var random = new Random(5682);
        foreach (var kind in KeyKinds)
            foreach (var before in Before)
            {
                var body = Body(random, 40);
                var hidden = Places[place](before + "sk-" + kind + body + " now");
                Assert.False(hidden.Text.Contains(body, StringComparison.Ordinal), $"{kind} after '{before}' is visible");
                Assert.DoesNotContain("sk-" + kind + body[..4], hidden.Text);
                Assert.NotEqual(false, hidden.Reported);
            }
    }

    [Theory, MemberData(nameof(PlaceNames))]
    public void Github_tokens_and_named_secrets_stay_hidden(string place)
    {
        var random = new Random(5682);
        var named = new List<string> { "gh" + "p_", "api_key=", "authorization: ", "password=", "secret=" };
        // The log has its names from CredentialRedactor, which knows no hyphen here.
        if (place != "backend log") named.Add("api-key: ");
        foreach (var before in named)
        {
            var body = Body(random, 36);
            Assert.DoesNotContain(body, Places[place]("used " + before + body + " now").Text);
        }
    }

    [Fact]
    public void Ledger_and_log_keep_their_own_shapes()
    {
        var body = Body(new Random(5682), 36);
        foreach (var before in new[] { "token: ", "Bearer ", "AIza" })
            Assert.DoesNotContain(body, ModelSelectionLedger.Redact("used " + before + body + " now"));
        foreach (var before in new[] { "token: ", "Bearer ", "gh" + "s_" })
            Assert.DoesNotContain(body, LogRedactor.Scrub("used " + before + body + " now"));
    }

    [Fact]
    public void Backend_log_hides_short_keys_with_a_hyphen_after_the_kind()
    {
        // 20 characters: below the length that CredentialRedactor requires for these kinds.
        var body = Body(new Random(5682), 20);
        Assert.Equal("used sk-[REDACTED] now", LogRedactor.Scrub("used sk-" + "proj-" + body + " now"));
        Assert.Equal("used sk-[REDACTED] now", LogRedactor.Scrub("used sk-" + "svcacct-" + body + " now"));
        Assert.Equal("used sk-ant-[REDACTED] now", LogRedactor.Scrub("used sk-" + "ant-" + body[..12] + " now"));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("7")]
    [InlineData("_")]
    [InlineData("-")]
    public void A_key_does_not_begin_inside_a_word(string before)
        => Assert.DoesNotMatch(CredentialPattern.ProviderKey, before + "sk-" + Body(new Random(5682), 40));

    private static string Body(Random random, int length)
        => random.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", length);

    private static Hidden Digest(string project, string reason)
    {
        Assert.True(OrchestratorContextKey.TryParse("global", out var context));
        var digest = OrchestratorContextDigestService.RenderDigest(new OrchestratorContextDigestData(
            context, DateTime.UnixEpoch, [new DigestProjectLanes(project, 1, new Dictionary<string, int>(), "manual", 0, 1)],
            null, [], [], new QuotaReport(), [], new TaskWatcherHealthSnapshot(null, 0, 0, null, null, false),
            [new DigestDecision(DateTime.UnixEpoch, "alpha", "AGT-1", "decision", reason)]));
        return new(digest, digest.Contains("Evidence omissions: secret", StringComparison.Ordinal));
    }

    private static Hidden ReviewEvidence(string log)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, log);
            var read = ReviewDecisionEvidenceReader.Read(path);
            return new(read.PromptWindow + "\n" + read.Signal?.Reason, read.Omissions.Contains("secret"));
        }
        finally { File.Delete(path); }
    }

    private static PostAbortReviewRequest AbortRequest(string output) => new(
        Project: "demo", JobId: "job", JobFolderPath: "job", TaskTitle: "Title", TaskBody: "Body",
        AbortReason: "watchdog", AbortPhase: "ToolExecuting", CliOutputTail: output, ToolCallsLiveness: "none",
        GitState: "clean", TranscriptUsage: "none", CliType: "claude", Model: "model");
}
