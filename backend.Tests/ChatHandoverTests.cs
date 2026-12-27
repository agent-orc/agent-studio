using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Xunit;
using static AgentStudio.Tests.ChatRecipientResolverTests;

namespace AgentStudio.Tests;

public sealed class ChatHandoverTests
{
    private static readonly TeamMemberActivationV1 From =
        Member("@quinn-alpha", "quality", ["review.evidence"]) with { RoleId = "sender-role" };

    [Fact]
    public void Block_is_stripped_from_member_text_and_only_the_first_is_read()
    {
        const string reply = """
            Dana knows the links better.

            ```studio-handover
            {"to": "@dana-alpha", "reason": "Docs links are hers.", "summary": "Two links in the guide are broken."}
            ```

            ```studio-handover
            {"to": "@ops-alpha", "reason": "Second", "summary": ""}
            ```
            """;
        var parsed = ChatHandoverParser.Parse(reply, memberTurn: true);
        Assert.Equal("Dana knows the links better.", parsed.Text);
        Assert.Equal(new ParsedChatHandover("@dana-alpha", "Docs links are hers.", "Two links in the guide are broken."),
            parsed.Handover);
        Assert.Null(parsed.Error);

        // The Studio chat does not hand over: its text stays as written.
        Assert.Equal(reply, ChatHandoverParser.Parse(reply, memberTurn: false).Text);
        Assert.Equal("Dana knows the links better.",
            ChatActionParser.StripForDisplay("Dana knows the links better.\n\n```studio-handover\n{\"to\":", memberTurn: true));
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[1]", "not a JSON object")]
    [InlineData("{\"to\": \"@dana-alpha\"}", "needs to and reason")]
    public void Malformed_block_leaves_the_text_and_reports_why_no_handover_is_offered(string body, string error)
    {
        var parsed = ChatHandoverParser.Parse($"Answer.\n\n```studio-handover\n{body}\n```\n", memberTurn: true);
        Assert.Equal("Answer.", parsed.Text);
        Assert.Null(parsed.Handover);
        Assert.Contains(error, parsed.Error);

        var offer = ChatHandovers.Offer(Card, [From], From, parsed);
        Assert.Null(offer.Offer);
        Assert.StartsWith("No handover offered:", offer.Refusal);
    }

    [Fact]
    public void Valid_target_is_offered_with_both_handles_reason_and_summary()
    {
        var docs = Member("@dana-alpha", "docs", ["review.evidence"]) with { PreviousHandles = ["@old-alpha"] };
        var offer = ChatHandovers.Offer(Card, [From, docs], From,
            new("", new("old-alpha", "Docs links are hers.", "Two links are broken.")));
        Assert.Null(offer.Refusal);
        Assert.Equal(new OrchestratorChatHandoverDto(From.InstanceId!, docs.InstanceId!, "Docs links are hers.", "Two links are broken.")
        {
            FromHandle = From.Handle, FromName = From.Name, ToHandle = docs.Handle, ToName = docs.Name,
        }, offer.Offer);
    }

    [Fact]
    public void Unknown_target_is_refused()
    {
        var check = ChatRecipientResolver.CheckHandover(Card, [From], From.InstanceId!, "@nobody-alpha");
        Assert.Null(check.Target);
        Assert.Equal("unknown", check.Refusal);
        Assert.Equal("@nobody-alpha is not a member of this team.", check.Message);
    }

    [Theory]
    [InlineData(TeamMemberStates.Paused, "paused", "@dana-alpha is paused.")]
    [InlineData("draft", "inactive", "@dana-alpha is not active.")]
    public void Inactive_target_is_refused(string state, string reason, string message)
    {
        var docs = Member("@dana-alpha", "docs", ["review.evidence"]) with { State = state };
        var check = ChatRecipientResolver.CheckHandover(Card, [From, docs], From.InstanceId!, "@dana-alpha");
        Assert.Null(check.Target);
        Assert.Equal(reason, check.Refusal);
        Assert.Equal(message, check.Message);
    }

    [Fact]
    public void Retired_target_is_refused_and_its_successor_offered_instead()
    {
        var retired = Member("@mara-alpha", "retired", ["review.evidence"]) with { State = TeamMemberStates.Retired };
        var successor = Member("@dana-alpha", "docs", ["review.evidence"]);
        var check = ChatRecipientResolver.CheckHandover(Card, [From, retired, successor], From.InstanceId!, "@mara-alpha");
        Assert.Equal(successor.InstanceId, check.Target!.InstanceId);
        Assert.Equal(retired.Handle, check.Retired!.Handle);
        Assert.Null(check.Refusal);

        var offer = ChatHandovers.Offer(Card, [From, retired, successor], From, new("", new("@mara-alpha", "Why", "")));
        Assert.Equal(successor.Handle, offer.Offer!.ToHandle);
        Assert.Equal(retired.Handle, offer.Offer.RetiredHandle);

        // Without a successor that covers the card, the retired target is only refused.
        var notCovering = successor with { Scope = new([Project.Id], ["docs.links"]) };
        var refused = ChatRecipientResolver.CheckHandover(Card, [From, retired, notCovering], From.InstanceId!, "@mara-alpha");
        Assert.Null(refused.Target);
        Assert.Equal("retired", refused.Refusal);
        Assert.Equal("retired", ChatRecipientResolver.CheckHandover(Card, [From, retired], From.InstanceId!, "@mara-alpha").Refusal);
    }

    [Fact]
    public void Same_member_is_refused()
    {
        var check = ChatRecipientResolver.CheckHandover(Card, [From], From.InstanceId!, "@QUINN-ALPHA");
        Assert.Null(check.Target);
        Assert.Equal("same-member", check.Refusal);
    }

    [Theory]
    [InlineData(OrchestratorContextKey.TaskKind, "@dana-alpha does not cover this card.")]
    [InlineData(OrchestratorContextKey.WorkbenchKind, "@dana-alpha does not cover this Dossier.")]
    public void Target_that_does_not_cover_the_context_is_refused(string kind, string message)
    {
        var docs = Member("@dana-alpha", "docs", ["docs.links"]);
        var check = ChatRecipientResolver.CheckHandover(Card with { Kind = kind }, [From, docs], From.InstanceId!, "@dana-alpha");
        Assert.Null(check.Target);
        Assert.Equal("not-covering", check.Refusal);
        Assert.Equal(message, check.Message);

        var elsewhere = docs with { Scope = new(["beta"], ["review.evidence"]), Place = new(TeamMemberPlaces.Workspace, "main") };
        Assert.Equal("out-of-scope",
            ChatRecipientResolver.CheckHandover(Card, [From, elsewhere], From.InstanceId!, "@dana-alpha").Refusal);
    }

    [Fact]
    public void Candidates_connected_by_hands_off_to_come_first_and_no_relation_is_required()
    {
        var anna = Member("@anna-alpha", "anna", ["review.evidence"]);
        var zoe = Member("@zoe-alpha", "zoe", ["review.evidence"]);
        var paused = Member("@ben-alpha", "ben", ["review.evidence"]) with { State = TeamMemberStates.Paused };
        var members = new[] { From, anna, zoe, paused };

        Assert.Equal(new[] { "@anna-alpha", "@zoe-alpha" }, ChatRecipientResolver.HandoverCandidates(
            Card, members, From.InstanceId!, new HashSet<string>()).Select(member => member.Handle));
        Assert.Equal(new[] { "@zoe-alpha", "@anna-alpha" }, ChatRecipientResolver.HandoverCandidates(
            Card, members, From.InstanceId!, new HashSet<string> { zoe.InstanceId! }).Select(member => member.Handle));
    }

    [Fact]
    public void Only_the_latest_answer_offer_is_accepted_and_its_target_is_checked_again()
    {
        var docs = Member("@dana-alpha", "docs", ["review.evidence"]);
        var offer = ChatHandovers.Offer(Card, [From, docs], From, new("", new("@dana-alpha", "Why", "Summary"))).Offer!;
        var reply = new OrchestratorChatTurn { Role = OrchestratorChatRoles.Orchestrator, Text = "Answer.", Handover = offer };
        var user = new OrchestratorChatTurn { Role = OrchestratorChatRoles.User, Text = "Question" };

        var (selection, handover, refusal) = ChatHandovers.Accept(Card, [From, docs], [user, reply], new(reply.Id));
        Assert.Null(refusal);
        Assert.Equal(offer, handover);
        Assert.Equal(docs, selection!.Member);
        Assert.Equal("handover", selection.Decorate(new() { Text = "Hi" }, "run").RecipientReason);

        var later = new OrchestratorChatTurn { Role = OrchestratorChatRoles.Orchestrator, Text = "Later answer." };
        Assert.Equal("This handover offer is no longer open.",
            ChatHandovers.Accept(Card, [From, docs], [reply, user, later], new(reply.Id)).Refusal);
        Assert.Equal("This handover offer is no longer open.",
            ChatHandovers.Accept(Card, [From, docs], [user, reply], new("other")).Refusal);

        // AGT-5103: a second opinion runs beside the conversation, so the offer stays open after it.
        var opinion = later with { Opinion = new(ChatOpinionLink.SecondOpinion, user.Id) };
        Assert.Equal(offer, ChatHandovers.Accept(Card, [From, docs], [user, reply, opinion], new(reply.Id)).Handover);

        var paused = docs with { State = TeamMemberStates.Paused };
        Assert.Equal("@dana-alpha can no longer take over this conversation.",
            ChatHandovers.Accept(Card, [From, paused], [user, reply], new(reply.Id)).Refusal);
    }

    [Fact]
    public void Brief_carries_the_sender_reason_summary_and_recent_turns()
    {
        var brief = ChatHandovers.Brief(new("from", "to", "Docs links are hers.", "Two links are broken.") { FromHandle = "@quinn-alpha" },
            "Operator [t1]: Check the guide.");
        Assert.Contains("@quinn-alpha handed this conversation over to you", brief);
        Assert.Contains("Reason: Docs links are hers.", brief);
        Assert.Contains("Two links are broken.", brief);
        Assert.Contains("Last 8 turns of the conversation:\nOperator [t1]: Check the guide.", brief);
    }
}
