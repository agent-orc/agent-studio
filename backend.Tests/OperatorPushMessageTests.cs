using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5446: text, encryption, signature and schedule of a push message, without a host.</summary>
public sealed class OperatorPushMessageTests
{
    // clock-independent: every rule gets this time as an argument. 10:00 in Berlin.
    private static readonly DateTimeOffset At = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Encryption_returns_the_example_of_RFC_8291_Appendix_A()
    {
        // The key pair of the application server from the RFC text.
        var serverPublic = Base64Url.DecodeFromChars(
            "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var server = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Base64Url.DecodeFromChars("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"),
            Q = new() { X = serverPublic[1..33], Y = serverPublic[33..] },
        });

        var encrypted = WebPushEncryption.Encrypt(Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon"),
            "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4",
            "BTBZMqHH6r4Tts7J_aSIgg", server, Base64Url.DecodeFromChars("DGv6ra1nlYgDCS1FRnbzlw"));

        Assert.Equal("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A"
            + "_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN", Base64Url.EncodeToString(encrypted));
    }

    [Fact]
    public void The_token_names_the_push_service_and_is_signed_with_the_public_key()
    {
        var key = new VapidKey(VapidKey.CreatePrivateKey());
        var header = key.Authorization(new Uri("https://fcm.googleapis.com/fcm/send/abc"), At);
        Assert.StartsWith("vapid t=", header);
        Assert.EndsWith(", k=" + key.PublicKey, header);
        var parts = header["vapid t=".Length..header.IndexOf(',')].Split('.');

        Assert.Equal("ES256", (string?)Json(parts[0])["alg"]);
        var claims = Json(parts[1]);
        Assert.Equal("https://fcm.googleapis.com", (string?)claims["aud"]);
        Assert.InRange((long)claims["exp"]!, At.ToUnixTimeSeconds() + 1, At.AddHours(24).ToUnixTimeSeconds());

        var point = Base64Url.DecodeFromChars(key.PublicKey);
        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = point[1..33], Y = point[33..] },
        });
        Assert.True(verifier.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
            Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256));

        static JsonNode Json(string part) => JsonNode.Parse(Base64Url.DecodeFromChars(part))!;
    }

    [Fact]
    public void One_item_is_named_and_opens_its_own_address()
    {
        Assert.Equal(new PushMessage("A question waits for you", "Should both servers form one cluster?",
                "/#/m/decide/decision-card.opened%7CPROJ-1%7CALPHA-1%2F(a)'!*"),
            Compose(PushModes.Question, Question("decision-card.opened|PROJ-1|ALPHA-1/(a)'!*", "Should both servers form one cluster?")));
        Assert.Equal(new PushMessage("A card is stuck", "Restore the host", "/#/m/decide/s"),
            Compose(PushModes.Question, Stuck("s", "Restore the host")));

        var cut = Compose(PushModes.Question, Question("q", string.Join(' ', Enumerable.Repeat("question", 40)))).Body;
        Assert.InRange(cut.Length, 100, 120);
        Assert.EndsWith("…", cut);
    }

    [Fact]
    public void Several_items_are_counted()
    {
        Assert.Equal(new PushMessage("4 things wait for you", "3 questions, 1 stuck card", "/#/m/decide"),
            Compose(PushModes.Question, Question("a"), Question("b"), Question("c"), Stuck("d")));
        Assert.Equal("2 stuck cards", Compose(PushModes.Question, Stuck("a"), Stuck("b")).Body);
    }

    [Fact]
    public void Number_mode_names_no_item()
    {
        Assert.Equal(new PushMessage("Agent Studio", "1 question waits for you", "/#/m/decide"),
            Compose(PushModes.Number, Question("a", "A private title")));
        Assert.Equal("3 questions wait for you", Compose(PushModes.Number, Question("a"), Question("b"), Question("c")).Body);
        Assert.Equal("1 card is stuck", Compose(PushModes.Number, Stuck("a", "A private title")).Body);
        Assert.Equal("3 questions, 1 stuck card",
            Compose(PushModes.Number, Question("a"), Question("b"), Question("c"), Stuck("d")).Body);
    }

    [Fact]
    public void The_payload_has_the_format_of_the_Angular_service_worker()
        => Assert.Equal("""{"notification":{"title":"Agent Studio","body":"Messages reach this phone.","tag":"decide","data":{"onActionClick":{"default":{"operation":"navigateLastFocusedOrOpen","url":"/#/m/decide"}}}}}""",
            Encoding.UTF8.GetString(PushMessageComposer.Test.ToPayload()));

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/x", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/x", true)]
    [InlineData("https://web.push.apple.com/x", true)]
    [InlineData("https://api.push.apple.com/x", true)]
    [InlineData("https://db5p.notify.windows.com/w/?token=x", true)]
    [InlineData("https://push.apple.com/x", false)]
    [InlineData("https://notify.windows.com/x", false)]
    [InlineData("https://evilpush.apple.com/x", false)]
    [InlineData("https://user@fcm.googleapis.com/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData("//fcm.googleapis.com/x", false)]
    [InlineData(null, false)]
    public void Only_the_named_push_services_are_allowed(string? endpoint, bool allowed)
        => Assert.Equal(allowed, PushEndpointPolicy.Allows(endpoint));

    [Theory]
    [InlineData(20, 59, false)]
    [InlineData(21, 0, true)]
    [InlineData(3, 0, true)]
    [InlineData(5, 59, true)]
    [InlineData(6, 0, false)]
    public void The_quiet_time_follows_the_zone_of_the_phone_over_midnight(int utcHour, int minute, bool quiet)
    {
        var now = new DateTimeOffset(2026, 12, 27, utcHour, minute, 0, TimeSpan.Zero);
        Assert.Equal(quiet, PushQuietTime.Default.Covers(now, "Europe/Berlin"));
        Assert.False((PushQuietTime.Default with { Enabled = false }).Covers(now, "Europe/Berlin"));
    }

    [Fact]
    public void Finished_cards_start_no_message()
    {
        var (state, _) = PushSchedule.Next(new(), Waiting());
        var accept = Question("done") with { Group = DecisionBriefGroups.Accept };
        Assert.Empty(PushSchedule.Next(state, Waiting(accept)).Send);
    }

    [Fact]
    public void Dossier_questions_that_load_after_the_registration_are_not_new()
    {
        var old = Question("dossier|plan|a") with { SubjectKind = "dossier", Project = "alpha" };
        var (state, _) = PushSchedule.Next(new(), new([], 1, ["alpha"]));
        (state, var send) = PushSchedule.Next(state, Waiting(old));
        Assert.Empty(send);
        Assert.Equal("dossier|plan|b", Assert.Single(PushSchedule.Next(state,
            Waiting(old, old with { OccurrenceId = "dossier|plan|b" })).Send).OccurrenceId);
    }

    [Fact]
    public void An_item_that_is_missing_for_one_read_is_not_new_again()
    {
        var (state, _) = PushSchedule.Next(new(), Waiting(Question("a")));
        (state, _) = PushSchedule.Next(state, Waiting());
        Assert.Empty(PushSchedule.Next(state, Waiting(Question("a"))).Send);
    }

    [Fact]
    public void Known_ids_stay_bounded_and_keep_what_still_waits()
    {
        var closed = Enumerable.Range(0, PushSchedule.MaxKnown).Select(index => Question("closed-" + index)).ToArray();
        var (state, _) = PushSchedule.Next(new(), Waiting([Question("open"), .. closed]));
        var next = Question("next");
        state = PushSchedule.Delivered(state, [next], [Question("open"), next], At);
        Assert.Equal(PushSchedule.MaxKnown, state.Known!.Count);
        Assert.Contains("open", state.Known);
        Assert.Contains("next", state.Known);
        Assert.DoesNotContain("closed-0", state.Known);
    }

    [Theory]
    [InlineData(0, null, 1)]
    [InlineData(1, null, 5)]
    [InlineData(2, null, 15)]
    [InlineData(0, 8, 8)]
    [InlineData(1, 2, 5)]
    [InlineData(0, 90, 30)]
    public void A_retry_waits_for_its_step_or_a_longer_wish_of_the_push_service(int failed, int? asked, int minutes)
    {
        var state = PushSchedule.Failed(new() { Known = [], FailedAttempts = failed }, [Question("a")], At, retry: true,
            asked is { } value ? TimeSpan.FromMinutes(value) : null);
        Assert.Equal(At.AddMinutes(minutes), state.RetryAt);
    }

    [Fact]
    public void An_undelivered_item_waits_for_the_next_message()
    {
        var first = Question("a");
        var state = PushSchedule.Failed(new() { Known = [], FailedAttempts = 3 }, [first], At, retry: true, null);
        Assert.Empty(PushSchedule.Next(state, Waiting(first)).Send);
        Assert.Equal(["a", "b"], PushSchedule.Next(state, Waiting(first, Question("b"))).Send.Select(item => item.OccurrenceId));
    }

    private static PushMessage Compose(string mode, params DecisionBriefItem[] items) => PushMessageComposer.Compose(items, mode);

    private static WaitingDecisions Waiting(params DecisionBriefItem[] items) => new(items, 0, []);

    private static DecisionBriefItem Question(string id, string title = "Which path?")
        => new(id, "card", "ALPHA-1", DecisionBriefGroups.Questions, title, "", At.UtcDateTime);

    private static DecisionBriefItem Stuck(string id, string title = "Restore")
        => Question(id, title) with { Group = DecisionBriefGroups.Stuck };
}
