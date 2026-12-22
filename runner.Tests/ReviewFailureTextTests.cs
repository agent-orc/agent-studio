using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5336 (AGT-5324 finding D10): a failure summary kept the head of stderr
/// and dropped the tail, where the real cause usually is, without a mark.
/// </summary>
public sealed class ReviewFailureTextTests
{
    [Fact]
    public void Failure_detail_keeps_its_end_and_marks_the_cut()
    {
        var stderr = "npm ERR! prepare failed " + new string('x', 1_234 - 24 - 10) + "REAL-CAUSE";
        Assert.Equal(1_234, stderr.Length);

        var detail = RemoteReviewWorkspace.FailureDetail(new ProcessResult(1, string.Empty, stderr));

        Assert.True(detail.Length <= 1_000, $"length {detail.Length}");
        Assert.StartsWith("npm ERR! prepare failed", detail, StringComparison.Ordinal);
        Assert.EndsWith("REAL-CAUSE", detail, StringComparison.Ordinal);
        var kept = detail.Length - MarkLength(detail);
        Assert.Contains($" … [truncated {stderr.Length - kept} chars] … ", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Failure_detail_within_the_limit_is_unchanged()
        => Assert.Equal("fatal: tool missing",
            RemoteReviewWorkspace.FailureDetail(new ProcessResult(1, string.Empty, "fatal:\n tool missing\n")));

    [Theory]
    [InlineData(1_001, 1_000)]
    [InlineData(100_000, 1_000)]
    [InlineData(10_000, 200)]
    public void Shortened_text_stays_within_the_limit_and_names_the_omitted_count(int length, int limit)
    {
        var text = string.Concat(Enumerable.Range(0, length).Select(index => (char)('a' + index % 26)));

        var shortened = ReviewFailureText.Shorten(text, limit);

        Assert.True(shortened.Length <= limit, $"length {shortened.Length}");
        var kept = shortened.Length - MarkLength(shortened);
        Assert.Contains($"[truncated {length - kept} chars]", shortened, StringComparison.Ordinal);
        Assert.StartsWith(text[..10], shortened, StringComparison.Ordinal);
        Assert.EndsWith(text[^10..], shortened, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cut_test_failure_message_says_its_beginning_is_missing()
    {
        var message = "Assert failed at start " + new string('y', ReviewCommandOutputTailDto.MaximumCharacters)
            + " REAL-CAUSE";

        var bounded = ReviewCommandExitDiagnosis.FailureMessage(message);

        Assert.True(bounded.Length <= ReviewCommandOutputTailDto.MaximumCharacters);
        Assert.StartsWith(ReviewCommandExitDiagnosis.EarlierOutputTruncatedMark, bounded, StringComparison.Ordinal);
        Assert.EndsWith("REAL-CAUSE", bounded, StringComparison.Ordinal);
        Assert.Equal("short failure", ReviewCommandExitDiagnosis.FailureMessage("short failure"));
    }

    private static int MarkLength(string text)
    {
        var start = text.IndexOf(" … [truncated ", StringComparison.Ordinal);
        var end = text.IndexOf(" chars] … ", start, StringComparison.Ordinal) + " chars] … ".Length;
        return end - start;
    }
}
