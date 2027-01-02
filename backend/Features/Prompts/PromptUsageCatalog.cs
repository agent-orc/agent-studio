namespace AgentStudio.Prompts;

/// <summary>
/// One recorded consumer of a runtime prompt template: the class that renders
/// it and the member that does so, plus a one-line purpose. This is the
/// "usage-ref" half of the prompt registry - it answers "which step / service
/// actually fills this template's slots" so an operator editing an override can
/// see the blast radius before they save.
/// </summary>
public sealed record PromptUsageRef(string Component, string Member, string Purpose);

/// <summary>
/// Static map from template name to the code sites that render it. Hand-curated
/// (a runtime reflection scan can't see which string literal a service passes
/// to <see cref="RuntimePromptService.Render"/>), so a newly wired template with
/// no entry here simply shows "no recorded usage" - the coverage surface, not
/// this map, is responsible for flagging gaps.
/// </summary>
internal static class PromptUsageCatalog
{
    private static readonly IReadOnlyList<PromptUsageRef> None = Array.Empty<PromptUsageRef>();

    // A class/member can remain in source while no registered runtime path can
    // reach it. Keep those audited exceptions distinct from the consumer map.
    private static readonly Dictionary<string, string> Unreachable =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["recurring-output-pattern-review.md"] =
                "The recorded RecurringOutputPatternService consumer has no DI registration, endpoint, hosted service, or scheduled runner. The prompt is unreachable.",
        };

    private static readonly Dictionary<string, IReadOnlyList<PromptUsageRef>> Map =
        new(StringComparer.OrdinalIgnoreCase)
    {
        ["prod-promotion-verdict.md"] = new[]
        {
            new PromptUsageRef("ReleaseVerdictRunner", "ReadAsync", "Requests a read-only verdict on an exact production promotion candidate."),
        },
        ["beta-release-verdict.md"] = new[]
        {
            new PromptUsageRef("ReleaseVerdictRunner", "ReadAsync", "Asks the release manager whether the ready Beta version of a project goes to Master."),
        },
        ["runner-fresh-start.md"] = new[]
        {
            new PromptUsageRef("RunPlanner", "PickTemplate", "Selected when a task starts from scratch."),
            new PromptUsageRef("ProjectRunner", "RenderRunPrompt", "Rendered as the CORE agent's opening prompt."),
        },
        ["runner-resume-interrupted.md"] = new[]
        {
            new PromptUsageRef("RunPlanner", "PickTemplate", "Selected to resume a run interrupted mid-flight."),
        },
        ["runner-resume-restart.md"] = new[]
        {
            new PromptUsageRef("RunPlanner", "PickTemplate", "Selected to resume a task by restarting the CLI session."),
        },
        ["runner-recovery-continuation.md"] = new[]
        {
            new PromptUsageRef("RunPlanner", "BuildRecoveryPlan", "Continues a task across a crash-recovery boundary."),
        },
        ["runner-reissue-change.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildReissuePlan", "Legacy unversioned reissue prompt retained for override compatibility."),
        },
        ["runner-reissue-control-v1.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildReissuePlan", "Control arm for the finding-first reissue prompt experiment."),
        },
        ["runner-reissue-treatment-v1.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildReissuePlan", "Structured treatment arm for the finding-first reissue prompt experiment."),
        },
        ["card-short-version.md"] = new[]
        {
            new PromptUsageRef("SummaryGenerationService", "GenerateShortVersionAsync", "Writes the plain-language introduction to an open card."),
        },
        ["card-short-brief.md"] = new[]
        {
            new PromptUsageRef("SummaryGenerationService", "GenerateShortBriefAsync", "Writes the short form of a brief for the Brief tab."),
        },
        ["morning-round-voice.md"] = new[]
        {
            new PromptUsageRef("VoiceSessionService", "StartAsync", "Instructs the voice conversation of the Owner with one team member."),
        },
        ["phone-voice.md"] = new[]
        {
            new PromptUsageRef("VoiceSessionService", "StartAsync", "Instructs a voice conversation that starts on a page of the phone view."),
        },
        ["summary-protocol.md"] = new[]
        {
            new PromptUsageRef("SummaryGenerationService", "Generate", "Produces the run summary and the closing evidence assessment."),
        },
        ["commit-message.md"] = new[]
        {
            new PromptUsageRef("GitService", "GenerateCommitMessage", "Drafts the commit message for the change set."),
        },
        ["mode-framing-readonly.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Read-only framing injected via {{mode_framing}}."),
        },
        ["mode-framing-research.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Research HTML-deliverable contract injected via {{mode_framing}}."),
        },
        ["mode-framing-concept.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Docs-only Dossier framing injected for concept mode."),
        },
        ["mode-framing-approval.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Post-delivery approval framing injected for concept and coding modes."),
        },
        ["mode-framing-verification-scope.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Coding-mode verification scope and public contract checklist injected via {{mode_framing}}."),
        },
        ["mode-framing-picture-pairs.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Before and after pictures and results/picture-pairs.json of a coding run that changes the interface."),
        },
        ["documentation-impact-severity.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Shared severity rules injected into the author checklist via {{documentation_impact_severity}}."),
            new PromptUsageRef("AspectRunnerService", "BuildAspectPrompt", "Shared severity rules injected into the documentation-impact aspect via {{documentation_impact_severity}}."),
        },
        ["code-quality-checklist.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Checks to apply before coding delivery."),
            new PromptUsageRef("AspectRunnerService", "BuildAspectPrompt", "Shared severity and evidence criteria injected via {{code_quality_checklist}}."),
        },
        ["mode-framing-dossier-maintenance.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "RenderPrompt", "Append-only Dossier delivery contract injected for referenced cards."),
            new PromptUsageRef("RuntimePromptService", "RenderDossierMaintenanceFraming", "Fills the stable card key and resolved Dossier targets."),
        },
        ["mode-framing-web.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Web-access framing injected via {{mode_framing}}."),
        },
        ["mode-framing-web-readonly.md"] = new[]
        {
            new PromptUsageRef("RuntimePromptService", "RenderModeFraming", "Tool limits of a research run with web access, injected via {{mode_framing}}."),
        },
        ["code-review-step.md"] = new[]
        {
            new PromptUsageRef("CodeReviewStepService", "BuildPrompt", "Automated code-review pass over the diff."),
        },
        ["code-review-grade.md"] = new[]
        {
            new PromptUsageRef("CodeReviewStepService", "BuildGradePrompt", "Grades the change set A/B/C/D."),
        },
        ["review-aspect-code-quality.md"] = new[]
        {
            new PromptUsageRef("AspectRunnerService", "RenderAspectPrompt", "Code-quality review aspect."),
        },
        ["review-aspect-deep-review.md"] = new[]
        {
            new PromptUsageRef("RemoteReviewPlanBuilder", "Build", "Engine-decided deep review of a delivery."),
        },
        ["review-aspect-requirement-fit.md"] = new[]
        {
            new PromptUsageRef("AspectRunnerService", "RenderAspectPrompt", "Requirement-fit review aspect."),
        },
        ["review-aspect-concept-fit.md"] = new[]
        {
            new PromptUsageRef("RemoteReviewPlanBuilder", "Build", "Concept Dossier fit against prompt.md."),
        },
        ["review-aspect-documentation-fit.md"] = new[]
        {
            new PromptUsageRef("RemoteReviewPlanBuilder", "Build", "Low-effort documentation-fit review of a confirmed documentation-only delivery."),
        },
        ["review-aspect-tests-and-evidence.md"] = new[]
        {
            new PromptUsageRef("AspectRunnerService", "RenderAspectPrompt", "Tests-and-evidence review aspect."),
        },
        ["review-aspect-visual-review.md"] = new[]
        {
            new PromptUsageRef("AspectRunnerService", "RenderAspectPrompt", "Screenshot-backed visual review aspect."),
        },
        ["review-aspect-documentation-impact.md"] = new[]
        {
            new PromptUsageRef("AspectRunnerService", "RenderAspectPrompt", "Documentation-impact review aspect."),
        },
        ["review-aspect-cross-card-consistency.md"] = new[]
        {
            new PromptUsageRef("ReviewPackagePlanBuilder", "Build", "Cross-card consistency of a Dossier wave package."),
        },
        ["review-package-aspect.md"] = new[]
        {
            new PromptUsageRef("ReviewPackagePlanBuilder", "Build", "Package-tier aspect frame with per-member verdicts."),
        },
        ["post-abort-review.md"] = new[]
        {
            new PromptUsageRef("PostAbortReviewStepService", "BuildPrompt", "Verdict step after a non-clean run end."),
        },
        ["visual-qa-review.md"] = new[]
        {
            new PromptUsageRef("VisualQaService", "BuildPrompt", "Multimodal clear-defect verdict before the UI human gate."),
        },
        ["orchestrator-review-decision.md"] = new[]
        {
            new PromptUsageRef("ReviewDecisionOrchestrator", "BuildPrompt", "Primary auto-review verdict prompt."),
        },
        ["orchestrator-review-decision-fallback.md"] = new[]
        {
            new PromptUsageRef("ReviewDecisionOrchestrator", "BuildPrompt", "Resilience fallback when the primary template fails to render."),
        },
        ["orchestrator-reissue-followup.md"] = new[]
        {
            new PromptUsageRef("ReviewDecisionOrchestrator", "BuildReissueFollowUp", "Follow-up sent back to a reissued task."),
        },
        ["orchestrator-no-completion-signal.md"] = new[]
        {
            new PromptUsageRef("ReviewDecisionOrchestrator", "BuildNoCompletionSignalPrompt", "Decision when a run ends without a terminal sentinel."),
        },
        ["adr-code-drift.md"] = new[]
        {
            new PromptUsageRef("DriftPostStepRunner", "BuildAdrDriftPrompt", "ADR-vs-code drift report."),
            new PromptUsageRef("DriftReportEndpoints", "MapDriftReportEndpoints", "On-demand ADR-vs-code drift report."),
        },
        ["software-architecture-drift.md"] = new[]
        {
            new PromptUsageRef("DriftPostStepRunner", "BuildArchitectureDriftPrompt", "Software-architecture drift report."),
            new PromptUsageRef("DriftReportEndpoints", "MapDriftReportEndpoints", "On-demand architecture drift report."),
        },
        ["docs-marketing-drift.md"] = new[]
        {
            new PromptUsageRef("DriftPostStepRunner", "BuildDocsDriftPrompt", "Docs/marketing-vs-behavior drift report."),
            new PromptUsageRef("DriftReportEndpoints", "MapDriftReportEndpoints", "On-demand docs drift report."),
        },
        ["spec-task-job-drift.md"] = new[]
        {
            new PromptUsageRef("DriftPostStepRunner", "BuildSpecDriftPrompt", "Spec-vs-tasks drift report."),
            new PromptUsageRef("DriftReportEndpoints", "MapDriftReportEndpoints", "On-demand spec drift report."),
        },
        ["steering-docs-summary-and-drift.md"] = new[]
        {
            new PromptUsageRef("AnalysisReportEndpoints", "MapAnalysisReportEndpoints", "Steering-docs summary and drift report."),
        },
        ["roadmap-alignment-review.md"] = new[]
        {
            new PromptUsageRef("RoadmapAlignmentReviewService", "BuildPrompt", "Compares the task queue against the roadmap."),
            new PromptUsageRef("AnalysisReportEndpoints", "MapAnalysisReportEndpoints", "Roadmap-alignment report endpoint."),
        },
        ["recurring-output-pattern-review.md"] = new[]
        {
            new PromptUsageRef("RecurringOutputPatternService", "BuildPrompt", "Scans recent agent outputs for recurring patterns."),
        },
        ["supervisor-soft-reasoning.md"] = new[]
        {
            new PromptUsageRef("SoftReasoningHostedService", "BuildPrompt", "Layer-2 soft-reasoning second opinion."),
        },
        ["title-generate.md"] = new[]
        {
            new PromptUsageRef("TitleGenerationService", "Generate", "Generates a concise task title."),
        },
        ["prompt-enhance.md"] = new[]
        {
            new PromptUsageRef("PromptEnhancementService", "Enhance", "Expands a raw task prompt before queueing."),
        },
        ["proposal-feedback-refine.md"] = new[]
        {
            new PromptUsageRef("ProjectProposalDraftingService", "RefineFeedbackAsync", "Refines free-form proposal feedback before drafting."),
        },
        ["proposal-draft-generate.md"] = new[]
        {
            new PromptUsageRef("ProjectProposalDraftingService", "GenerateAsync", "Generates a structured project proposal draft."),
        },
        ["brief-check.md"] = new[]
        {
            new PromptUsageRef("BriefCheckRunner", "CheckAsync", "Checks a card summary and brief against the card-writing guide checklist before Ready."),
        },
        ["card-steward.md"] = new[]
        {
            new PromptUsageRef("CardStewardCheck", "RenderPrompt", "Checks a Ready card for conflicts with the owner's decisions or project rules."),
        },
        ["card-steward-hold.md"] = new[]
        {
            new PromptUsageRef("CardStewardCheck", "RenderPrompt", "Reviews a brief-check hold in Shadow."),
        },
        ["chronicler-story.md"] = new[]
        {
            new PromptUsageRef("Chronicler", "ProposeAsync", "Writes the story of a milestone proposal from a release, an approved concept or a reached goal."),
        },
        ["chronicler-milestone-decision.md"] = new[]
        {
            new PromptUsageRef("Chronicler", "VerdictAsync", "Lets the team lead confirm or reject a milestone the Chronicler proposed."),
        },
        ["hiring-shadow.md"] = new[]
        {
            new PromptUsageRef("HiringShadow", "Prompt", "Limits a hired team member in probation Shadow to proposals and suppressed effects."),
        },
        ["hiring-trial.md"] = new[]
        {
            new PromptUsageRef("HiringTrials", "RenderPrompt", "Asks a hiring candidate for one sample status report as the optional trial task."),
        },
        [AgentStudio.Tasks.AcceptanceVerdictRunner.PromptTemplate] = new[]
        {
            new PromptUsageRef("AcceptanceVerdictRunner", "ReadAsync", "Asks a team member for an independent held-card acceptance verdict."),
        },
        [AgentStudio.Review.DesignVerdictRunner.PromptTemplate] = new[]
        {
            new PromptUsageRef("DesignVerdictRunner", "RenderPrompt", "Asks a team member for a verdict on visual review concerns or design rule changes."),
        },
        [AgentStudio.TeamMembers.DesignWalkSession.PromptTemplate] = new[]
        {
            new PromptUsageRef("DesignWalkSession", "Prompt", "Asks the Design lead to compare weekly product captures with the design references."),
        },
        [AgentStudio.TeamMembers.ChangeComparisonService.JudgeTemplate] = new[]
        {
            new PromptUsageRef("ChangeComparisonService", "CompareAsync", "Scores the two results of a change comparison without identifying their versions."),
        },
        ["task-spawner-relevance.md"] = new[]
        {
            new PromptUsageRef("TaskSpawnerPostStepRunner", "BuildPrompt", "Decides whether a completed change should spawn a related task."),
        },
        ["failure-intervention-classifier.md"] = new[]
        {
            new PromptUsageRef("FailureInterventionService", "ClassifyAmbiguousAsync", "Classifies an ambiguous pipeline failure using the project's economy route."),
        },

        // --- Templates introduced by the T3a inline-migration ---
        ["code-pattern-drift-review.md"] = new[]
        {
            new PromptUsageRef("CodePatternDriftAnalysisService", "BuildLlmPrompt", "Reviews code-pattern drift hits."),
        },
        ["code-pattern-drift-canonical-sites.md"] = new[]
        {
            new PromptUsageRef("CodePatternDriftAnalysisService", "BuildLlmPrompt", "Canonical-sites sub-block of the drift review."),
        },
        ["global-orchestrator-boot.md"] = new[]
        {
            new PromptUsageRef("GlobalOrchestratorBootstrap", "BuildBootPrompt", "Global orchestrator boot prompt."),
        },
        ["global-orchestrator-self-mod-note.md"] = new[]
        {
            new PromptUsageRef("GlobalOrchestratorBootstrap", "BuildWatchedProjectsBlock", "Self-modification warning for the tool's own checkout."),
        },
        ["global-orchestrator-task-snapshot.md"] = new[]
        {
            new PromptUsageRef("GlobalOrchestratorBootstrap", "BuildTaskSnapshotBlock", "Watched-task snapshot block in the boot prompt."),
        },
        ["orchestrator-conflict-resolution.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildConflictResolutionPrompt", "Orchestrator-owned merge-conflict resolver."),
        },
        ["orchestrator-project-boot.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildOrchestratorBootPrompt", "Per-project orchestrator boot prompt."),
        },
        ["orchestrator-decision-resume.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildOrchestratorResumePrompt", "Resume-session auto-decision prompt."),
        },
        ["orchestrator-decision-attachments-resume.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildOrchestratorResumePrompt", "Attachments sub-block of the resume decision."),
        },
        ["orchestrator-decision-oneshot.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildOrchestratorPrompt", "One-shot auto-decision prompt."),
        },
        ["orchestrator-decision-attachments-oneshot.md"] = new[]
        {
            new PromptUsageRef("ProjectRunner", "BuildOrchestratorPrompt", "Attachments sub-block of the one-shot decision."),
        },
        ["wiki-search-expand.md"] = new[]
        {
            new PromptUsageRef("WikiSearchService", "TryExpandAsync", "Semantic query expansion for the wiki search (fail-open layer)."),
        },
        ["watcher-analysis.md"] = new[]
        {
            new PromptUsageRef("WatcherAnalysisService", "BuildPrompt", "Bounded strong-model analysis for a Contradiction or Drift watcher case."),
        },
    };

    public static IReadOnlyList<PromptUsageRef> For(string name) =>
        Map.TryGetValue(name, out var refs) ? refs : None;

    public static bool TryGetUnreachableReason(string name, out string reason) =>
        Unreachable.TryGetValue(name, out reason!);
}
