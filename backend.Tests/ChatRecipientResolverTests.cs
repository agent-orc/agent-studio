using System.Text;
using AgentStudio.Goals;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ChatRecipientResolverTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
    internal static readonly ProjectRecord Project = new() { Id = "alpha", DisplayName = "Alpha", WorkspaceId = "main" };
    internal static readonly ChatRecipientContext Card = new(Project, OrchestratorContextKey.TaskKind, ["review.evidence"], []);

    [Fact]
    public void Explicit_handle_and_rename_alias_override_sticky_and_area_coverage()
    {
        var quality = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var docs = Member("@dana-alpha", "docs", ["docs.links"]) with { PreviousHandles = ["@old-alpha"] };

        var direct = ChatRecipientResolver.Resolve("Ask (@DANA-ALPHA).", Card, [quality, docs], quality.InstanceId);
        Assert.Equal(docs, direct.Member);
        Assert.Equal("handle", direct.Response.Reason);
        Assert.Null(direct.Response.AliasOf);

        var alias = ChatRecipientResolver.Resolve("Ask @old-alpha", Card, [quality, docs], quality.InstanceId);
        Assert.Equal(docs, alias.Member);
        Assert.Equal("alias", alias.Response.Reason);
        Assert.Equal(docs.Handle, alias.Response.AliasOf);
    }

    [Fact]
    public void Retired_handle_names_its_successor_and_opens_the_answer()
    {
        var retired = Member("@mara-alpha", "retired", []) with
        {
            State = TeamMemberStates.Retired,
            DeactivatedAt = Now.AddDays(-13),
        };
        var successor = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var anotherPlace = successor with { Place = new(TeamMemberPlaces.Workspace, Project.WorkspaceId) };
        var result = ChatRecipientResolver.Resolve("@mara-alpha", Card, [retired, anotherPlace, successor], null);
        Assert.Equal(successor, result.Member);
        Assert.Equal(retired.Handle, result.Response.Retired!.Handle);
        Assert.Equal(successor.Handle, result.Response.Successor!.Handle);
        Assert.Equal("retired-successor", result.Response.Reason);
        Assert.Equal("@mara-alpha is retired since 2 December 2026; I took over its role.",
            result.Decorate(new() { Text = "Answer." }, "run").Text.Split('\n')[0]);

        var studio = ChatRecipientResolver.Resolve("@mara-alpha", Card, [retired, anotherPlace], null);
        Assert.Null(studio.Response.Recipient);
        Assert.Null(studio.Response.Successor);
        Assert.Equal("retired", studio.Response.Reason);
        Assert.Equal(result.OpeningLine, studio.OpeningLine);
        Assert.Null(studio.Decorate(new(), null).MemberInstanceId);
    }

    [Theory]
    [InlineData(TeamMemberStates.Paused, "paused", "is paused")]
    [InlineData(TeamMemberStates.Active, "out-of-scope", "does not cover this project")]
    public void Unavailable_explicit_handle_is_refused_with_alternatives(string state, string reason, string refusal)
    {
        var named = Member("@dana-alpha", "docs", ["review.evidence"]) with
        {
            State = state,
            Scope = new(["other-project"], ["review.evidence"]),
        };
        var covering = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var result = ChatRecipientResolver.Resolve("Ask @dana-alpha", Card, [named, covering], covering.InstanceId);
        Assert.Null(result.Member);
        Assert.Equal(reason, result.Response.Reason);
        Assert.Contains(refusal, result.Refusal);
        Assert.Equal(covering.Handle, Assert.Single(result.Response.Candidates).Handle);
    }

    [Fact]
    public void Sticky_member_continues_before_coverage_and_needs_current_project_eligibility()
    {
        var covering = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var previous = Member("@dana-alpha", "docs", ["docs.links"]);
        var sticky = ChatRecipientResolver.Resolve("Follow up", Card, [covering, previous], previous.InstanceId);
        Assert.Equal("conversation", sticky.Response.Reason);
        Assert.Equal(previous, sticky.Member);

        var paused = previous with { State = TeamMemberStates.Paused };
        var next = ChatRecipientResolver.Resolve("Follow up", Card, [covering, paused], paused.InstanceId);
        Assert.Equal("coverage", next.Response.Reason);
        Assert.Equal(covering, next.Member);
    }

    [Fact]
    public void Coverage_uses_card_areas_dossier_goal_owners_and_project_scope()
    {
        var quality = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var docs = Member("@dana-alpha", "docs", ["docs.links"]);
        var card = ChatRecipientResolver.Resolve("", Card, [quality, docs], null);
        Assert.Equal("coverage", card.Response.Reason);
        Assert.Equal(quality, card.Member);

        var dossier = Card with
        {
            Kind = OrchestratorContextKey.WorkbenchKind, Areas = [],
            Goals = [new GoalView { Key = "AGT-G1", OwnerInstanceId = docs.InstanceId }],
        };
        Assert.Equal(docs, ChatRecipientResolver.Resolve("", dossier, [quality, docs], null).Member);
        Assert.Equal(quality, ChatRecipientResolver.Resolve("", dossier with { Areas = Card.Areas, Goals = [] },
            [quality, docs], null).Member);
        Assert.Equal("multiple", ChatRecipientResolver.Resolve("", dossier with { Areas = Card.Areas },
            [quality, docs], null).Response.Reason);

        var project = Card with { Kind = OrchestratorContextKey.ProjectKind, Areas = [] };
        Assert.Equal(docs, ChatRecipientResolver.Resolve("", project, [docs], null).Member);
        var alternatives = ChatRecipientResolver.Resolve("", project, [quality, docs], null);
        Assert.Null(alternatives.Response.Recipient);
        Assert.Equal("multiple", alternatives.Response.Reason);
        Assert.Equal(new[] { docs.Handle, quality.Handle }, alternatives.Response.Candidates.Select(member => member.Handle));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ask @quality-lead")]
    [InlineData("Email someone@quinn-alpha")]
    public void Studio_answers_when_no_member_covers_the_card_or_matches_an_e43_handle(string text)
    {
        // A legacy role identifier could address team-member API routes. It is not a chat alias.
        var member = Member("@quinn-alpha", "quality", ["docs.links"]);
        var result = ChatRecipientResolver.Resolve(text, Card, [member], null);
        Assert.Null(result.Response.Recipient);
        Assert.Equal("studio", result.Response.Reason);
        Assert.Empty(result.Response.Candidates);
    }

    [Fact]
    public void Composer_choice_wins_over_handles_and_stickiness_and_refuses_an_unavailable_member()
    {
        var quality = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var docs = Member("@dana-alpha", "docs", ["docs.links"]);
        var paused = Member("@ops-alpha", "ops", ["review.evidence"]) with { State = TeamMemberStates.Paused };

        var studio = ChatRecipientResolver.Resolve("Ask @quinn-alpha", Card, [quality, docs], quality.InstanceId, new(null));
        Assert.Null(studio.Member);
        Assert.Null(studio.Response.Recipient);
        Assert.Equal("chosen", studio.Response.Reason);
        Assert.Null(studio.Refusal);
        Assert.Null(studio.Decorate(new(), null).MemberInstanceId);

        var chosen = ChatRecipientResolver.Resolve("Ask @quinn-alpha", Card, [quality, docs], null, new(docs.InstanceId));
        Assert.Equal(docs, chosen.Member);
        Assert.Equal("chosen", chosen.Response.Reason);
        Assert.Equal("chosen", chosen.Decorate(new(), "run").RecipientReason);

        var refused = ChatRecipientResolver.Resolve("", Card, [quality, paused], null, new(paused.InstanceId));
        Assert.Null(refused.Member);
        Assert.Equal("paused", refused.Response.Reason);
        Assert.Equal("@ops-alpha is paused.", refused.Refusal);
        Assert.Equal("inactive", ChatRecipientResolver.Resolve("", Card, [quality], null, new("gone")).Response.Reason);
    }

    [Fact]
    public void Every_response_lists_covering_candidates_and_the_unavailable_members_of_the_project()
    {
        var quality = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var docs = Member("@dana-alpha", "docs", ["docs.links"]);
        var paused = Member("@ops-alpha", "ops", ["review.evidence"]) with { State = TeamMemberStates.Paused };
        var retired = Member("@mara-alpha", "retired", ["review.evidence"]) with { State = TeamMemberStates.Retired };
        var elsewhere = Member("@zoe-beta", "beta", ["review.evidence"]) with { Place = new(TeamMemberPlaces.Project, "beta") };
        var workspace = Member("@wes-main", "workspace", ["review.evidence"]) with
        {
            Place = new(TeamMemberPlaces.Workspace, Project.WorkspaceId),
            Scope = new(["beta"], ["review.evidence"]),
        };

        var result = ChatRecipientResolver.Resolve("", Card, [quality, docs, paused, retired, elsewhere, workspace], null);
        Assert.Equal(quality, result.Member);
        Assert.Equal(quality.Handle, Assert.Single(result.Response.Candidates).Handle);
        Assert.Equal(
            new[] { ("@dana-alpha", "not-covering"), ("@mara-alpha", "retired"), ("@ops-alpha", "paused"), ("@wes-main", "out-of-scope") },
            result.Response.Unavailable!.Select(entry => (entry.Member.Handle, entry.Reason)));
    }

    [Fact]
    public void Grounds_are_bounded_by_utf8_bytes_and_record_ids_read_and_omitted_per_source()
    {
        var member = Member("@quinn-alpha", "quality", ["review.evidence"]);
        // Web JSON escapes these characters. Measure the actual serialized text that reaches the model.
        const string text = "é引用";
        var notes = Enumerable.Range(1, 16).Select(n => new TeamMemberNoteView(
            new($"N-{n:D2}", "lesson", "test", DateOnly.FromDateTime(Now), null, ["review.evidence"],
                string.Concat(Enumerable.Repeat(text, 80))), $"rev-{n}", 0, null));
        var decisions = Enumerable.Range(1, 12).Select(n => new TeamMemberDecisionV1(
            $"D-{n}", member.InstanceId!, "proposal", new string('é', 130), "", [], Now.AddMinutes(-n), "open", null));
        var goals = Enumerable.Range(1, 14).Select(n => new GoalView
        {
            Key = $"AGT-G{n}", Title = new string('é', 100), OwnerInstanceId = member.InstanceId, Revision = "v1",
        }).ToArray();

        var memory = ChatMemberGrounds.Compose(Card with { Goals = goals }, member, notes, decisions, Now);
        Assert.InRange(Encoding.UTF8.GetByteCount(memory.Text), 5_000, 8_000);
        foreach (var (kind, budget) in new[] { ("note", 4_000), ("decision", 2_000), ("goal", 2_000) })
        {
            var included = memory.Sources.Where(source => source.Kind == kind && source.Status == "included").ToArray();
            var omitted = memory.Sources.Where(source => source.Kind == kind && source.Status == "omitted-budget").ToArray();
            Assert.NotEmpty(included);
            Assert.NotEmpty(omitted);
            var lines = included.Select(source => Assert.Single(memory.Text.Split('\n'),
                line => line.Contains($"\"{source.SourceId}\"", StringComparison.Ordinal)));
            Assert.InRange(lines.Sum(line => Encoding.UTF8.GetByteCount(line) + 1), 1, budget);
            Assert.All(omitted, source => Assert.DoesNotContain($"\"{source.SourceId}\"", memory.Text));
        }
    }

    [Fact]
    public void Grounds_consider_only_five_recent_decision_outcomes_and_unexpired_area_notes()
    {
        var member = Member("@quinn-alpha", "quality", ["review.evidence"]);
        var date = DateOnly.FromDateTime(Now);
        TeamMemberNoteView Note(string id, DateOnly? expires, string area) =>
            new(new(id, "lesson", "test", date, expires, [area], "Evidence"), "rev", 0, null);
        var decisions = Enumerable.Range(1, 7).Select(n => new TeamMemberDecisionV1(
            $"item-{n}", member.InstanceId!, "proposal", "Decision", "", [], Now.AddDays(-10), "accepted",
            new("accepted", "Evidence", null, Now.AddMinutes(-n)), DecisionId: $"D-{n}"));
        var memory = ChatMemberGrounds.Compose(Card, member,
            [Note("N-1", null, "review.evidence"), Note("N-2", date, "review.evidence"), Note("N-3", null, "docs.links")],
            decisions, Now);
        Assert.Equal(new[] { "N-1", "D-1", "D-2", "D-3", "D-4", "D-5" }, memory.Sources.Select(source => source.SourceId));
    }

    internal static TeamMemberActivationV1 Member(string handle, string id, string[] areas)
    {
        var descriptor = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor with { Scope = new(["*"], areas) };
        return new(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1, descriptor.Revision,
            TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), descriptor.Attributes,
            descriptor.Budget, new([Project.Id], areas), descriptor.Operations, Now, "owner", Now, null, null, [])
        {
            InstanceId = id,
            RoleId = descriptor.Id,
            Name = id,
            Handle = handle,
            Place = new(TeamMemberPlaces.Project, Project.Id),
        };
    }
}
