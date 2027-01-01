using System.Text.Json;
using AgentStudio.MorningRound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5543: one round per project and day, member states, retention and refused writes.</summary>
public sealed class MorningRoundStoreTests : IDisposable
{
    private const string Workspace = "ws-default";
    private const string Project = "PROJ-001";
    private static readonly DateOnly Today = new(2026, 12, 28);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "morning-round-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 6, 5, 0, TimeSpan.Zero));

    [Fact]
    public void A_checked_text_is_stored_with_time_digest_and_used_facts()
    {
        Assert.Empty(Write(MorningRoundTextValidatorTests.Valid()));

        var day = Store().Read(Workspace, Project, null, Today)!;
        Assert.Equal(Today, day.Date);
        var member = Assert.Single(day.Members);
        Assert.Equal((RoundMemberStates.Written, "quality-lead", "quality-lead-agt"), (member.State, member.RoleId, member.InstanceId));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, member.Text!.WrittenAtUtc);
        Assert.Equal(DateTimeKind.Utc, member.Text.WrittenAtUtc.Kind);
        Assert.Equal(RoundFact.Digest(MorningRoundTextValidatorTests.Facts.Reverse().ToArray()), member.Text.FactsDigest);
        Assert.Equal(("bugs.open", "12"), (Assert.Single(member.Text.Facts).Id, member.Text.Facts[0].Value));
        Assert.Equal("{f:bugs.open} bugs are open.", member.Text.Say);
        Assert.Equal("AGT-12", member.Text.Questions[0].Sources[0].Ref);
        Assert.Equal("report-7", member.Text.Objection!.Sources[0].Ref);
        Assert.True(File.Exists(FileOf(Today)));
    }

    [Fact]
    public void A_refused_text_is_not_stored()
    {
        var refusals = Write(MorningRoundTextValidatorTests.Valid() with { Say = "There are 12 bugs." });
        Assert.Equal(RoundTextRefusals.TypedNumber, Assert.Single(refusals).Code);
        Assert.Null(Store().Read(Workspace, Project, null, Today));
        Assert.False(File.Exists(FileOf(Today)));
    }

    [Fact]
    public void A_member_moves_from_running_to_written_and_a_written_text_stands()
    {
        var store = Store();
        Assert.True(State(store, "quality-lead", null, RoundMemberStates.NotStaffed));
        Assert.True(State(store, "quality-lead", "quality-lead-agt", RoundMemberStates.Running));
        Assert.True(State(store, "review-lead", "review-lead-agt", RoundMemberStates.Failed, "The host was not reachable."));
        Assert.True(State(store, "cost-controller", null, RoundMemberStates.NotStaffed, "ignored"));
        Assert.Equal([("cost-controller", "not-staffed", null), ("quality-lead", "running", null),
            ("review-lead", "failed", "The host was not reachable.")], States(store));

        Assert.Empty(Write(MorningRoundTextValidatorTests.Valid()));
        Assert.False(State(store, "quality-lead", "quality-lead-agt", RoundMemberStates.Failed, "Late."));
        Assert.False(State(store, "quality-lead", null, RoundMemberStates.NotStaffed));
        Assert.Equal("written", States(store)[1].State);

        // The same session may store its text again after a restart.
        Assert.Empty(Write(MorningRoundTextValidatorTests.Valid() with { Greeting = "Hello." }));
        Assert.Equal("Hello.", store.Read(Workspace, Project, Today, Today)!.Members[1].Text!.Greeting);
        Assert.Equal(3, States(store).Length);
    }

    [Fact]
    public void An_objection_is_added_to_a_text_and_ends_with_the_text_it_is_about()
    {
        var store = Store();
        var quality = MorningRoundTextValidatorTests.Valid() with { Objection = null };
        var release = quality with { InstanceId = "release-manager-agt", RoleId = "release-manager", OccurrenceKey = "round-2" };
        Assert.Empty(Write(quality));
        Assert.Empty(Write(release));
        var objection = MorningRoundTextValidatorTests.Valid().Objection! with { Text = "{f:deploy.version} has no proof." };
        IReadOnlyList<RoundTextRefusal> Object(RoundObjection? value) => store.WriteObjection(Workspace, Project, Today, quality.InstanceId, value,
            MorningRoundTextValidatorTests.Facts, Today);
        RoundTextV1 Stored(string role) => store.Read(Workspace, Project, Today, Today)!.Members.Single(member => member.RoleId == role).Text!;

        Assert.Equal(RoundTextRefusals.UnknownMember, Assert.Single(Object(objection with { ToInstanceId = "nobody" })).Code);
        Assert.Null(Stored("quality-lead").Objection);
        Assert.Empty(Object(objection));
        Assert.Equal("3.2", Assert.Single(Stored("quality-lead").Objection!.Facts).Value);
        Assert.Equal("{f:bugs.open} bugs are open.", Stored("quality-lead").Say);
        // An objection of the day counts, whatever a later run led to.
        store.WriteObjections(Workspace, Project, Today, new(RoundObjectionStates.None), Today);
        Assert.Equal(new(RoundObjectionStates.Raised), store.Read(Workspace, Project, Today, Today)!.Objections);

        // A new text of the author and a repeated write of the addressed one keep it; a new text of the addressed one ends it.
        Assert.Empty(Write(quality with { OccurrenceKey = "round-3" }));
        Assert.Empty(Write(release));
        Assert.NotNull(Stored("quality-lead").Objection);
        Assert.Empty(Write(release with { OccurrenceKey = "round-4" }));
        Assert.Null(Stored("quality-lead").Objection);
        Assert.Null(store.Read(Workspace, Project, Today, Today)!.Objections);

        store.WriteObjections(Workspace, Project, Today, new(RoundObjectionStates.Skipped, "over-limit"), Today);
        Assert.Equal(new(RoundObjectionStates.Skipped, "over-limit"), store.Read(Workspace, Project, Today, Today)!.Objections);
        Assert.Empty(Object(objection));
        Assert.Empty(Object(null));
        Assert.Null(Stored("quality-lead").Objection);
    }

    [Theory]
    [InlineData("quality-lead", "quality-lead-agt", "failed", " ")]
    [InlineData("quality-lead", null, "running", null)]
    [InlineData("quality-lead", "quality-lead-agt", "not-staffed", null)]
    [InlineData("quality-lead", "quality-lead-agt", "written", null)]
    [InlineData("quality-lead", "quality-lead-agt", "late", null)]
    [InlineData("", "quality-lead-agt", "running", null)]
    public void An_incomplete_state_is_refused(string role, string? instance, string state, string? reason)
        => Assert.Throws<ArgumentException>(() => State(Store(), role, instance, state, reason));

    [Fact]
    public void Rounds_are_kept_for_ninety_days_in_every_project()
    {
        var store = Store();
        Assert.True(store.WriteState(Workspace, "PROJ-002", Today, "quality-lead", null, RoundMemberStates.NotStaffed, null, Today));
        Assert.Empty(Write(MorningRoundTextValidatorTests.Valid()));
        var first = FileOf(Today);
        var other = Path.Combine(_root, ".metadata", "morning-rounds", Workspace, "PROJ-002", "2026-12-28.json");

        var last = Today.AddDays(89);
        _clock.Advance(TimeSpan.FromDays(89));
        Assert.True(State(store, "quality-lead", null, RoundMemberStates.NotStaffed, day: last));
        Assert.NotNull(store.Read(Workspace, Project, Today, last));
        Assert.Equal(last, store.Read(Workspace, Project, null, last)!.Date);

        // On day 90 the round is no longer served; its file goes once no time zone still has day 89.
        Assert.Null(store.Read(Workspace, Project, Today, last.AddDays(1)));
        Assert.True(File.Exists(first));
        _clock.Advance(TimeSpan.FromDays(2));
        Assert.True(State(store, "quality-lead", null, RoundMemberStates.NotStaffed, day: last.AddDays(2)));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(other));
        Assert.True(File.Exists(FileOf(last)));
    }

    [Fact]
    public void A_round_is_stored_only_for_a_day_that_is_kept()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => State(Store(), "quality-lead", null, "not-staffed", day: Today.AddDays(1), today: Today));
        Assert.Throws<ArgumentOutOfRangeException>(() => State(Store(), "quality-lead", null, "not-staffed", day: Today.AddDays(-90), today: Today));
        Assert.True(State(Store(), "quality-lead", null, "not-staffed", day: Today.AddDays(-89), today: Today));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{ "schemaVersion": 2, "members": [] }""")]
    [InlineData("null")]
    public void An_unreadable_round_is_reported_and_never_replaced(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(Today))!);
        File.WriteAllText(FileOf(Today), content);
        Assert.Throws<InvalidDataException>(() => Store().Read(Workspace, Project, null, Today));
        Assert.Throws<InvalidDataException>(() => Write(MorningRoundTextValidatorTests.Valid()));
        Assert.Equal(content, File.ReadAllText(FileOf(Today)));
    }

    [Fact]
    public void Members_that_finish_at_the_same_time_keep_all_entries()
    {
        var store = Store();
        Parallel.For(0, 12, index => State(store, "role-" + index, "member-" + index, RoundMemberStates.Running));
        Assert.Equal(12, States(store).Length);
    }

    [Fact]
    public void An_id_cannot_leave_the_folder()
        => Assert.Throws<ArgumentException>(() => Store().Read("..", Project, Today, Today));

    [Fact]
    public void The_session_answer_reads_with_missing_fields_and_is_then_refused()
    {
        var text = JsonSerializer.Deserialize<RoundTextV1>("""{ "greeting": "Hello.", "questions": null }""", JsonSerializerOptions.Web)!;
        Assert.Contains(RoundTextValidator.Check(text, []).Refusals, refusal => refusal is { Code: RoundTextRefusals.WrongCount, Field: "questions" });
    }

    private IReadOnlyList<RoundTextRefusal> Write(RoundTextV1 text)
        => Store().WriteText(Workspace, Project, text, MorningRoundTextValidatorTests.Facts, Today);

    private static bool State(MorningRoundStore store, string role, string? instance, string state, string? reason = null,
        DateOnly? day = null, DateOnly? today = null)
        => store.WriteState(Workspace, Project, day ?? Today, role, instance, state, reason, today ?? day ?? Today);

    private static (string Role, string State, string? Reason)[] States(MorningRoundStore store)
        => [.. store.Read(Workspace, Project, Today, Today)!.Members.Select(member => (member.RoleId, member.State, member.Reason))];

    private string FileOf(DateOnly date) => Path.Combine(_root, ".metadata", "morning-rounds", Workspace, Project, $"{date:yyyy-MM-dd}.json");

    private MorningRoundStore Store() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build(),
        NullLogger<MorningRoundStore>.Instance, _clock);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
