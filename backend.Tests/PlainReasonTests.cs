using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Xunit;

// clock-independent: every time in this file is a fixed label inside a text.
namespace AgentStudio.Tests;

/// <summary>AGT-5405: a stored reason as text for a person who does not know the code.</summary>
public sealed class PlainReasonTests
{
    private static readonly string Sha = string.Concat(Enumerable.Repeat("a1b2c3d4", 5));
    private static readonly string RunId = "run_" + Sha[..32];

    [Theory]
    [InlineData("Implemented **SM-D6 option H3**. The dedicated control-plane stack loads the secret store KEK and GitHub App credentials from Vault, keeps one-shot CLI logins outside the API data volume, and defers legacy code review to remote execution. The migration guide covers cutover, rollback and both takeover procedures. [Stage 2 migration guide](/home/agent/runner-work/PROJ-002/worktrees/AGT-3383/docs/operations/setup/studio-website.md:168)",
        "Implemented SM-D6 option H3. The dedicated control-plane stack loads the secret store KEK and GitHub App credentials from Vault, keeps one-shot CLI logins outside the API data volume, and defers legacy code review to remote execution.")]
    [InlineData("The remote agent reported a blocker: h11-codex-delivery-proof",
        "The agent could not continue: the proof of a delivery with Codex is missing.")]
    [InlineData("[environmental] Auto Review had no active owner for 30 minutes. Last run completed at 2026-12-10 08:17 UTC. …",
        "Auto Review had no active owner for 30 minutes. Last run completed at 2026-12-10 08:17 UTC.")]
    [InlineData("Remote commit attribution rejected for 'AIP-22': commits lacking task attribution: 52ac0d1 (…), 03dabcf (…)",
        "The delivery contains commits that do not name this card. The agent has to add the card key to them.")]
    public void Stored_reasons_of_the_card(string stored, string expected)
        => Assert.Equal(expected, PlainReason.Of(stored));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    [InlineData("/home/agent/runner-work/results/status.md")]
    [InlineData("`/home/agent/runner-work/results/status.md:12`")]
    [InlineData("[Report](docs/operations/report.md)")]
    [InlineData("[environmental] (/home/agent/a/b.md)")]
    [InlineData("Parked with no recorded cause.")]
    public void Nothing_left_says_that_no_reason_was_given(string? stored)
        => Assert.Equal("No reason was given.", PlainReason.Of(stored));

    [Theory]
    [InlineData("[environmental] Die Prüfung brach am 28. Dezember ab (`/home/agent/lauf/protokoll.txt`). Der Rechner war z. B. Ohne Netz. Ein dritter Satz.",
        "Die Prüfung brach am 28. Dezember ab. Der Rechner war z. B. Ohne Netz.")]
    [InlineData("## Ergebnis\n\n- **Fertig.** Siehe [Anleitung](docs/anleitung.md) und [Seite](https://studio.test/a).",
        "Ergebnis Fertig. Siehe und Seite.")]
    public void German_reasons_follow_the_same_rules_without_translation(string stored, string expected)
        => Assert.Equal(expected, PlainReason.Of(stored));

    [Theory]
    [InlineData("The page [Costs](https://studio.test/costs) and card [AGT-12](/#/tasks/AGT-12) differ.", "The page Costs and card AGT-12 differ.")]
    [InlineData("The report [status](results/status.md) is empty.", "The report is empty.")]
    [InlineData("The build of backend/Features/Tasks/Board.cs:12 failed (see ./logs/build.log).", "The build of failed.")]
    [InlineData("Files C:\\work\\a.txt, ~/notes.md and docs/a.md are missing.", "Files are missing.")]
    [InlineData("Use read and/or write, CI/CD and 24/12/2026.", "Use read and/or write, CI/CD and 24/12/2026.")]
    [InlineData("The limit resets at 2026-12-27T09:00:00.0000000Z.", "The limit resets at 2026-12-27 09:00 UTC.")]
    [InlineData("The key uses ed25519 and 1234567 files.", "The key uses ed25519 and 1234567 files.")]
    public void Paths_disappear_and_ordinary_text_stays(string stored, string expected)
        => Assert.Equal(expected, PlainReason.Of(stored));

    [Fact]
    public void Run_review_and_commit_ids_disappear_with_their_brackets()
    {
        Assert.Equal("Review attempt is terminal. The run failed.",
            PlainReason.Of($"Review attempt review_{Sha[..32]} is terminal. The run ({RunId}) failed at commit {Sha}."));
        Assert.Equal("The merge stopped.", PlainReason.Of($"The merge [{Sha[..7]}, `{Sha[..12]}`] stopped."));
        Assert.Equal("The report covers another run.", PlainReason.Of($"The report covers another run ({Guid.Parse(Sha[..32]):D})."));
    }

    [Fact]
    public void One_long_sentence_ends_after_a_whole_word()
    {
        var stored = string.Join(' ', Enumerable.Repeat("measured", 67))[..600];
        var plain = PlainReason.Of(stored);
        Assert.InRange(plain.Length, 200, PlainReason.Limit);
        Assert.EndsWith("measured…", plain);
    }

