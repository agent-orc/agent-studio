using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: journal dates are inert fixture provenance.
public sealed class CodingSelectionContinuationTests
{
    [Theory]
    [InlineData("quota-cap", true)]
    [InlineData("model-capacity", true)]
    [InlineData("provider-rejection", true)]
    [InlineData("operator-preference", false)]
    [InlineData(null, false)]
    public void Local_recovery_requires_a_recorded_temporary_switch(string? cause, bool checkCard)
    {
        var folder = Path.Combine(Path.GetTempPath(), "fallback-" + Guid.NewGuid().ToString("N"));
        var card = new TaskInfo
        {
            FolderPath = folder, SessionName = "captured", CliType = "codex", Model = "chosen",
            PinMode = "preference", ModelExplicit = false,
        };
        var previous = new SessionEvent
        {
            Kind = "start", Ts = DateTime.UnixEpoch, Cli = "claude", Model = "substitute", ThinkingLevel = "high",
            CapturedSessionId = card.SessionName,
            RouteChange = cause is null ? null : CodingRoutePolicy.RouteChange(card with
            {
                PendingIntent = new PendingIntent { ModelFallback = new ModelFallbackInfo("chosen", "substitute", cause) },
            }, "claude", "substitute", "high", null),
        };
        var path = TaskPaths.SessionEventsLog(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(previous, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");
            AgentStudio.Cli.ModelSelectionCall Launch(TaskInfo task) =>
                CodingSelectionCalls.For(task, "project", 0, DateTime.UnixEpoch, null);
            var call = Launch(card);
            Assert.Equal(checkCard, call.CheckCardRoute);
            Assert.Equal("substitute", call.Request.Continuation?.SessionModel);
            var own = Launch(card with { CliType = "claude", Model = "substitute" });
            Assert.False(own.CheckCardRoute);
            Assert.Equal("substitute", own.Request.Continuation?.SessionModel);
            var hard = Launch(card with { PinMode = "hard" });
            Assert.Null(hard.Request.Continuation);
            Assert.Equal(SelectionPinMode.Hard, hard.Request.Pins.Mode);
            Assert.False(hard.CheckCardRoute);
            var edited = Launch(card with { NextRoundRouteSetAt = DateTime.UnixEpoch.AddDays(1), Model = "edited" });
            Assert.Null(edited.Request.Continuation);
            Assert.Equal("edited", edited.Request.Pins.Model);
            Assert.False(edited.CheckCardRoute);
            if (checkCard)
            {
                var resumed = previous with
                {
                    InputSessionId = previous.CapturedSessionId,
                    RouteChange = "claude / substitute / high. Used the previous session route.",
                };
                File.AppendAllText(path, JsonSerializer.Serialize(resumed,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");
                Assert.True(Launch(card).CheckCardRoute);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("preference", null, false)]
    [InlineData("preference", false, false)]
    [InlineData("preference", true, true)]
    [InlineData("hard", null, true)]
    [InlineData("hard", false, true)]
    public void Round_pin_applies_only_to_an_explicit_follow_up_or_a_hard_pinned_card(
        string pinMode, bool? useCardRoute, bool expected)
    {
        var card = new TaskInfo
        {
            PinMode = pinMode,
            PendingIntent = useCardRoute is null ? null : new PendingIntent { UseCardRoute = useCardRoute.Value },
        };
        Assert.Equal(expected, CodingRoutePolicy.HasHardPin(card));
    }

    [Theory]
    [InlineData(-1, "id", "codex", "sol", "high", false)]
    [InlineData(0, "id", "codex", "sol", "high", true)]
    [InlineData(1, null, "codex", "sol", "high", false)]
    [InlineData(1, " ", "codex", "sol", "high", false)]
    [InlineData(1, "id", null, "sol", "high", false)]
    [InlineData(1, "id", "claude", "sol", "high", false)]
    [InlineData(1, "id", "codex", null, "high", false)]
    [InlineData(1, "id", "codex", "other", "high", false)]
    [InlineData(1, "id", "codex", "sol", "medium", false)]
    [InlineData(1, "id", "codex", "sol", "high", true)]
    public void Capture_requires_a_valid_session_and_the_selected_route(int offset, string? id,
        string? cli, string? model, string? thinking, bool expected)
    {
        var card = new TaskInfo { CliType = "codex", Model = "sol", ThinkingLevel = "high",
            NextRoundRouteSetAt = DateTime.UnixEpoch };
        var at = DateTime.UnixEpoch.AddTicks(offset);
        Assert.Equal(expected, CodingRoutePolicy.CapturedOnRoute(card, at, id, cli, model, thinking));
        Assert.False(CodingRoutePolicy.CapturedOnRoute(card with { NextRoundRouteSetAt = null },
            at, id, cli, model, thinking));
    }

    [Fact]
    public void Unknown_provider_cannot_fulfil_a_Claude_choice_via_normalization()
    {
        var card = new TaskInfo { CliType = "claude", Model = "opus", NextRoundRouteSetAt = DateTime.UnixEpoch };
        Assert.False(CodingRoutePolicy.CapturedOnRoute(card, DateTime.UnixEpoch, "session", "remote-runner", "opus", null));
    }

    [Theory]
    [InlineData("hard", false, false, false, false, "chosen", false)]
    [InlineData("preference", true, false, false, false, "chosen", false)]
    [InlineData("preference", false, true, true, false, "fallback", false)]
    [InlineData("hard", false, true, true, false, "chosen", false)]
    [InlineData("preference", false, false, true, false, "chosen", false)]
    [InlineData("preference", false, false, false, true, "temporary", false)]
    [InlineData("preference", false, false, false, false, "temporary", true)]
    public void Selection_resolves_all_overrides_before_offering_the_session(
        string pin, bool explicitRound, bool rejection, bool awaiting, bool fresh, string model, bool continues)
    {
        var card = new TaskInfo
        {
            CliType = "codex", Model = "chosen", PinMode = pin, ModelExplicit = false,
            PreferenceModel = "temporary", PreferenceExpiresAt = DateTime.UnixEpoch.AddDays(1),
            PendingIntent = new PendingIntent
            {
                UseCardRoute = explicitRound,
                ModelFallback = rejection ? new ModelFallbackInfo("chosen", "fallback", "provider-rejection") : null,
            },
        };
        var last = new SelectionContinuation("claude", "earlier", "high");
        var request = CodingRoutePolicy.Request(card, "project", DateTime.UnixEpoch, last, awaiting, fresh);
        Assert.Equal(model, request.Pins.Model);
        Assert.Equal(continues ? last : null, request.Continuation);
        Assert.Equal(awaiting || rejection && pin != "hard", request.IsExplicitPin);
    }

    [Theory]
    [InlineData("provider-rejection", "refused the previous model")]
    [InlineData("model-capacity", "at capacity")]
    [InlineData("quota-cap", "reached its quota")]
    [InlineData("quota", "reached its quota")]
    [InlineData("reason from the operator", "reason from the operator")]
    public void Route_detail_reports_the_applied_switch(string code, string reason)
    {
        var card = new TaskInfo
        {
            CliType = "codex", Model = "requested", ThinkingLevel = "medium", ModelExplicit = false,
            PendingIntent = new PendingIntent { ModelFallback = new ModelFallbackInfo("requested", "actual", code) },
        };
        var detail = CodingRoutePolicy.RouteChange(card, "claude", "actual", "high", null);
        Assert.Contains("claude / actual / high", detail);
        Assert.Contains(reason, detail);
        Assert.Null(CodingRoutePolicy.RouteChange(card, "codex", "requested", "medium", null));
    }

    [Fact]
    public void A_torn_ledger_cannot_authorize_resume_even_after_a_matching_row()
    {
        var folder = Path.Combine(Path.GetTempPath(), "torn-ledger-" + Guid.NewGuid().ToString("N"));
        var card = new TaskInfo { FolderPath = folder, CliType = "codex", Model = "chosen",
            NextRoundRouteSetAt = DateTime.UnixEpoch };
        try
        {
            SessionContinuationLedgerStore.Append(folder, new SessionContinuationLedgerEntry(
                "chosen", "TST-1", "codex", "repo", "worktree", "branch", null, null, null, null,
                "session", "fresh-run", null, false, 0, null, null, null, null, null,
                DateTime.UnixEpoch, Model: card.Model));
            File.AppendAllText(Path.Combine(folder, SessionContinuationLedgerStore.LedgerFileName), "{");
            Assert.True(CodingSelectionCalls.AwaitingRoundSession(card));
            Assert.Null(CodingSelectionCalls.ContinuationFor(card));
            Assert.Null(CodingSelectionCalls.PreviousSession(card, folder));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Fallback_history_cannot_override_the_card_before_admission(bool isFallback, bool continues)
    {
        var card = new TaskInfo { CliType = "codex", Model = "chosen", ThinkingLevel = "high" };
        var last = new SelectionContinuation("claude", "earlier", "medium");
        var request = CodingRoutePolicy.Request(card, "project", DateTime.UnixEpoch, last,
            awaitingSession: false, startFresh: false, isFallback: isFallback);

        Assert.Equal((card.CliType, card.Model, card.ThinkingLevel),
            (request.Pins.CliType, request.Pins.Model, request.Pins.ThinkingLevel));
        Assert.Equal(continues ? last : null, request.Continuation);
    }

    [Theory]
    [InlineData(false, "codex", "other", "high", true)]
    [InlineData(true, "codex", "sibling", "high", true)]
    [InlineData(true, "CODEX", "sibling", "high", true)]
    [InlineData(true, "claude", "sibling", "high", false)]
    [InlineData(true, "codex", "primary", "high", false)]
    [InlineData(true, "codex", "sibling", "medium", false)]
    [InlineData(true, null, "sibling", "high", false)]
    [InlineData(true, "codex", null, "high", false)]
    public void Resume_checks_the_admitted_route_after_selection(bool fallback, string? provider,
        string? model, string? level, bool allowed)
    {
        var origin = new SessionRouteOrigin(new("codex", "primary", "high"), fallback);
        Assert.Equal(allowed, origin.MatchesFallback("codex", "sibling", "high", provider, model, level));
    }

    [Fact]
    public void Missing_route_data_cannot_confirm_a_fallback_match()
    {
        var origin = new SessionRouteOrigin(new("codex", "primary", null), true);
        Assert.False(origin.MatchesFallback(null, "sibling", null, null, "sibling", null));
        Assert.False(origin.MatchesFallback("codex", " ", null, "codex", " ", null));
        Assert.True(origin.MatchesFallback("codex", "sibling", null, "codex", "sibling", null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Admission_records_the_card_and_the_actual_fallback_decision(bool quota, bool pending)
    {
        var card = new TaskInfo
        {
            CliType = "codex", Model = "primary", ThinkingLevel = "high", ModelExplicit = false,
            PendingIntent = pending ? new PendingIntent
            {
                ModelFallback = new ModelFallbackInfo("primary", "sibling", "provider-rejection"),
            } : null,
        };
        var admission = new QuotaAdmissionPlan(quota
            ? QuotaAdmissionOutcome.LaunchFallback : QuotaAdmissionOutcome.LaunchPrimary,
            "codex", "sibling", "high", quota, "fixture", null, null);
        var origin = CodingRoutePolicy.Origin(card, admission);
        Assert.Equal(quota || pending, origin.IsFallback);
        Assert.Equal(new SelectionRoute("codex", "primary", "high"), origin.CardRoute);
        Assert.False(CodingRoutePolicy.Origin(card with { PinMode = "hard" }, null).IsFallback);
    }

    [Fact]
    public void An_operator_choice_or_a_hard_pin_supersedes_a_recorded_fallback()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var at = DateTime.UnixEpoch;
            var card = new TaskInfo { FolderPath = folder, CliType = "codex", Model = "primary",
                ThinkingLevel = "high", ModelExplicit = true };
            var fallback = new SessionContinuationLedgerEntry("one", "TST-1", "codex", "repo", "worktree",
                "branch", null, null, null, null, "session", "fresh-run", null, false, 0,
                null, null, null, null, null, at, Model: "sibling", ThinkingLevel: "high",
                RouteOrigin: new(new("codex", "primary", "high"), true));
            SessionContinuationLedgerStore.Append(folder, fallback);
            var chosen = card with { Model = "operator", NextRoundRouteSetAt = at.AddMinutes(1) };
            var next = CodingSelectionCalls.For(chosen, "project", 0, at.AddMinutes(2), null).Request;
            Assert.Equal("operator", next.Pins.Model);
            Assert.Null(next.Continuation);
            Assert.Null(CodingSelectionCalls.PreviousSession(chosen, folder, new("codex", "sibling", "high")));
            var pinned = CodingSelectionCalls.For(card with { PinMode = "hard" }, "project", 0, at, null).Request;
            Assert.Equal(SelectionPinMode.Hard, pinned.Pins.Mode);
            Assert.Equal("primary", pinned.Pins.Model);
            Assert.Null(pinned.Continuation);
            Assert.Null(CodingSelectionCalls.PreviousSession(card, folder, new("codex", "primary", "high")));
            Assert.Null(CodingSelectionCalls.PreviousSession(card, folder, new("codex", "sibling", "medium")));
            Assert.Equal(fallback, CodingSelectionCalls.PreviousSession(card, folder, new("codex", "sibling", "high")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Only_a_captured_session_on_the_chosen_route_releases_the_next_round_choice()
    {
        var folder = Path.Combine(Path.GetTempPath(), "round-choice-" + Guid.NewGuid().ToString("N"));
        var chosenAt = DateTime.UnixEpoch.AddDays(1);
        var card = new TaskInfo
        {
            FolderPath = folder, CliType = "codex", Model = "gpt-6.2-sol", ThinkingLevel = "high",
            NextRoundRouteSetAt = chosenAt, PreferenceModel = "old-preference", PreferenceExpiresAt = chosenAt.AddDays(1),
        };
        var session = new SessionContinuationLedgerEntry("earlier", "TST-1", "codex", "repo", "worktree",
            "branch", null, null, null, null, "session", "fresh-run", null, false, 0, null, null, null,
            null, null, chosenAt.AddMinutes(-1), Model: card.Model, ThinkingLevel: "high");
        SelectionRequest Launch(TaskInfo info) => CodingSelectionCalls.For(info, "project", 0, chosenAt, null).Request;
        try
        {
            SessionContinuationLedgerStore.Append(folder, session);
            Assert.Null(Launch(card).Continuation);
            Assert.Equal(card.Model, Launch(card).Pins.Model);
            Assert.Equal(card.Model, Launch(card with { NextRoundRouteSetAt = null }).Continuation?.SessionModel);
            var later = session with { RecordedAtUtc = chosenAt.AddHours(1) };
            Assert.Null(CodingSelectionCalls.PreviousSession(card, folder));
            SessionContinuationLedgerStore.Append(folder, later with { AttemptId = "empty", CapturedSessionId = null });
            Assert.Null(Launch(card).Continuation);
            var fallback = new ModelFallbackInfo(card.Model!, "claude-opus-5-6", "quota", "claude", "medium");
            var pending = card with { ModelExplicit = false, PendingIntent = new PendingIntent { ModelFallback = fallback } };
            var explicitChoice = Launch(pending with { ModelExplicit = true });
            Assert.Equal((card.CliType, card.Model, card.ThinkingLevel),
                (explicitChoice.Pins.CliType, explicitChoice.Pins.Model, explicitChoice.Pins.ThinkingLevel));
            Assert.Null(explicitChoice.Continuation);
            Assert.Equal(("claude", fallback.To, "medium"),
                (Launch(pending).Pins.CliType, Launch(pending).Pins.Model, Launch(pending).Pins.ThinkingLevel));
            Assert.Null(Launch(pending).Continuation);
            Assert.Contains("reached its quota", CodingRoutePolicy.RouteChange(pending, "claude",
                fallback.To, "medium", null));
            var pinnedFallback = Launch(pending with { PinMode = "hard" });
            Assert.Equal(SelectionPinMode.Hard, pinnedFallback.Pins.Mode);
            Assert.Equal(card.Model, pinnedFallback.Pins.Model);
            var refusal = pending with
            {
                PendingIntent = new PendingIntent { ModelFallback = fallback with { Reason = "provider-rejection" } },
            };
            Assert.Equal(fallback.To, Launch(refusal).Pins.Model);
            Assert.Contains("refused the previous model", CodingRoutePolicy.RouteChange(refusal, "claude",
                fallback.To, "medium", null));
            var switched = later with { AttemptId = "fallback", Provider = "claude", Model = fallback.To };
            SessionContinuationLedgerStore.Append(folder, switched);
            Assert.Null(Launch(card).Continuation);
            SessionContinuationLedgerStore.Append(folder, later with { AttemptId = "chosen" });
            Assert.Equal(new SelectionContinuation("codex", card.Model, "high"), Launch(card).Continuation);
            Assert.Equal("chosen", CodingSelectionCalls.PreviousSession(card, folder)?.AttemptId);
            Assert.Null(Launch(pending).Continuation);
            Assert.Equal(fallback.To, Launch(pending).Pins.Model);
            SessionContinuationLedgerStore.Append(folder, switched with { AttemptId = "later-fallback" });
            Assert.Equal(fallback.To, Launch(card).Continuation?.SessionModel);
            var pinned = Launch(card with { PinMode = "hard" });
            Assert.Null(pinned.Continuation);
            Assert.Equal(SelectionPinMode.Hard, pinned.Pins.Mode);
            Assert.Equal(card.Model, pinned.Pins.Model);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void Newer_local_capture_on_the_edited_route_supersedes_the_remote_session()
    {
        var folder = Path.Combine(Path.GetTempPath(), "edited-route-" + Guid.NewGuid().ToString("N"));
        var editedAt = DateTime.UnixEpoch.AddDays(1);
        var card = new TaskInfo
        {
            FolderPath = folder, SessionName = "local", CliType = "codex", Model = "gpt-6-sol",
            ThinkingLevel = "medium", NextRoundRouteSetAt = editedAt, PinMode = "preference", ModelExplicit = false,
        };
        try
        {
            SessionContinuationLedgerStore.Append(folder, new SessionContinuationLedgerEntry(
                "earlier", "TST-1", "claude", "repo", "worktree", "branch", null, null, null, null,
                "remote", "fresh-run", null, false, 0, null, null, null, null, null,
                editedAt.AddMinutes(-1), Model: "claude-sonnet-5", ThinkingLevel: "high", FallbackReason: "quota-cap"));
            var path = TaskPaths.SessionEventsLog(folder);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new SessionEvent
            {
                Ts = editedAt.AddMinutes(1), Cli = card.CliType, Model = card.Model,
                ThinkingLevel = card.ThinkingLevel, CapturedSessionId = card.SessionName,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");

            var call = CodingSelectionCalls.For(card, "project", 0, editedAt.AddMinutes(2), null);
            Assert.Equal(new SelectionContinuation("codex", card.Model, "medium"), call.Request.Continuation);
            Assert.False(call.CheckCardRoute);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Local_follow_up_only_offers_an_unpinned_primary_session(bool hardPin, bool fallback)
    {
        var folder = Path.Combine(Path.GetTempPath(), "session-routing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(TaskPaths.SessionEventsLog(folder))!);
        try
        {
            File.WriteAllText(TaskPaths.SessionEventsLog(folder), JsonSerializer.Serialize(new SessionEvent
            {
                Ts = DateTime.UnixEpoch, Cli = "codex", Model = "gpt-6-sol", ThinkingLevel = "medium",
                CapturedSessionId = "fixture-session",
                RouteOrigin = fallback ? new(new("claude", "claude-sonnet-5", "high"), true) : null,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");
            var info = new TaskInfo { FolderPath = folder, SessionName = "fixture-session", ModelExplicit = false,
                CliType = "claude", Model = "claude-sonnet-5", ThinkingLevel = "high",
                PinMode = hardPin ? "hard" : "preference" };
            var continuation = CodingSelectionCalls.ContinuationFor(info);
            Assert.Null(CodingSelectionCalls.ContinuationFor(info with { NextRoundRouteSetAt = DateTime.UnixEpoch.AddDays(1) }));
            var edited = info with { NextRoundRouteSetAt = DateTime.UnixEpoch, CliType = "codex",
                Model = "gpt-6-sol", ThinkingLevel = "high" };
            Assert.True(CodingSelectionCalls.AwaitingRoundSession(edited));
            Assert.Equal(fallback, CodingSelectionCalls.AwaitingRoundSession(edited with { ThinkingLevel = "medium" }));
            if (hardPin || fallback) Assert.Null(continuation);
            else
            {
                Assert.Equal("codex", continuation?.SessionCli);
                Assert.Equal("gpt-6-sol", continuation?.SessionModel);
                Assert.Equal("medium", continuation?.SessionThinkingLevel);
            }
        }
        finally { Directory.Delete(folder, true); }
    }
}
