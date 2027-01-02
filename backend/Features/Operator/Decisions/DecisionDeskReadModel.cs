using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal sealed partial class DecisionDeskReadModel(
    OperatorAttentionReadModel attention,
    ProjectRegistry projects,
    TaskScannerService scanner,
    ProjectDocsService docs,
    AttemptAuthorityService attempts,
    TaskTransitionService transitions,
    AcceptanceReadinessService readiness,
    TaskIntegrationStatusService integration,
    DeliveryClaimSweep claims,
    AcceptanceHintReader reviews,
    TimelineLog timeline,
    BatchIsolationGuard isolation,
    OperatorDecisionLog decisionLog,
    DecisionDeskPersonSteps personSteps,
    DecisionDeskGapTransfer gaps,
    TimeProvider clock,
    PostMergeRunStore postMergeRuns,
    GitCardFactReader gitFacts,
    SubAppReviews subApps)
{
    public async Task<DecisionDeskDetail?> Read(HttpContext context, DecisionDeskQuery query, CancellationToken ct)
    {
        var detail = await ReadCurrent(context, query, null, ct);
        if (detail is null || !query.IsBrief) return detail;
        var card = query.SubjectKind == "card" && ResolveProject(detail.Project) is { } project
            ? scanner.FindJob(detail.SubjectKey, project.StorageLocation) : null;
        return DecisionDeskLimits.Brief(detail, card);
    }

    /// <summary>The occurrence types whose detail is read with the card as its subject.</summary>
    internal static bool IsCardDecision(string type) => type is OperatorDecisionTypes.HumanReviewReady
        or OperatorDecisionTypes.EscalationOpened or OperatorDecisionTypes.DecisionCardOpened or OperatorDecisionTypes.PushBlocked;

    internal bool CanRead(AccessViewer viewer, ProjectRecord project) => Allows(viewer, project.Id, IamPermissions.ProjectRead);

    private async Task<DecisionDeskDetail?> ReadCurrent(HttpContext context, DecisionDeskQuery query,
        IReadOnlyList<OperatorAttentionItem>? open, CancellationToken ct)
    {
        if (personSteps.UsesStandalone)
        {
            if (query.Project is not null || query.SubjectKind != "attention" || query.SubjectKey != query.OccurrenceId)
                return null;
            var host = (open ?? personSteps.StandaloneAttention(context).Items)
                .FirstOrDefault(item => item.Id == query.OccurrenceId);
            var step = host is null ? null : await personSteps.ReadStandaloneHost(context, host.Id, ct);
            return step is null ? null : ReadAttention(host!, null, context, step);
        }

        if (query.SubjectKind == SubAppReviews.Subject)
            return subApps.Detail(context, query);

        var project = ResolveProject(query.Project);
        if (query.Project is not null && (project is null || !Allows(context, project.Id, IamPermissions.ProjectRead)))
            return null;

        if (query.SubjectKind == "dossier")
            return project is null ? null : ReadDossier(context, query, project);

        var item = (open ?? (await attention.Read(context, ct)).Items).FirstOrDefault(item => item.Id == query.OccurrenceId
            && (project is null ? item.Project is null : ResolveProject(item.Project)?.Id == project.Id));
        if (!Allows(context, project?.Id, IamPermissions.ProjectRead)) return null;
        if (item is null)
            return project is not null && query.SubjectKind == "card"
                ? ReadSettledNative(context, query, project) : null;

        if (query.SubjectKind == "attention")
            return query.SubjectKey == item.Id ? ReadAttention(item, project, context) : null;
        if (project is null || item.CardKey is null
            || !string.Equals(query.SubjectKey, item.CardKey, StringComparison.OrdinalIgnoreCase)) return null;

        var card = scanner.FindJob(item.CardKey, project.StorageLocation);
        if (card is null || card.Fixture || card.State == TaskStates.Archive) return null;
        var revision = DecisionDeskBrief.ReadOptional(() => OperatorCoordinationStore.Revision(card.FolderPath));
        if (revision is null) return null;
        if (item.Type == OperatorDecisionTypes.DecisionCardOpened && card.State == TaskStates.Completed)
            return ReadSettledNative(context, query, project);
        if (item.Type is OperatorDecisionTypes.HumanReviewReady or OperatorDecisionTypes.EscalationOpened
            or OperatorDecisionTypes.DecisionCardOpened)
        {
            // The publisher can still hold the previous occurrence within its
            // sweep interval. A same-lane re-entry is a different decision.
            if (!OperatorDecisionFacts.FromTasks([card], _ => null, includeLegacyQuotaWait: false)
                    .Any(fact => fact.Key == item.Id)) return null;
        }

        if (item.Type == OperatorDecisionTypes.DecisionCardOpened && card.Decision is { } decision)
            return ReadNative(context, item, project, card, decision, revision);

        if (item.Type is not (OperatorDecisionTypes.HumanReviewReady or OperatorDecisionTypes.EscalationOpened
            or OperatorDecisionTypes.PushBlocked))
            return ReadAttention(item, project, context) with { SubjectKind = "card", SubjectKey = item.CardKey };
        var configuredStep = item.Type == OperatorDecisionTypes.EscalationOpened
            && Allows(context, null, IamPermissions.WorkspaceRead)
            ? await personSteps.Card(context, project, item.CardKey, ct) : null;
        var detail = ReadDelivery(context, item, project, card, revision, configuredStep,
            DecisionDeskLimits.For(query), query.IsBrief, ct);
        return DecisionDeskBrief.ReadOptional(() => OperatorCoordinationStore.Revision(card.FolderPath)) == revision
            ? detail : null;
    }

    // Called only for a live installation team member with the Owner-granted observation duty.
    internal async Task<InstallationDecisions> ReadInstallationAsync(DateTime now,
        InstallationDecisions? previous, IReadOnlySet<string> reminded, CancellationToken ct)
    {
        var context = new DefaultHttpContext();
        var open = (await attention.ReadInstallationAsync(context, ct)).Items;
        var rows = new List<InstallationDecision>();
        var missingRows = new HashSet<string>(StringComparer.Ordinal);
        var missingProjects = new HashSet<string>(StringComparer.Ordinal);
        var missingDossiers = new HashSet<(string Project, string Dossier)>();
        foreach (var item in open.Where(item => item.IsDecision))
        {
            var card = item.CardKey is not null && item.Project is not null && IsCardDecision(item.Type);
            var detail = item.EnrollmentRequest is not null ? null : await ReadCurrent(context,
                new(item.Id, card ? "card" : "attention", card ? item.CardKey! : item.Id, item.Project), open, ct);
            if (detail is null && item.EnrollmentRequest is null)
            {
                missingRows.Add(item.Id);
                continue;
            }

            // Native questions can have several points. The owning attention occurrence counts once.
            if (detail?.DueState == "decided") continue;

            var step = detail?.PersonStep;
            var recommendation = detail?.Recommendation.Value?.OptionId ??
                item.OwnerOptions?.FirstOrDefault(option => option.Recommended)?.Id;
            var action = item.EnrollmentRequest is not null ? "Approve host enrollment"
                : step?.Kind ?? detail?.PermittedActions.FirstOrDefault(choice => choice.Id == recommendation)?.Id
                ?? detail?.PermittedActions.FirstOrDefault(choice => choice.Id is not ("inspect" or "dismiss"))?.Id
                ?? OperatorOperations.For(item.Type).FirstOrDefault(operation => operation != OperatorOperations.CardInspect)
                ?? "Review the decision in the desk";
            var severity = item.Type is OperatorDecisionTypes.AuditAlert or OperatorDecisionTypes.BatchRecordUnreadable
                ? "critical"
                : item.RequiresPersonalApproval || item.OwnerOptions?.Count > 0 || detail?.DueAt is not null
                    || item.Type is OperatorDecisionTypes.EscalationOpened or OperatorDecisionTypes.PushBlocked
                    ? "urgent" : "normal";
            rows.Add(new(item.Id, item.Type, detail?.Project ?? item.Project, item.CardKey, item.ObservedAt,
                detail?.DueAt?.UtcDateTime ?? detail?.NoAnswerAt.Value?.UtcDateTime, severity, action, recommendation));
        }
        if (!personSteps.UsesStandalone)
        {
            foreach (var project in projects.List().Where(project => !project.Archived))
            {
                ct.ThrowIfCancellationRequested();
                var unreadable = new List<string>();
                if (OpenDossierQuestions(context, project, unreadable, ct) is not { } questions)
                {
                    missingProjects.Add(project.Id);
                    continue;
                }

                foreach (var dossier in unreadable) missingDossiers.Add((project.Id, dossier));
                foreach (var (workbench, detail) in questions)
                    rows.Add(new(detail.OccurrenceId, InstallationDecision.DossierType, project.Id, workbench.Id, workbench.UpdatedAtUtc,
                        detail.DueAt?.UtcDateTime, detail.DueState == "review-due" ? "urgent" : "normal",
                        "Open the Dossier in the decision desk", detail.Recommendation.Value?.OptionId));
            }
        }
        return InstallationDecisions.Reconcile(now, rows, previous, reminded,
            missingRows.Count + missingProjects.Count + missingDossiers.Count, row =>
                row.Type == InstallationDecision.DossierType
                    ? missingProjects.Contains(row.Project!) || missingDossiers.Contains((row.Project!, row.Card!))
                    : missingRows.Contains(row.Id));
    }

    private DecisionDeskDetail ReadDelivery(HttpContext context, OperatorAttentionItem item, ProjectRecord project,
        TaskInfo card, string cardRevision, DeskPersonStep? configuredStep, int limit, bool brief, CancellationToken ct)
    {
        string Url(string path) => TaskUrl(project, card, path);
        var owner = new OperatorEvidenceLink("Task", Url(""));
        var subject = TaskIntegrationStatusService.CurrentReviewSubject(card);
        var integrationRequired = AcceptanceIntegrationPolicy.IsIntegrationRequired(card);
        CompletionAdmissionPreview? admission = null;
        var ready = card.State == TaskStates.HumanReview ? readiness.Evaluate(card, out admission, ct) : null;
        var content = admission?.Content ?? DecisionDeskBrief.ReadOptional(() => CompletionContentEvidence.Read(card, attempts));
        var publication = integrationRequired
            ? DecisionDeskBrief.ReadOptional(() => integration.ReadForAcceptance(card)) : null;
        var proof = admission?.Verification ?? publication?.Verification;
        var projected = reviews.Read(card);
        var authority = attempts.GetTaskProjection(TaskIdentity.AuthorityKey(card));
        var run = authority.CurrentRunAttempt;
        var attemptId = content?.ReviewAttemptId ?? content?.Settlement?.ReviewAttemptId;
        if (attemptId is null && authority.CurrentReviewAttempt is { } candidate
            && run is not null && run.AttemptId == candidate.SourceRunAttemptId)
            attemptId = candidate.AttemptId;
        var currentReview = content?.Settlement is { Kind: CompletionSettlementProblem.ReviewForOtherRun } otherRun
            ? DeskEvidence<ReviewAttempt>.Unavailable(otherRun.Describe())
            : DecisionDeskDelivery.CurrentReview(card, projected, content,
                subject?.ResultSha ?? publication?.Sha ?? card.Commit?.Sha, attemptId);
        var currentReport = DecisionDeskDelivery.ReportLink(content?.ReportRef ?? currentReview.Value?.ReportRef, Url);
        var events = DecisionDeskBrief.ReadOptional(() => timeline.ReadAll(card.FolderPath));
        var stop = Stop(item, card, admission, content, proof, subject?.RunAttemptId,
            currentReview.Value?.AttemptId ?? attemptId, currentReview.Value?.ReceivedAt, currentReport);
        var authored = DecisionDeskBrief.Read(card, content, Url);
        // The revision covers every result file; the answer lists the first ones.
        var resultFiles = DecisionDeskDelivery.Results(card, Url, context);
        var allCommits = DecisionDeskDelivery.CommitRecords(card);
        var commitFiles = DecisionDeskDelivery.Commits(allCommits, integrationRequired, Url, limit,
            brief ? 0 : DecisionDeskLimits.Entries,
            shas => gitFacts.CommitAuthors(card.WatchPath, shas));
        var reviewEvidence = ReviewEvidenceLog.ReadLatestPerId(card.FolderPath);
        var followUps = ReadFollowUps(context, project, reviewEvidence);
        var actions = new List<DeskAction>();
        var recommendation = DeskEvidence<DeskRecommendation>.Unavailable();
        var safe = DeskEvidence<string>.Unavailable();
        var verificationLink = new OperatorEvidenceLink("Delivery claim", Url("delivery-claim"));
        var canReview = Allows(context, project.Id, IamPermissions.ProjectCardsReview);
        var isolated = card.State == TaskStates.HumanReview && isolation.Find(card) is not null;

        if (ready is not null && !isolated)
        {
            if (canReview)
            {
                actions.Add(new("send-back", new("Human Review", Url("human-review/send-back")), RequiresReason: true));
                if (ready.Readiness == AcceptanceReadinessClasses.Ready)
                {
                    actions.Add(new("accept", new("Human Review", Url("human-review/accept"))));
                    if (!DecisionDeskDelivery.HasConcern(currentReview.Value))
                    {
                        recommendation = DeskEvidence<DeskRecommendation>.Known(new("accept",
                            DeskEvidence<string>.Known(ready.Reason), verificationLink));
                        safe = DeskEvidence<string>.Known("accept");
                    }
                }
                else if (ready.Readiness is AcceptanceReadinessClasses.ReviewConcerns or AcceptanceReadinessClasses.VerdictStale
                         || stop?.MissingReport is not null)
                {
                    recommendation = DeskEvidence<DeskRecommendation>.Known(new("send-back",
                        DeskEvidence<string>.Known(stop?.Reason ?? ready.Reason),
                        currentReport ?? new OperatorEvidenceLink("Reviews", Url("review-projection"))));
                }
            }
            if (stop is { Code: "run-attempt-missing" or "completion-content-gap", MissingReport: null, UncoveredPublication: null }
                && ready.Readiness is not (AcceptanceReadinessClasses.OwnerDecision or AcceptanceReadinessClasses.WaitingDeploy)
                && Allows(context, project.Id, IamPermissions.ProjectCardsWrite)
                && ProjectAccessAuthorization.HoldsCardOverride(context, project.Id)
                && DecisionDeskBrief.ReadOptional(() => transitions.PreviewCompletion(card,
                    "A written operator reason is required.", ct)) is { Accepted: true })
                actions.Add(new("accept-with-reason", new("Task move", Url("move")), RequiresReason: true));
        }

        var gapTargets = 0;
        var gap = ready is not null && !isolated && canReview && Allows(context, project.Id, IamPermissions.ProjectCardsWrite)
            ? gaps.Describe(card, project, currentReview.Value, content,
                subject?.ResultSha ?? publication?.Sha ?? card.Commit?.Sha, currentReport, reviewEvidence, Url,
                ProjectAccessAuthorization.HoldsCardOverride(context, project.Id) || OperatorActorScope.Current is not null,
                limit, out gapTargets)
            : null;
        if (gap?.Findings.Any(finding => !finding.RequiresOverride) == true)
            actions.Add(new(DecisionDeskActionEndpoints.MoveGap, owner, RequiresReason: true));
        if (gap?.Findings.Any(finding => finding.RequiresOverride) == true)
            actions.Add(new(DecisionDeskActionEndpoints.OverrideGap, owner, RequiresReason: true));

        var park = card.ParkedBlocker;
        var options = park?.Decision?.Options.Select(option => new DeskOption(option.Id, option.Label, option.Consequences))
            .ToArray() ?? [];
        if (recommendation.Value is null && park?.Decision?.Options.FirstOrDefault(option => option.Recommended) is { } advised)
        {
            recommendation = DeskEvidence<DeskRecommendation>.Known(new(advised.Id, Text(advised.Consequences), owner));
        }

        var linkedDecision = park?.Decision?.DecisionCardKey;
        var cardKey = OperatorDecisionFacts.CardKey(card);
        var waits = VisibleWaits(context, project, projectCardKeys: [cardKey]);
        var personStep = configuredStep;
        if (!isolated && ready?.Readiness == AcceptanceReadinessClasses.IntegratedUnverified
            && admission is { Stage: CompletionAdmissionStages.IntegrationUnverified,
                Verification.UncoveredPublication: { } uncovered })
        {
            waits = VisibleWaits(context, project, PublicationCards(project, cardKey, uncovered, ct));
            personStep = PublicationStep(context, project, admission.Verification, uncovered, waits, publication?.IntegrationBranch);
        }
        if (ResolveTaskLink(context, project, linkedDecision) is { } decisionLink)
            actions.Add(new("open-decision", decisionLink));
        var outcome = card.State switch
        {
            TaskStates.HumanReview => "The delivery remains in Human Review.",
            TaskStates.Escalated => "The card remains parked until its hold is cleared.",
            _ => null,
        };
        var evidence = new List<OperatorEvidenceLink>
        {
            owner, verificationLink, new("Timeline", Url("timeline")), new("Reviews", Url("review-projection")),
        };
        if (currentReport is not null) evidence.Add(currentReport);
        if (authored.Difference is { } difference) evidence.Add(difference);
        var evidenceTotal = evidence.Count + (resultFiles.Value?.Count ?? 0);
        if (resultFiles.Value is { } files) evidence.AddRange(files.Take(limit - evidence.Count).Select(file => file.Link));

        var claim = integrationRequired ? DecisionDeskBrief.ReadOptional(() => claims.Describe(card)) : null;
        var totals = new DeskListTotals(resultFiles.Value?.Count ?? 0, allCommits.Count, claim?.Commits.Count ?? 0,
            publication?.Repositories.Sum(repository => repository.Commits.Count) ?? 0,
            proof?.GateNeutralCommits.Count ?? 0, projected.Attempts.Count, events?.Count ?? 0, followUps.Value?.Count ?? 0,
            gap?.Findings.Count ?? 0, gapTargets, evidenceTotal);
        var delivery = new DeskDelivery(card.State, card.Mode, cardRevision, authored,
            subject is not null ? DeskEvidence<ReviewSubjectRecord>.Known(subject)
                : integrationRequired ? DeskEvidence<ReviewSubjectRecord>.Unavailable()
                : DeskEvidence<ReviewSubjectRecord>.Inapplicable(),
            Shorten(brief ? DecisionDeskDelivery.PicturesFirst(resultFiles) : resultFiles, limit), commitFiles, integrationRequired
                ? Available(claim is null ? null : claim with { Commits = DecisionDeskLimits.First(claim.Commits, limit) })
                : DeskEvidence<TaskDeliveryClaimAnswer>.Inapplicable(),
            integrationRequired ? Available(DecisionDeskLimits.Limit(publication, limit)) : DeskEvidence<TaskIntegrationStatus>.Inapplicable(),
            integrationRequired ? Available(DecisionDeskLimits.Limit(proof, limit)) : DeskEvidence<TaskIntegrationVerification>.Inapplicable(),
            currentReview, projected with { Attempts = DecisionDeskLimits.First(projected.Attempts, limit) },
            content, ready, stop, park,
            Available<IReadOnlyList<TimelineEvent>>(events is null ? null : DecisionDeskLimits.Last(events, limit)),
            Shorten(followUps, limit))
        {
            GapTransfer = gap is null ? null : gap with { Findings = DecisionDeskLimits.First(gap.Findings, limit) },
            Totals = totals,
        };
        var revision = Revision(cardRevision, item.Id, authored, subject?.RunAttemptId, subject?.ResultSha,
            attempts.AuthorityEpoch, run?.AttemptId, run?.State,
            currentReview, projected.Attempts, content, proof, stop,
            resultFiles.State, resultFiles.Value?.Where(file => file.Path != TaskPaths.ReviewEvidenceFileName),
            reviewEvidence.Where(row => !row.Id.StartsWith(DecisionDeskGapTransfer.EvidencePrefix, StringComparison.Ordinal)),
            events, park?.Reason, park?.RecallStatus, park?.Decision,
            publication?.Status, ready?.Readiness, ready?.Stage, personStep);
        return new(item.Id, "card", item.CardKey!, project.Id, revision, card.Title, owner, park?.Decision?.Question,
            Text(card.CreatedBy), stop?.Reason ?? ready?.Reason ?? item.Reason, item.ObservedAt,
            DeskEvidence<IReadOnlyList<DeskWait>>.Known(waits), Text(outcome),
            DeskEvidence<DateTimeOffset?>.Unavailable(), options, recommendation, actions, safe,
            evidence, ReadRecordedDeliveryChoice(card, events))
        {
            // A finished card shows its own text here; the stop names the gap.
            PlainReason = card.State == TaskStates.HumanReview ? item.PlainReason : PlainReason.Of(stop?.Reason ?? item.Reason),
            Delivery = delivery,
            PersonStep = personStep,
        };
    }

    private IEnumerable<string> PublicationCards(ProjectRecord project, string selected, string sha, CancellationToken ct)
    {
        yield return selected;
        // The candidate observer supplies peers. Recheck each one before naming
        // it in an attestation, since another receipt or lane move may have cleared it.
        foreach (var ((projectId, key), candidate) in decisionLog.ReadOpenAcceptanceCandidates())
        {
            if (projectId != project.Id || string.Equals(key, selected, StringComparison.OrdinalIgnoreCase)
                || candidate.Verification?.UncoveredPublication != sha
                || scanner.FindJob(candidate.JobId, project.StorageLocation) is not { Fixture: false, State: TaskStates.HumanReview } card
                || isolation.Find(card) is not null)
                continue;
            var ready = readiness.Evaluate(card, out var admission, ct);
            if (ready.Readiness == AcceptanceReadinessClasses.IntegratedUnverified
                && admission is { Stage: CompletionAdmissionStages.IntegrationUnverified,
                    Verification.UncoveredPublication: { } current } && current == sha)
                yield return OperatorDecisionFacts.CardKey(card);
        }
    }

    private DeskPersonStep PublicationStep(HttpContext context, ProjectRecord project, TaskIntegrationVerification proof,
        string sha, IReadOnlyList<DeskWait> cards, string? branch)
    {
        var route = OperatorCandidateVerificationEndpoints.RecordPath(project.Id);
        var resolution = AcceptanceReadinessService.CandidateVerificationRequest(sha);
        var evidence = new List<DeskStepFact>
        {
            new("Affected cards", string.Join(", ", cards.Select(card => card.Key))),
            new("Resolution", resolution.Request),
        };
        if (branch is not null) evidence.Add(new("Integration branch", branch));
        var active = proof.CoveringPostMergeRun;
        if (active is not null)
        {
            evidence.Add(new("Post-merge check", $"{active.Id} · {active.Status} · {active.TipSha}"));
            evidence.Add(new("Check started (UTC)", active.StartedAtUtc.ToString("u")));
        }
        var canAct = OperatorCandidateVerificationPolicy.HasOperatorAuthority(context)
            && OperatorCandidateVerificationPolicy.HasWorkspaceScope(context)
            && context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && ProjectAccessAuthorization.Allows(human.User, project.Id, projects);
        return new("publication-proof", active is null ? "required" : "running", "Record passing publication verification",
            sha, "Signed-in Owner or Operator with project access and workspace operation scope", canAct,
            "If you have real passing verification for this candidate, submit candidateSha and cards as shown. Include verificationHost, suites with command and passed, failed and skipped counts, UTC startedAtUtc and endedAtUtc, and the SHA-256 logHash.",
            active is null ? null : new("Open post-merge runs", $"/api/projects/{Uri.EscapeDataString(project.Id)}/post-merge-runs"),
            $"POST {route}", evidence, "Look for recorded: true for each card. A covering post-merge pass can also clear the proof requirement.",
            "Studio re-reads acceptance readiness and covering proof for the affected deliveries.");
    }

    private static DeskStop? Stop(OperatorAttentionItem item, TaskInfo card, CompletionAdmissionPreview? admission,
        CompletionContentFacts? content, TaskIntegrationVerification? proof, string? runAttempt, string? attempt,
        DateTime? reviewedAt, OperatorEvidenceLink? report)
    {
        var code = admission?.Stage switch
        {
            CompletionAdmissionStages.Lineage when admission.Message.StartsWith(
                AcceptanceAttemptLineagePolicy.MissingRunAttemptRefusal, StringComparison.Ordinal) => "run-attempt-missing",
            CompletionAdmissionStages.Content => "completion-content-gap",
            CompletionAdmissionStages.BatchGate => "batch-gate-evidence-missing",
            CompletionAdmissionStages.IntegrationMissing or CompletionAdmissionStages.IntegrationUnverified
                or CompletionAdmissionStages.Lineage or CompletionAdmissionStages.Binding or CompletionAdmissionStages.Contract
                => "integration-dead-end",
            CompletionAdmissionStages.Admitted or null => null,
            _ => admission.Stage,
        };
        if (content?.MissingReport is not null && code is null) code = "completion-content-gap";
        var park = card.ParkedBlocker;
        var reason = code is null ? null : admission is { Accepted: false } ? admission.Message : null;
        if (code is null && park is not null) code = park.CauseDetail ?? park.Cause ?? park.BlockerType;
        if (code is null && card.State == TaskStates.AutoReview) code = item.Type;
        return code is null ? null : new(code, reason ?? FirstText(park?.Reason, proof?.Reason, item.Reason)!,
            code == "completion-content-gap" || content?.ContentStatus is not (null or "pass")
                ? content?.RequiredAspect : null, content?.RunAttemptId ?? runAttempt, attempt,
            content?.ReviewedAtUtc ?? reviewedAt, report, content?.MissingReport, proof?.UncoveredPublication)
        {
            PlainReason = reason is null ? PlainReason.Of(FirstText(park?.Reason, proof?.Reason, item.Reason))
                : code == "run-attempt-missing" ? PlainReasonCatalog.Codes[code]
                : PlainReason.Refusal(admission!, card.Mode),
        };
    }

    private DeskEvidence<IReadOnlyList<DeskFollowUp>> ReadFollowUps(HttpContext context, ProjectRecord project,
        IReadOnlyList<ReviewEvidenceEntry> findings)
    {
        var links = new List<DeskFollowUp>();
        foreach (var finding in findings)
        {
            if (finding.FollowupJobId is not { } id) continue;
            if (ResolveTaskLink(context, project, id) is { } link)
                links.Add(new(finding.Id, finding.Title, link.Label, link));
        }
        return DeskEvidence<IReadOnlyList<DeskFollowUp>>.Known(links);
    }

    private static DeskEvidence<DeskChoice> ReadRecordedDeliveryChoice(TaskInfo card, List<TimelineEvent>? events)
    {
        if (card.CompletionClaim is { } claim)
            return DeskEvidence<DeskChoice>.Known(new(["accept"], Text(claim.Reason), claim.Actor, null));
        var decision = events?.LastOrDefault(row => row.Kind == TimelineEventKinds.HumanReviewDecided);
        return decision?.Details?.GetValueOrDefault("decision") is { } answer
            ? DeskEvidence<DeskChoice>.Known(new([answer], Text(decision.Details.GetValueOrDefault("note")),
                decision.Actor, decision.Ts)) : DeskEvidence<DeskChoice>.Unavailable();
    }

    private DecisionDeskDetail ReadAttention(OperatorAttentionItem item, ProjectRecord? project, HttpContext context,
        DeskPersonStep? configuredStep = null)
    {
        var owner = item.Evidence.FirstOrDefault() ?? new OperatorEvidenceLink("Operator attention", "/api/operator/attention");
        var options = item.OwnerOptions?.Select(option => new DeskOption(option.Id, option.Label)).ToArray() ?? [];
        var advised = item.OwnerOptions?.FirstOrDefault(option => option.Recommended);
        var recommendation = advised is null ? DeskEvidence<DeskRecommendation>.Unavailable()
            : DeskEvidence<DeskRecommendation>.Known(new(advised.Id, DeskEvidence<string>.Unavailable(), owner));
        var waits = project is null ? [] : VisibleWaits(context, project, item.Cards);
        var actions = new List<DeskAction> { new("inspect", owner) };
        var step = configuredStep ?? personSteps.Approval(context, item);
        if (step is null && item.CanDismiss && Allows(context, project?.Id, IamPermissions.ProjectRunsOperate))
            actions.Add(new("dismiss", new("Operator attention", "/api/operator/attention/dismiss"), true));
        // AGT-4760: only the Owner lifts a stop; the route asks for a fresh second factor.
        if (item.Type == OperatorDecisionTypes.PostMergeRedIncident && project is not null
            && TestQuarantineEndpoints.Owner(context) && Allows(context, project.Id, IamPermissions.ProjectRunsOperate)
            && postMergeRuns.Read(project.Id) is { } develop && (develop.LineStop is not null || develop.DevelopState == "red"))
            actions.Add(new("lift-develop-stop", new("Lift develop stop: environment fault",
                PostMergeStopEndpoints.LiftPath(project.Id)), true));
        return new(item.Id, "attention", item.Id, project?.Id, Revision(item.Id, item.Reason, options, item.Evidence, step),
            item.Title ?? item.Type, owner, null, DeskEvidence<string>.Unavailable(), item.Reason, item.ObservedAt,
            DeskEvidence<IReadOnlyList<DeskWait>>.Known(waits), DeskEvidence<string>.Unavailable(),
            DeskEvidence<DateTimeOffset?>.Unavailable(), options, recommendation, actions,
            DeskEvidence<string>.Unavailable(), item.Evidence, DeskEvidence<DeskChoice>.Unavailable()) { PersonStep = step };
    }

    private ProjectRecord? ResolveProject(string? handle) => string.IsNullOrWhiteSpace(handle) ? null
        : (projects.FindByIdOrDisplayName(handle) ?? projects.FindByShortCode(handle)) is { Archived: false } project
            ? project : null;

    private bool Allows(AccessViewer viewer, string? project, string permission)
        => project is not null ? ProjectAccessAuthorization.AllowsTasks(viewer, [project], permission, projects)
            : viewer.Access is { } access
                ? access.Allows(permission, PermissionTarget.WorkspaceWide)
                : OperatorEndpoints.ReaderFor(viewer, projects).Unrestricted;

    private IReadOnlyList<DeskWait> VisibleWaits(AccessViewer viewer, ProjectRecord project, IEnumerable<string> projectCardKeys)
        => projectCardKeys.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(key => ResolveWait(viewer, project, key)).OfType<DeskWait>().ToArray();

    private OperatorEvidenceLink? ResolveTaskLink(AccessViewer viewer, ProjectRecord project, string? key)
        => ResolveWait(viewer, project, key)?.Link;

    private DeskWait? ResolveWait(AccessViewer viewer, ProjectRecord project, string? key)
        => !string.IsNullOrWhiteSpace(key) && Allows(viewer, project.Id, IamPermissions.ProjectRead)
            && scanner.FindJob(key, project.StorageLocation) is { Fixture: false } card
            ? new(OperatorDecisionFacts.CardKey(card), new(OperatorDecisionFacts.CardKey(card), TaskUrl(project, card, "")))
                { Title = card.Title, Finished = IsFinished(card) } : null;

    internal static bool IsFinished(TaskInfo card) => card.State is TaskStates.Completed or TaskStates.Archive;

    internal static string TaskUrl(ProjectRecord project, TaskInfo card, string path)
        => "/api/tasks/" + Uri.EscapeDataString(card.Id) + (path.Length == 0 ? "" : "/" + path)
            + "?project=" + Uri.EscapeDataString(project.Id);

    private static string Revision(params object?[] parts)
        => RunDispositionPolicy.BriefVersion(JsonSerializer.Serialize(parts));

    private static DeskEvidence<T> Available<T>(T? value) where T : class
        => value is null ? DeskEvidence<T>.Unavailable() : DeskEvidence<T>.Known(value);

    private static DeskEvidence<IReadOnlyList<T>> Shorten<T>(DeskEvidence<IReadOnlyList<T>> evidence, int limit)
        => evidence.Value is { } rows ? evidence with { Value = DecisionDeskLimits.First(rows, limit) } : evidence;

    private static DeskEvidence<string> Text(string? value)
        => FirstText(value) is { } text ? DeskEvidence<string>.Known(text) : DeskEvidence<string>.Unavailable();

    private static string? FirstText(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