    [Theory]
    [InlineData("The remote agent reported a blocker: no-gpu_on-host", "The agent could not continue and named the reason: no gpu on host.")]
    [InlineData("The remote agent requires operator input: timeout", "The agent could not continue and named the reason: timeout.")]
    [InlineData("Agent emitted [[TASK_BLOCKED]]: the host has no graphics card. Add one.", "The host has no graphics card. Add one.")]
    [InlineData("The remote agent reported a blocker: agt-77-implementation-not-integrated",
        "The agent could not continue: the work of another card that it builds on is not merged yet.")]
    [InlineData("[agent-blocked]", "The agent could not continue and stopped. Read its report, then answer it or start another round.")]
    [InlineData("escalated: agent-blocked", "The agent could not continue and stopped. Read its report, then answer it or start another round.")]
    [InlineData("reserved-worker-unavailable: Machine three is offline.", "Machine three is offline.")]
    public void Codes_become_sentences(string stored, string expected) => Assert.Equal(expected, PlainReason.Of(stored));

    [Fact]
    public void Long_unknown_code_stays_below_the_limit()
        => Assert.InRange(PlainReason.Of(string.Join('-', Enumerable.Repeat("part", 100))).Length, 200, PlainReason.Limit);

    [Fact]
    public void Finished_card_shows_its_short_version_then_its_summary_then_its_title()
    {
        var card = new TaskInfo
        {
            Key = "ALPHA-1", ProjectName = "alpha", State = TaskStates.HumanReview, Title = "Restore **plan**",
            Summary = "## Result\n\n**Restore** works. It takes 4 minutes.", ShortVersion = "A lost server is back in 4 minutes.",
        };
        Assert.Equal("Needs human review. Check acceptance readiness before accepting.", Item(card).Reason);
        Assert.Equal("A lost server is back in 4 minutes.", Item(card).PlainReason);
        Assert.Equal("Restore works.", Item(card with { ShortVersion = null }).PlainReason);
        Assert.Equal("Restore plan", Item(card with { ShortVersion = null, Summary = null }).PlainReason);

        // The limit of stored reasons does not cut a card text.
        var written = string.Join(' ', Enumerable.Repeat("measured", 31));
        Assert.Equal(written, Item(card with { ShortVersion = written }).PlainReason);
        var summary = string.Join(' ', Enumerable.Repeat("measured", 60)) + ".";
        Assert.Equal(summary, Item(card with { ShortVersion = null, Summary = summary }).PlainReason);

        static OperatorAttentionItem Item(TaskInfo card) => Assert.Single(OperatorAttention.Project(
            OperatorDecisionFacts.FromTasks([card], _ => null), OperatorDecisionReader.Everything).Items);
    }

    [Theory]
    [InlineData(AcceptanceReadinessClasses.OwnerDecision, AcceptanceReadinessClasses.NotIntegrated, null, "The work is not merged yet.")]
    [InlineData(AcceptanceReadinessClasses.OwnerDecision, AcceptanceReadinessClasses.Ready, null, null)]
    [InlineData(AcceptanceReadinessClasses.OwnerDecision, AcceptanceReadinessClasses.Ready, "Which one?", "Your answer to an open question is missing.")]
    [InlineData(AcceptanceReadinessClasses.Ready, AcceptanceReadinessClasses.Ready, null, "A passing test run of the merged code is missing.")]
    [InlineData(AcceptanceReadinessClasses.IntegratedUnverified, null, null, "A passing test run of the merged code is missing.")]
    public void Missing_part_of_the_acceptance_is_named(string disposition, string? completion, string? question, string? expected)
    {
        var candidate = new AcceptanceCandidate("job", "ALPHA-1", "alpha", TaskStates.HumanReview, null, "waiting", disposition, "",
            "human-operator", null, null, null, null, null, null, null, null, DateTime.UnixEpoch, null, null) { CompletionReadiness = completion };
        var card = new TaskInfo { ParkedBlocker = question is null ? null
            : Park("") with { Decision = new ParkedDecisionStatus("", question, [], [], null) } };
        Assert.Equal(expected, PlainReason.Missing(card, candidate));
        Assert.Null(PlainReason.Missing(card, candidate with { Status = "available" }));
        Assert.Null(PlainReason.Missing(card, null));
    }

    [Fact]
    public void Missing_sentence_follows_the_card_text_as_its_own_sentence()
    {
        Assert.Equal("Restore plan. The work is not merged yet.", PlainReason.Join("Restore plan", "The work is not merged yet."));
        Assert.Equal("It works! The work is not merged yet.", PlainReason.Join("It works!", "The work is not merged yet."));
        Assert.Equal("Restore plan", PlainReason.Join("Restore plan", null));
    }

    [Fact]
    public void Board_card_carries_the_plain_reason_beside_the_stored_one()
    {
        var parked = CardWaitingReason.Attach(new TaskInfo { State = TaskStates.Escalated,
            ParkedBlocker = Park("The remote agent reported a blocker: h11-codex-delivery-proof") });
        Assert.Equal("The agent could not continue: the proof of a delivery with Codex is missing.", parked.PlainReason);
        Assert.Equal("The remote agent reported a blocker: h11-codex-delivery-proof", parked.ParkedBlocker!.Reason);
        Assert.Null(CardWaitingReason.Attach(new TaskInfo { State = TaskStates.HumanReview, ParkedBlocker = parked.ParkedBlocker }).PlainReason);
        Assert.Null(CardWaitingReason.Attach(new TaskInfo { State = TaskStates.Ready }).PlainReason);
    }

    private static ParkedBlockerStatus Park(string reason)
        => new("agent-blocked", "manual", "", DateTime.UnixEpoch, 0, reason, "", null, "");
}
