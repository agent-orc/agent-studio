using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ExecutionOutcomeAdapterTests
{
    [Fact]
    public void Skill_budget_failure_blocks_delivery_without_rewriting_provider_output()
    {
        var facts = new ExecutionRawFacts("attempt", ExecutionAttemptKind.Coding,
            StdOut: "[[TASK_DONE]]", ExitCode: 0, SkillDeliveryFailure: RunSkillSelection.Overflow);

        var decision = ExecutionOutcomeAdapter.Classify(facts);

        Assert.Equal(ExecutionOutcomeKind.ExplicitAgentBlocker, decision.Outcome);
        Assert.Equal(RunSkillSelection.Overflow, decision.Detail);
        Assert.Equal("[[TASK_DONE]]", decision.RawFacts.StdOut);
    }

    [Theory]
    [InlineData(ExecutionAttemptKind.Coding, true, ExecutionOutcomeKind.ExplicitAgentBlocker)]
    [InlineData(ExecutionAttemptKind.Coding, false, ExecutionOutcomeKind.SuccessfulCompletion)]
    [InlineData(ExecutionAttemptKind.Review, true, null)]
    public void Workflow_delivery_fact_is_optional_and_coding_owned(
        ExecutionAttemptKind kind, bool blocked, ExecutionOutcomeKind? expected)
    {
        const string reason = "Workflow delivery blocked for .github/workflows/ci.yml. Owner step required.";
        var facts = new ExecutionRawFacts("attempt", kind, StdOut: "[[TASK_DONE]]", ExitCode: 0,
            WorkflowDeliveryFailure: blocked ? reason : null);
        var wire = System.Text.Json.JsonSerializer.Serialize(facts);
        var restored = System.Text.Json.JsonSerializer.Deserialize<ExecutionRawFacts>(wire)!;
        var decision = ExecutionOutcomeAdapter.Classify(restored);
        Assert.Equal(blocked ? reason : null, restored.WorkflowDeliveryFailure);
        Assert.Equal(expected ?? ExecutionOutcomeAdapter.Classify(facts with { WorkflowDeliveryFailure = null }).Outcome, decision.Outcome);
        if (kind == ExecutionAttemptKind.Coding && blocked)
            Assert.Equal(reason, decision.Detail);
    }

    [Theory]
    [InlineData(true, ExecutionOutcomeKind.ProviderSignInExpired)]
    [InlineData(false, ExecutionOutcomeKind.InvalidSession)]
    public void Claude_expired_oauth_takes_precedence_over_invalid_session_only_before_a_turn(
        bool beforeTurn, ExecutionOutcomeKind expected)
    {
        const string refusal = """{"type":"result","subtype":"error_during_execution","is_error":true,"error":"authentication_failed","result":"Failed to authenticate: OAuth session expired and could not be refreshed","num_turns":1,"duration_ms":273}""";
        var stdout = beforeTurn ? refusal : "{\"type\":\"assistant\"}\n" + refusal;
        var decision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            "attempt", ExecutionAttemptKind.Coding, ExitCode: 1, StdOut: stdout,
            ProviderTerminalEvent: refusal, SessionState: ExecutionSessionState.Invalid, EffectiveCliType: "claude"));
        Assert.Equal(expected, decision.Outcome);
        if (!beforeTurn) return;
        Assert.Equal(ExecutionRecoveryAction.WaitForCapabilityRecovery, decision.RecoveryAction);
        Assert.False(decision.ConsumesCompletionBudget);
        Assert.False(decision.ConsumesCodingReworkBudget);
    }


    private const string CodexUnsupportedParameter = """
        {"type":"error","message":"{ \"type\": \"error\", \"error\": { \"type\": \"invalid_request_error\", \"code\": \"unsupported_parameter\", \"message\": \"The access_programs parameter is not enabled for this organization.\", \"param\": \"access_programs.cyber\" }, \"status\": 400 }"}
        {"type":"turn.failed","error":{"type":"error","error":{"type":"invalid_request_error","code":"unsupported_parameter","message":"The access_programs parameter is not enabled for this organization.","param":"access_programs.cyber"},"status":400}}
        """;

    public static TheoryData<string, ExecutionRawFacts, ExecutionOutcomeKind, ExecutionRecoveryAction> ReplayCases => new()
    {
        {
            "AGT-2070 CLI crash",
            Coding(ExitCode: -1, StdErr: "provider process terminated unexpectedly"),
            ExecutionOutcomeKind.CliCrash,
            ExecutionRecoveryAction.StartFreshAttemptFromSalvage
        },
        {
            "AGT-2148 provider completion without sentinel",
            Coding(
                ProviderTerminalEvent: """{"type":"turn.completed"}""",
                FinalAssistantOutput: "Implemented the requested change and verified the tests.",
                ExitCode: 0,
                DurableOutputState: DurableOutputState.Acknowledged),
            ExecutionOutcomeKind.SuccessfulCompletion,
            ExecutionRecoveryAction.TerminateHonestly
        },
        {
            "auth 401",
            Coding(ExitCode: 1, StdErr: "HTTP 401 Missing bearer or basic authentication"),
            ExecutionOutcomeKind.AuthenticationFailure,
            ExecutionRecoveryAction.WaitForCapabilityRecovery
        },
        {
            "quota",
            Coding(ExitCode: 1, StdErr: "429 quota exceeded"),
            ExecutionOutcomeKind.QuotaExceeded,
            ExecutionRecoveryAction.WaitForCapabilityRecovery
        },
        {
            "invalid model configuration",
            Coding(ExitCode: 1, StdErr: "invalid model configuration: model does not exist"),
            ExecutionOutcomeKind.InvalidModelOrConfiguration,
            ExecutionRecoveryAction.WaitForCapabilityRecovery
        },
        {
            "launch failure",
            Coding(ExitCode: -1, StdErr: "No such executable", LaunchFailed: true),
            ExecutionOutcomeKind.LaunchFailure,
            ExecutionRecoveryAction.WaitForCapabilityRecovery
        },
        {
            "timeout",
            Coding(TimedOut: true),
            ExecutionOutcomeKind.Timeout,
            ExecutionRecoveryAction.StartFreshAttemptFromSalvage
        },
        {
            "OOM",
            Coding(ExitCode: 137, OomKilled: true),
            ExecutionOutcomeKind.OutOfMemory,
            ExecutionRecoveryAction.StartFreshAttemptFromSalvage
        },
        {
            "lease loss",
            Coding(LeaseLost: true),
            ExecutionOutcomeKind.LeaseLoss,
            ExecutionRecoveryAction.TerminateHonestly
        },
        {
            "operator drain",
            Coding(HostShutdown: true),
            ExecutionOutcomeKind.HostShutdown,
            ExecutionRecoveryAction.StartFreshAttemptFromSalvage
        },
        {
            "explicit operator cancellation",
            Coding(OperatorCancelled: true),
            ExecutionOutcomeKind.OperatorCancellation,
            ExecutionRecoveryAction.TerminateHonestly
        },
        {
            "process signal",
            Coding(ExitCode: 139, Signal: 11),
            ExecutionOutcomeKind.CliCrash,
            ExecutionRecoveryAction.StartFreshAttemptFromSalvage
        },
        {
            "process signal with misleading quota output",
            Coding(ExitCode: 143, Signal: 15, StdErr: "usage limit reached; resets at 2026-09-19T12:40:00Z"),
            ExecutionOutcomeKind.CliCrash,
            ExecutionRecoveryAction.StartFreshAttemptFromSalvage
        },
        {
            "lost transport after publish",
            Coding(
                TransportState: ExecutionTransportState.Lost,
                DurableOutputState: DurableOutputState.Published),
            ExecutionOutcomeKind.TransportLoss,
            ExecutionRecoveryAction.RetryHandoff
        },
        {
            "explicit blocker",
            Coding(FinalAssistantOutput: "[[TASK_BLOCKED:missing signing credential]]", ExitCode: 0),
            ExecutionOutcomeKind.ExplicitAgentBlocker,
            ExecutionRecoveryAction.AskForHumanInput
        },
        {
            "exit zero without terminal marker",
            Coding(FinalAssistantOutput: "I changed several files.", ExitCode: 0),
            ExecutionOutcomeKind.ProtocolInconclusive,
            ExecutionRecoveryAction.AskForHumanInput
        },
    };

    [Theory]
    [MemberData(nameof(ReplayCases))]
    public void Incident_replays_produce_typed_outcome_and_recovery(
        string fixture,
        ExecutionRawFacts facts,
        ExecutionOutcomeKind expectedOutcome,
        ExecutionRecoveryAction expectedRecovery)
    {
        Assert.False(string.IsNullOrWhiteSpace(fixture));
        var result = ExecutionOutcomeAdapter.Classify(facts);

        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedRecovery, result.RecoveryAction);
        Assert.Equal(ExecutionOutcomeAdapter.Version, result.ClassifierVersion);
        Assert.False(result.ConsumesProductDefectBudget);
        Assert.False(result.ConsumesCompletionBudget);
        Assert.False(result.ConsumesCodingReworkBudget);
    }

    [Fact]
    public void Clean_done_completion_is_not_reclassified_by_diagnostic_text_mentions()
    {
        // Live incident 25.07.: agent CLIs narrate over stderr; a successful
        // TASK_DONE run that merely *discussed* OOM handling was classified
        // OutOfMemory. Regex-based infrastructure matches must not override an
        // exit-0 run with an explicit DONE sentinel.
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 0,
            FinalAssistantOutput: "Hardened the lease path for out of memory kills.\n\n[[TASK_DONE]]",
            StdErr: "considering: cannot allocate memory scenarios; quota exceeded paths; invalid session recovery"));

        Assert.Equal(ExecutionOutcomeKind.SuccessfulCompletion, result.Outcome);
    }

    [Fact]
    public void Real_oom_kill_still_wins_even_with_done_sentinel()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 0,
            FinalAssistantOutput: "[[TASK_DONE]]",
            OomKilled: true));

        Assert.Equal(ExecutionOutcomeKind.OutOfMemory, result.Outcome);
    }

    [Fact]
    public void Blocked_completion_is_not_reclassified_as_infra()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 0,
            FinalAssistantOutput: "[[TASK_BLOCKED:deck-panel-v1-decision-missing]]",
            StdErr: "Narrative covered out of memory, 401 unauthorized, 429 quota exceeded, "
                    + "invalid session recovery, and invalid model configuration."));

        Assert.Equal(ExecutionOutcomeKind.ExplicitAgentBlocker, result.Outcome);
        Assert.Equal(ExecutionRecoveryAction.AskForHumanInput, result.RecoveryAction);
        Assert.False(result.IsInfrastructureOutcome);
    }

    [Fact]
    public void Real_oom_kill_still_wins_even_with_blocked_sentinel()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 0,
            FinalAssistantOutput: "[[TASK_BLOCKED:deck-panel-v1-decision-missing]]",
            OomKilled: true));

        Assert.Equal(ExecutionOutcomeKind.OutOfMemory, result.Outcome);
        Assert.True(result.IsInfrastructureOutcome);
    }

    [Fact]
    public void Blocked_completion_carries_reason_slug_as_detail()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 0,
            FinalAssistantOutput: "[[TASK_BLOCKED:deck-panel-v1-decision-missing]]"));

        Assert.Equal(ExecutionOutcomeKind.ExplicitAgentBlocker, result.Outcome);
        Assert.Equal("deck-panel-v1-decision-missing", result.Detail);
    }

    [Fact]
    public void Same_session_resume_is_bounded_once_then_falls_back_once_then_stops()
    {
        var first = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 1,
            SessionState: ExecutionSessionState.Resumable,
            SessionId: "session-1",
            SameSessionResumeAttempts: 0));
        var fallback = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 1,
            SessionState: ExecutionSessionState.Invalid,
            SessionId: "session-1",
            SameSessionResumeAttempts: 1,
            FreshSalvageAttempts: 0));
        var exhausted = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 1,
            SessionState: ExecutionSessionState.Invalid,
            SessionId: "session-1",
            SameSessionResumeAttempts: 1,
            FreshSalvageAttempts: 1));

        Assert.Equal(ExecutionRecoveryAction.ResumeSameSession, first.RecoveryAction);
        Assert.Equal(ExecutionRecoveryAction.StartFreshAttemptFromSalvage, fallback.RecoveryAction);
        Assert.Equal(ExecutionRecoveryAction.TerminateHonestly, exhausted.RecoveryAction);
    }

    [Fact]
    public void Provider_rejected_session_never_retries_the_same_invalid_session()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: """{"type":"turn.failed","error":"thread not found"}""",
            StdErr: "thread cannot be resumed",
            ExitCode: 1,
            SessionState: ExecutionSessionState.Resumable,
            SessionId: "session-gone",
            DurableOutputState: DurableOutputState.Published,
            DurableOutputReference: "refs/heads/runner/test/AGT-2185"));

        Assert.Equal(ExecutionOutcomeKind.InvalidSession, result.Outcome);
        Assert.Equal(ExecutionRecoveryAction.StartFreshAttemptFromSalvage, result.RecoveryAction);
    }

    [Fact]
    public void Host_local_workspace_is_not_misreported_as_durable_salvage()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 1,
            DurableOutputState: DurableOutputState.LocalOnly,
            DurableOutputReference: "/runner/worktrees/AGT-2185"));

        Assert.Equal(ExecutionOutcomeKind.CliCrash, result.Outcome);
        Assert.Equal(ExecutionRecoveryAction.TerminateHonestly, result.RecoveryAction);
    }

    [Fact]
    public void Review_infrastructure_retry_stays_on_the_same_immutable_subject_and_never_invokes_coding()
    {
        var facts = new ExecutionRawFacts(
            "review-42",
            ExecutionAttemptKind.Review,
            ExitCode: 1,
            StdErr: "CLI process crashed",
            ReviewSubject: new ImmutableReviewSubject("repo-7", ResultSha: new string('a', 40)));

        var result = ExecutionOutcomeAdapter.Classify(facts);

        Assert.Equal(ExecutionOutcomeKind.CliCrash, result.Outcome);
        Assert.Equal(ExecutionRecoveryAction.RetryReviewAttemptOnSameSubject, result.RecoveryAction);
        Assert.False(result.InvokesCodingModel);
        Assert.Equal(new string('a', 40), result.RawFacts.ReviewSubject!.ResultSha);
    }

    [Fact]
    public void Review_retry_without_an_immutable_subject_fails_closed()
    {
        var result = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            "review-43",
            ExecutionAttemptKind.Review,
            ExitCode: 1,
            StdErr: "CLI process crashed"));

        Assert.Equal(ExecutionRecoveryAction.AskForHumanInput, result.RecoveryAction);
        Assert.False(result.InvokesCodingModel);
    }

    [Fact]
    public void Review_retry_rejects_a_moving_or_non_content_addressed_subject()
    {
        var result = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            "review-44",
            ExecutionAttemptKind.Review,
            ExitCode: 1,
            StdErr: "CLI process crashed",
            ReviewSubject: new ImmutableReviewSubject("repo-7", ResultSha: "main")));

        Assert.Equal(ExecutionRecoveryAction.AskForHumanInput, result.RecoveryAction);
        Assert.False(result.InvokesCodingModel);
    }

    [Fact]
    public void Retry_handoff_never_invokes_the_coding_model()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            TransportState: ExecutionTransportState.Lost,
            DurableOutputState: DurableOutputState.Published));

        Assert.Equal(ExecutionRecoveryAction.RetryHandoff, result.RecoveryAction);
        Assert.False(result.InvokesCodingModel);
    }

    [Fact]
    public void Divergent_salvage_recovery_uses_the_exact_local_result_sha()
    {
        var decision = ExecutionOutcomeAdapter.Classify(Coding(ExitCode: 1));
        var localResult = new string('b', 40);
        var canonicalRemote = new string('a', 40);
        var durable = RemoteTaskRunner.WithDurableOutput(
            decision,
            new WorktreeTeardownResult(
                true,
                "runner/agent-runner-01/AGT-2185",
                canonicalRemote,
                "https://example.invalid/branch",
                ResultSha: localResult,
                Reconciliation: new SalvageReconciliationResult(
                    "divergent",
                    "runner/agent-runner-01/AGT-2185",
                    canonicalRemote,
                    localResult,
                    "salvage/AGT-2185",
                    localResult,
                    "runner/agent-runner-01/AGT-2185",
                    canonicalRemote)));

        Assert.Equal(localResult, durable.RawFacts.DurableOutputReference);
        Assert.Equal(DurableOutputState.Acknowledged, durable.RawFacts.DurableOutputState);
        Assert.Equal(ExecutionRecoveryAction.StartFreshAttemptFromSalvage, durable.RecoveryAction);
    }

    [Fact]
    public void Provider_jsonl_extraction_preserves_final_prose_terminal_event_and_session()
    {
        var evidence = ProviderOutputEvidenceExtractor.Extract("""
            {"type":"thread.started","thread_id":"thread-9"}
            {"type":"item.completed","item":{"type":"agent_message","text":"Raw semantic review prose"}}
            {"type":"turn.completed","usage":{"input_tokens":12}}
            """);

        Assert.Equal("thread-9", evidence.SessionId);
        Assert.Equal("Raw semantic review prose", evidence.FinalAssistantOutput);
        Assert.Contains("turn.completed", evidence.TerminalEvent);
        Assert.True(evidence.ProviderReportedCompletion);
    }

    [Fact]
    public void Missing_sentinel_is_an_incident_only_with_exact_registered_repo_proof()
    {
        var baseSha = new string('0', 40);
        var commit = new string('a', 40);
        var verified = new WorktreeTeardownResult(
            true,
            "runner/agent-runner-01/AGT-2220",
            commit,
            "https://example.invalid/branch",
            ResultSha: commit,
            DeliveryProof: new RemoteDeliveryProof(
                "https://example.invalid/project.git",
                "refs/heads/runner/agent-runner-01/AGT-2220",
                commit));
        var missingSentinel = new RunOutcome(
            RunOutcomeKind.Unknown,
            "The provider completed without a terminal sentinel.");
        var inconclusive = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 0,
            FinalAssistantOutput: "Work was committed."));

        var incident = RemoteTaskRunner.MissingSentinelIncidentFor(
            missingSentinel,
            inconclusive,
            verified,
            baseSha,
            "agent-runner-01");

        Assert.NotNull(incident);
        Assert.Contains(MissingSentinelIncidentPolicy.GateKey, incident!.GateItem);
        Assert.Contains(commit, incident.Reason);
        Assert.Contains($"refs/heads/runner/agent-runner-01/AGT-2220@{commit}", incident.GateItem);
        Assert.Contains("agent-runner-01", incident.GateItem);

        Assert.Null(RemoteTaskRunner.MissingSentinelIncidentFor(
            missingSentinel,
            inconclusive,
            verified with { DeliveryProof = null },
            baseSha,
            "agent-runner-01"));
        Assert.Null(RemoteTaskRunner.MissingSentinelIncidentFor(
            missingSentinel,
            inconclusive,
            verified with
            {
                ResultSha = baseSha,
                DeliveryProof = verified.DeliveryProof! with { CommitSha = baseSha },
            },
            baseSha,
            "agent-runner-01"));
        Assert.Null(RemoteTaskRunner.MissingSentinelIncidentFor(
            missingSentinel,
            inconclusive,
            verified with
            {
                DeliveryProof = verified.DeliveryProof! with { CommitSha = new string('b', 40) },
            },
            baseSha,
            "agent-runner-01"));
        Assert.Null(RemoteTaskRunner.MissingSentinelIncidentFor(
            new RunOutcome(RunOutcomeKind.Done, "Sentinel present."),
            ExecutionOutcomeAdapter.Classify(Coding(
                ExitCode: 0,
                FinalAssistantOutput: "[[TASK_DONE]]")),
            verified,
            baseSha,
            "agent-runner-01"));
    }

    [Fact]
    public void Turn_failed_with_unchanged_secured_work_reports_failure_instead_of_a_sentinel_incident()
    {
        var baseSha = new string('a', 40);
        const string message = "Selected model is at capacity. Please try a different model.";
        var transcript =
            $"{{\"type\":\"error\",\"message\":\"{message}\"}}\n" +
            $"{{\"type\":\"turn.failed\",\"error\":{{\"message\":\"{message}\"}}}}";
        var provider = ProviderOutputEvidenceExtractor.Extract(transcript);
        var decision = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: provider.TerminalEvent,
            FinalAssistantOutput: provider.FinalAssistantOutput,
            StdOut: transcript,
            ExitCode: 1));
        var teardown = new WorktreeTeardownResult(
            true,
            "runner/agent-runner-01/AGT-2692",
            baseSha,
            "https://example.invalid/branch",
            ResultSha: baseSha,
            DeliveryProof: new RemoteDeliveryProof(
                "https://example.invalid/project.git",
                "refs/heads/runner/agent-runner-01/AGT-2692",
                baseSha));

        Assert.Equal(ExecutionOutcomeKind.TransientModelCapacity, decision.Outcome);
        Assert.Equal(message, provider.FailureMessage);
        var failedAttempt = RemoteTaskRunner.BuildRunOutcome(
            decision,
            provider,
            SentinelScanner.Scan(transcript),
            message);
        Assert.Equal(RunOutcomeKind.TransientFailure, failedAttempt.Kind);
        Assert.Equal(message, failedAttempt.Reason);
        Assert.Null(RemoteTaskRunner.MissingSentinelIncidentFor(
            failedAttempt,
            decision,
            teardown,
            baseSha,
            "agent-runner-01"));
        var changedSha = new string('b', 40);
        Assert.Null(RemoteTaskRunner.MissingSentinelIncidentFor(
            failedAttempt,
            decision,
            teardown with
            {
                ResultSha = changedSha,
                DeliveryProof = teardown.DeliveryProof! with { CommitSha = changedSha },
            },
            baseSha,
            "agent-runner-01"));
    }

    [Fact]
    public void Capacity_retries_same_session_then_success_is_a_normal_completion()
    {
        const string failure = "Selected model is at capacity. Please try a different model.";
        var failedTurn = Coding(
            ProviderTerminalEvent: $"{{\"type\":\"turn.failed\",\"error\":{{\"message\":\"{failure}\"}}}}",
            ExitCode: 1,
            SessionState: ExecutionSessionState.Resumable,
            SessionId: "thread-capacity");

        for (var retry = 0; retry < ExecutionOutcomeAdapter.MaxModelCapacityRetryAttempts; retry++)
        {
            var decision = ExecutionOutcomeAdapter.Classify(failedTurn with
            {
                ModelCapacityRetryAttempts = retry,
            });
            Assert.Equal(ExecutionOutcomeKind.TransientModelCapacity, decision.Outcome);
            Assert.Equal(ExecutionRecoveryAction.ResumeSameSession, decision.RecoveryAction);
            Assert.Equal(new[] { 30d, 120d, 300d }[retry],
                ModelCapacityRetryPolicy.DelayForRetry(retry + 1).TotalSeconds);
        }

        var success = ExecutionOutcomeAdapter.Classify(failedTurn with
        {
            ProviderTerminalEvent = "{\"type\":\"turn.completed\"}",
            FinalAssistantOutput = "[[TASK_DONE]]",
            StdErr = null,
            ExitCode = 0,
            DurableOutputState = DurableOutputState.Acknowledged,
            ModelCapacityRetryAttempts = 3,
        });
        Assert.Equal(ExecutionOutcomeKind.SuccessfulCompletion, success.Outcome);
        Assert.Equal(ExecutionRecoveryAction.TerminateHonestly, success.RecoveryAction);
    }

    [Fact]
    public void Exhausted_capacity_retries_requeue_with_salvage_without_quota_recovery()
    {
        var decision = ExecutionOutcomeAdapter.Classify(Coding(
            ExitCode: 1,
            StdErr: "Selected model is at capacity. Please try a different model.",
            SessionState: ExecutionSessionState.Resumable,
            SessionId: "thread-capacity") with
        {
            ModelCapacityRetryAttempts = ExecutionOutcomeAdapter.MaxModelCapacityRetryAttempts,
        });

        Assert.Equal(ExecutionOutcomeKind.TransientModelCapacity, decision.Outcome);
        Assert.Equal(ExecutionRecoveryAction.StartFreshAttemptFromSalvage, decision.RecoveryAction);
        Assert.False(decision.ConsumesProductDefectBudget);
        var outcome = RemoteTaskRunner.BuildRunOutcome(decision,
            new ProviderOutputEvidence(null, null, "thread-capacity", false, true,
                "Selected model is at capacity. Please try a different model."),
            new RunOutcome(RunOutcomeKind.Unknown, null), null);
        Assert.Equal(RunOutcomeKind.TransientFailure, outcome.Kind);
        Assert.Equal("2-ready", outcome.TargetState);
    }

    [Fact]
    public void Claude_error_result_is_provider_failure_not_successful_completion()
    {
        const string terminal = """
            {"type":"result","subtype":"error_max_turns","is_error":true,"result":"Maximum turns reached","session_id":"claude-9"}
            """;
        var evidence = ProviderOutputEvidenceExtractor.Extract(terminal);
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: evidence.TerminalEvent,
            FinalAssistantOutput: evidence.FinalAssistantOutput,
            ExitCode: 0,
            SessionState: ExecutionSessionState.Resumable,
            SessionId: evidence.SessionId));

        Assert.False(evidence.ProviderReportedCompletion);
        Assert.True(evidence.ProviderReportedFailure);
        Assert.Equal("Maximum turns reached", evidence.FinalAssistantOutput);
        Assert.Equal(ExecutionOutcomeKind.CliCrash, result.Outcome);
        Assert.Equal(ExecutionRecoveryAction.ResumeSameSession, result.RecoveryAction);
    }

    [Fact]
    public void Successful_provider_terminal_is_not_overridden_by_failure_words_in_final_prose()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: """{"type":"turn.completed"}""",
            FinalAssistantOutput: "The earlier 401 and quota failure are fixed.",
            ExitCode: 0,
            DurableOutputState: DurableOutputState.Acknowledged));

        Assert.Equal(ExecutionOutcomeKind.SuccessfulCompletion, result.Outcome);
        Assert.Equal("The earlier 401 and quota failure are fixed.", result.RawFacts.FinalAssistantOutput);
    }

    [Fact]
    public void Apply_patch_verification_failure_is_a_cli_tool_failure_not_authentication()
    {
        const string error = "ERROR codex_core::tools::router: error=apply_patch verification failed: "
            + "Failed to find context 'public sealed class V1ReviewExecutorRegistry' in "
            + "/home/agent/runner-work/PROJ-002/worktrees/AGT-2694/backend/Features/Runner/V1ReviewPlaneEndpoints.cs";

        var result = ExecutionOutcomeAdapter.Classify(Coding(ExitCode: 1, StdErr: error));

        Assert.Equal(ExecutionOutcomeKind.CliCrash, result.Outcome);
        Assert.NotEqual(ExecutionRecoveryAction.WaitForCapabilityRecovery, result.RecoveryAction);
    }

    [Fact]
    public void Codex_unsupported_parameter_4xx_is_a_safe_provider_request_rejection()
    {
        var provider = ProviderOutputEvidenceExtractor.Extract(CodexUnsupportedParameter);
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: provider.TerminalEvent,
            StdOut: CodexUnsupportedParameter,
            ExitCode: 1,
            DurableOutputState: DurableOutputState.LocalOnly,
            DurableOutputReference: null,
            EffectiveCliType: "codex",
            EffectiveModel: "gpt-6-astra",
            EffectiveThinkingLevel: "high"));

        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, result.Outcome);
        Assert.Equal("unsupported_parameter", result.ProviderRejection!.Code);
        Assert.Equal("access_programs.cyber", result.ProviderRejection.Parameter);
        Assert.Equal("The access_programs parameter is not enabled for this organization.", result.ProviderRejection.Message);
        Assert.Equal(400, result.ProviderRejection.HttpStatus);
        Assert.Equal("gpt-6-astra", result.RawFacts.EffectiveModel);
        Assert.Null(result.RawFacts.ProviderTerminalEvent);
        Assert.Null(result.RawFacts.StdOut);
        Assert.Null(result.RawFacts.StdErr);
        Assert.Equal(ExecutionRecoveryAction.AskForHumanInput, result.RecoveryAction);
    }

    [Fact]
    public void Claude_style_feature_not_enabled_403_is_a_provider_request_rejection()
    {
        const string frame = """
            {"type":"result","subtype":"error_during_execution","is_error":true,"status":403,"error":{"type":"permission_error","code":"feature_not_enabled","param":"computer_use","message":"The computer use feature is not enabled for this organization."}}
            """;

        var result = ExecutionOutcomeAdapter.Classify(Coding(
            StdErr: frame,
            ExitCode: 1,
            EffectiveCliType: "claude",
            EffectiveModel: "claude-opus-5"));

        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, result.Outcome);
        Assert.Equal("feature_not_enabled", result.ProviderRejection!.Code);
        Assert.Equal("computer_use", result.ProviderRejection.Parameter);
        Assert.Equal(403, result.ProviderRejection.HttpStatus);
    }

    [Fact]
    public void Provider_failure_without_a_structured_4xx_refusal_stays_a_cli_crash()
    {
        const string frame = """{"type":"turn.failed","error":{"message":"worker terminated unexpectedly"}}""";

        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: frame,
            ExitCode: 1,
            EffectiveModel: "gpt-6-astra"));

        Assert.Equal(ExecutionOutcomeKind.CliCrash, result.Outcome);
        Assert.Null(result.ProviderRejection);
    }

    [Fact]
    public void Claude_unrecognized_model_marker_with_Haiku_usage_is_rejection_not_success()
    {
        const string stdout = """
            {"type":"result","subtype":"success","is_error":false,"result":"ok [[TASK_DONE]]","modelUsage":{"claude-haiku-4-5-20251001":{"inputTokens":10,"outputTokens":2}}}
            """;
        const string stderr = """
            [claude-code:unrecognized_model] {"model":"claude-opus-5-5","query_source":"sdk"}
            """;
        var provider = ProviderOutputEvidenceExtractor.Extract(stdout);

        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: provider.TerminalEvent,
            FinalAssistantOutput: provider.FinalAssistantOutput,
            StdOut: stdout,
            StdErr: stderr,
            ExitCode: 0,
            EffectiveCliType: "claude",
            EffectiveModel: "claude-opus-5-5",
            ObservedModels: provider.ObservedModels));

        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, result.Outcome);
        Assert.Equal("unrecognized_model", result.ProviderRejection!.Code);
        Assert.NotEqual(ExecutionOutcomeKind.SuccessfulCompletion, result.Outcome);
    }

    [Fact]
    public void Observed_model_mismatch_is_provider_rejection_even_without_marker()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: """{"type":"result","subtype":"success"}""",
            FinalAssistantOutput: "ok [[TASK_DONE]]",
            ExitCode: 0,
            EffectiveCliType: "claude",
            EffectiveModel: "claude-opus-5-5",
            ObservedModels: ["claude-haiku-4-5-20251001"]));

        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, result.Outcome);
        Assert.Equal("model_mismatch", result.ProviderRejection!.Code);
        Assert.Equal("claude-opus-5-5", result.ModelMismatch!.PinnedModel);
        Assert.Equal(["claude-haiku-4-5-20251001"], result.ModelMismatch.ObservedModels);
    }

    [Fact]
    public void Pinned_model_used_next_to_a_side_model_is_success_and_keeps_both_models_as_evidence()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: """{"type":"result","subtype":"success"}""",
            FinalAssistantOutput: "ok [[TASK_DONE]]",
            ExitCode: 0,
            EffectiveCliType: "claude",
            EffectiveModel: "claude-opus-5-5",
            ObservedModels: ["claude-opus-5-5-20260925", "claude-haiku-4-5-20251001"]));

        Assert.Equal(ExecutionOutcomeKind.SuccessfulCompletion, result.Outcome);
        Assert.Null(result.ModelMismatch);
        Assert.Null(result.ProviderRejection);
        Assert.Equal(["claude-opus-5-5-20260925", "claude-haiku-4-5-20251001"], result.RawFacts.ObservedModels);
    }

    [Fact]
    public void Several_models_none_of_them_pinned_is_still_a_mismatch()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: """{"type":"result","subtype":"success"}""",
            FinalAssistantOutput: "ok [[TASK_DONE]]",
            ExitCode: 0,
            EffectiveCliType: "claude",
            EffectiveModel: "claude-opus-5-5",
            ObservedModels: ["claude-sonnet-5-5", "claude-haiku-4-5-20251001"]));

        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, result.Outcome);
        Assert.Equal("model_mismatch", result.ProviderRejection!.Code);
        Assert.Equal(["claude-sonnet-5-5", "claude-haiku-4-5-20251001"], result.ModelMismatch!.ObservedModels);
    }

    [Theory]
    [InlineData("claude-opus-5.5", "claude-opus-5-5")]
    [InlineData("claude-opus-5-5", "claude-opus-5-5-20260925")]
    [InlineData("claude-opus-4.8", "claude-opus-4-8")]
    [InlineData("claude-haiku-4.5", "claude-haiku-4-5-20251001")]
    public void Registry_alias_and_canonical_observation_are_equivalent(
        string pinned,
        string observed)
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: """{"type":"result","subtype":"success"}""",
            FinalAssistantOutput: "ok [[TASK_DONE]]",
            ExitCode: 0,
            EffectiveCliType: "claude",
            EffectiveModel: pinned,
            ObservedModels: [observed]));

        Assert.Equal(ExecutionOutcomeKind.SuccessfulCompletion, result.Outcome);
        Assert.Null(result.ModelMismatch);
        Assert.Null(result.ProviderRejection);
    }

    [Fact]
    public void Durable_salvage_changes_provider_rejection_recovery_without_restoring_raw_provider_output()
    {
        var provider = ProviderOutputEvidenceExtractor.Extract(CodexUnsupportedParameter);
        var classified = ExecutionOutcomeAdapter.Classify(Coding(
            ProviderTerminalEvent: provider.TerminalEvent,
            ExitCode: 1,
            DurableOutputState: DurableOutputState.LocalOnly,
            DurableOutputReference: "/local/worktree"));

        var durable = ExecutionOutcomeAdapter.WithUpdatedFacts(classified, classified.RawFacts with
        {
            DurableOutputState = DurableOutputState.Published,
            DurableOutputReference = "refs/heads/agent-studio/salvage/AGT-2806",
        });

        Assert.Equal(ExecutionOutcomeKind.ProviderRejectedRequest, durable.Outcome);
        Assert.Equal(ExecutionRecoveryAction.StartFreshAttemptFromSalvage, durable.RecoveryAction);
        Assert.Null(durable.RawFacts.ProviderTerminalEvent);
        Assert.Equal("unsupported_parameter", durable.ProviderRejection!.Code);
    }

    [Fact]
    public void Prompt_echo_sentinel_does_not_override_a_distinct_final_assistant_output()
    {
        var result = ExecutionOutcomeAdapter.Classify(Coding(
            FinalAssistantOutput: "I could not reach a supported terminal conclusion.",
            StdOut: "Prompt contract example: [[TASK_DONE]]",
            ExitCode: 0));

        Assert.Equal(ExecutionOutcomeKind.ProtocolInconclusive, result.Outcome);
        Assert.Equal(ExecutionRecoveryAction.AskForHumanInput, result.RecoveryAction);
    }

    private static ExecutionRawFacts Coding(
        string? ProviderTerminalEvent = null,
        string? FinalAssistantOutput = null,
        string? StdOut = null,
        string? StdErr = null,
        int? ExitCode = null,
        int? Signal = null,
        bool LaunchFailed = false,
        bool TimedOut = false,
        bool OomKilled = false,
        bool OperatorCancelled = false,
        bool HostShutdown = false,
        bool LeaseLost = false,
        ExecutionTransportState TransportState = ExecutionTransportState.Connected,
        ExecutionSessionState SessionState = ExecutionSessionState.Unsupported,
        string? SessionId = null,
        DurableOutputState DurableOutputState = DurableOutputState.Published,
        string? DurableOutputReference = "refs/heads/runner/test/AGT-2185",
        int SameSessionResumeAttempts = 0,
        int FreshSalvageAttempts = 0,
        string? EffectiveCliType = null,
        string? EffectiveModel = null,
        string? EffectiveThinkingLevel = null,
        IReadOnlyList<string>? ObservedModels = null)
        => new(
            "run-1",
            ExecutionAttemptKind.Coding,
            ProviderTerminalEvent,
            FinalAssistantOutput,
            StdOut,
            StdErr,
            ExitCode,
            Signal,
            LaunchFailed,
            TimedOut,
            OomKilled,
            OperatorCancelled,
            HostShutdown,
            LeaseLost,
            TransportState,
            SessionState,
            SessionId,
            DurableOutputState,
            DurableOutputReference,
            SameSessionResumeAttempts,
            FreshSalvageAttempts,
            ReviewSubject: null,
            EffectiveCliType,
            EffectiveModel,
            EffectiveThinkingLevel,
            ObservedModels);
}
