/**
 * Decision OA-D5 (Dossier operator-agent-level): the operator agent accepts a
 * card only with green evidence and no open decision. Red, missing or
 * disputed evidence and decision cards stay with the Owner.
 *
 * Pure: it reads the card (GET /api/tasks/{id}) and its review projection
 * (GET /api/tasks/{id}/review-projection), the same projection the Evidence
 * tab and the escalation banner render, and returns every reason that
 * refuses the acceptance. The server still enforces its own acceptance rules
 * (integration proof) on the lane move.
 *
 * AGT-5228: a documentation-only delivery whose review plan has no applicable
 * build/test gate carries the server's `docs-only` evidence class
 * (projection.acceptanceEvidence) in place of build and test evidence. The
 * server records the class on the card timeline when the acceptance lands.
 *
 * AGT-5490: a current server answers this rule itself (AcceptanceHintPolicy.cs)
 * as projection.acceptanceHint. The computation below is for an older server;
 * test/accept-policy-fixtures.json holds both to the same answers.
 */
const HUMAN_REVIEW = '5-human-review';
const REMOTE_PASS = 'pass';
const LOCAL_DISPUTED = new Set(['concerns']);
const OPEN_VERDICTS = new Set(['escalate', 'pending']);
// Every card in Human Review carries a park marker and a `lane-change` or
// `parked-blocker` decision: that is the acceptance itself, which OA-D5 gives
// the operator. Like the server's acceptance rail (AcceptanceRailFacts.IsHeld),
// only these blocker types are a decision someone else must make first.
const DECISION_BLOCKERS = new Set(['human-decision-needed', 'agent-needs-input', 'needs-human-input', 'steer-unanswered']);
// An escalation recorded on the timeline is disputed until the Owner resolves it.
const ESCALATION_SOURCE = 'escalation-event';
const DOCS_ONLY = 'docs-only';

/** The server's hint when it sends one, else this file's own computation. */
export function acceptanceVerdict(card, projection) {
  const hint = projection?.acceptanceHint;
  if (typeof hint?.acceptable !== 'boolean' || !Array.isArray(hint.reasons)) return evaluateAcceptance(card, projection);
  return {
    acceptable: hint.acceptable && hint.reasons.length === 0 && Boolean(hint.evidence),
    reasons: hint.reasons.map(({ code, detail }) => ({ code, detail })),
    evidence: hint.evidence ?? null,
  };
}

export function evaluateAcceptance(card, projection) {
  const reasons = [];
  const refuse = (code, detail) => reasons.push({ code, detail });

  if (card.state !== HUMAN_REVIEW)
    refuse('not-in-human-review', `The card is in ${card.state}; only a card in ${HUMAN_REVIEW} can be accepted.`);
  if (String(card.kind ?? '').toLowerCase() === 'decision')
    refuse('decision-card', 'Decision cards stay with the Owner.');

  const decisions = openDecisions(card, projection);
  if (decisions.length > 0) refuse('decision-open', decisions.join(' '));

  const attempts = projection?.attempts ?? [];
  const latest = attempts[0];
  const docsOnly = docsOnlyEvidence(projection, latest);
  if (!latest) {
    refuse('evidence-missing', 'No review attempt is recorded for this card.');
  } else {
    const outcome = String(latest.outcome ?? '').toLowerCase();
    const evidence = [];
    if (LOCAL_DISPUTED.has(outcome))
      reasons.push({ code: 'evidence-disputed', detail: `The latest review (${latest.attemptId}) reports concerns.` });
    else if (outcome !== REMOTE_PASS)
      evidence.push(`The latest review (${latest.attemptId}) has outcome ${latest.outcome ?? 'none'}.`);
    if (latest.buildTestsResult === 'failed')
      evidence.push(`Build and tests failed in ${latest.attemptId}.`);
    for (const aspect of projection.blockingAspects ?? [])
      evidence.push(`Aspect ${aspect.aspect} blocks: ${aspect.reason}`);
    if (projection.delivery?.status === 'gate-failed')
      evidence.push(`The delivery gate failed${projection.delivery.reason ? `: ${projection.delivery.reason}` : '.'}`);
    if (card.orchestratorVerdict === 'reissue')
      evidence.push('The orchestrator verdict is reissue.');
    if (evidence.length > 0) refuse('evidence-red', evidence.join(' '));
    else if (latest.buildTestsResult !== 'passed' && !docsOnly && !reasons.some(reason => reason.code === 'evidence-disputed'))
      refuse('evidence-missing', `Build and test evidence is not proven in ${latest.attemptId}.`);
  }

  return {
    acceptable: reasons.length === 0,
    reasons,
    evidence: latest ? {
      attemptId: latest.attemptId,
      plane: latest.plane,
      outcome: latest.outcome ?? null,
      buildTests: latest.buildTestsResult ?? null,
      evidenceClass: docsOnly ? DOCS_ONLY : null,
      subjectSha: latest.subjectSha ?? null,
      reportRef: latest.reportRef ?? null,
    } : null,
  };
}

/** The server's docs-only class counts only for the review attempt it names. */
function docsOnlyEvidence(projection, latest) {
  const evidence = projection?.acceptanceEvidence;
  return Boolean(latest && evidence?.satisfied === true && evidence.evidenceClass === DOCS_ONLY
    && evidence.reviewId === latest.attemptId);
}

function openDecisions(card, projection) {
  const open = [];
  if (DECISION_BLOCKERS.has(card.parkedBlocker?.blockerType))
    open.push(`The card is parked on ${card.parkedBlocker.blockerType ?? 'a blocker'}${card.parkedBlocker.reason ? `: ${card.parkedBlocker.reason}` : '.'}`);
  if (card.needsInput)
    open.push(`The agent needs input: ${card.needsInput.firstLine ?? card.needsInput.message ?? 'see the card'}.`);
  if (projection?.decisionRequired?.required && projection.decisionRequired.source === ESCALATION_SOURCE)
    open.push(`A decision is pending (${projection.decisionRequired.source ?? 'review'})${projection.decisionRequired.reason ? `: ${projection.decisionRequired.reason}` : '.'}`);
  if (OPEN_VERDICTS.has(card.orchestratorVerdict))
    open.push(`The orchestrator verdict is ${card.orchestratorVerdict}.`);
  if (card.steerPendingSince)
    open.push(`A steer has waited for an answer since ${card.steerPendingSince}.`);
  return open;
}
