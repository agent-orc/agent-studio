import { describe, expect, it } from 'vitest';
import { TIMELINE_KIND, type TaskTimelineEvent } from '../domain/tasks/task-timeline-event';
import {
  executionContextDisclosure,
  timelineDecisionRecordLink,
  timelineDetailEntries,
  timelineEventReason,
  timelineEventSummary,
  timelineEventTitle,
  timelineKindLabel,
} from './task-timeline-presentation';

function event(overrides: Partial<TaskTimelineEvent> = {}): TaskTimelineEvent {
  return {
    ts: '2026-07-28T10:00:00Z',
    kind: TIMELINE_KIND.promptCreated,
    actor: 'system',
    summary: '',
    ...overrides,
  };
}

describe('task timeline presentation', () => {
  it('shows the refusal code and brief versions beside a refused acceptance', () => {
    const refused = event({
      kind: TIMELINE_KIND.completionContentRefused,
      actor: 'human:owner',
      summary: 'Completion refused: delivered against brief v1, current v2.',
      details: {
        code: 'completion-content-gap', text: 'Completion refused: delivered against brief v1, current v2.',
        deliveryBriefVersion: 'v1', reviewBriefVersion: 'v1', currentBriefVersion: 'v2',
      },
    });
    expect(timelineEventTitle(refused)).toBe('Acceptance refused');
    expect(timelineEventSummary(refused)).toContain('delivered against brief v1');
    expect(timelineDetailEntries(refused).map(entry => entry.label)).toContain('Refusal code');
    expect(timelineDetailEntries(refused).map(entry => entry.label)).toContain('Current brief');
    expect(timelineDetailEntries(refused).some(entry => entry.key === 'text')).toBe(false);
  });
  it('names a distribution move by operation and providers and links its decision record', () => {
    const undo = event({
      kind: TIMELINE_KIND.distributionMove,
      actor: 'human:owner',
      summary: 'Distribution move undo: undone',
      details: { moveId: 'move-1', operation: 'undo', reason: 'undone', from: 'claude/claude-opus-5/high',
        to: 'codex/gpt-6.2-sol/high', decisionRecordId: 'dec-inst-12' },
    });
    expect(timelineEventTitle(undo)).toBe('Distribution move undone · Claude to Codex');
    expect(timelineEventSummary(undo)).toBeNull();
    expect(timelineEventReason(undo)).toBeNull();
    expect(timelineDetailEntries(undo).map(entry => [entry.label, entry.value])).toEqual([
      ['Move', 'move-1'], ['From', 'claude/claude-opus-5/high'], ['To', 'codex/gpt-6.2-sol/high'],
    ]);
    expect(timelineDecisionRecordLink(undo)).toEqual({ id: 'dec-inst-12', href: '#/decisions/DEC-INST-12' });
    expect(timelineDecisionRecordLink({ ...undo, details: { ...undo.details, decisionRecordId: '../x' } })).toBeNull();
    expect(timelineDecisionRecordLink(event({ details: { decisionRecordId: 'DEC-INST-1' } }))).toBeNull();
    expect(timelineEventTitle(event({ kind: TIMELINE_KIND.distributionMove, details: { operation: 'end' } })))
      .toBe('Distribution move ended');
  });
  it('provides a quiet human label for every closed event kind', () => {
    for (const kind of Object.values(TIMELINE_KIND)) {
      const label = timelineKindLabel(kind);
      expect(label).not.toBe(kind);
      expect(label).not.toContain('_');
    }
  });

  it('names where a continue round starts and keeps the base SHA visible', () => {
    const sha = 'b'.repeat(40);
    const ref = `refs/heads/agent-studio/results/run_demo/fence-3/${sha}`;
    const latest = event({
      kind: TIMELINE_KIND.continuationBaseRecorded,
      actor: 'human:operator',
      summary: `The steer round starts from the card's latest result ${ref} at bbbbbbbbbbbb.`,
      details: {
        ref,
        sha,
        reason: 'continue-round-result',
        resultAttemptId: 'run_demo',
        source: 'operator-continue',
        base: 'latest-result',
        mode: 'steer',
      },
    });
    const fixRound = event({
      kind: TIMELINE_KIND.continuationBaseRecorded,
      summary: `The fix round starts from the reviewed delivery ${ref} at bbbbbbbbbbbb.`,
      details: { ref, sha, reason: 'review-fix-round', reviewAttemptId: 'rev_demo', source: 'operator-continue' },
    });

    expect(timelineEventTitle(latest)).toBe('Run base · latest result');
    expect(timelineEventTitle(event({ ...latest, details: { ...latest.details, base: 'explicit' } })))
      .toBe('Run base · requested ref');
    expect(timelineEventTitle(fixRound)).toBe('Run base · reviewed delivery');
    expect(timelineEventSummary(latest)).toContain(ref);
    expect(timelineEventReason(latest)).toBeNull();
    // The result attempt is already part of the fenced ref in the summary.
    expect(timelineDetailEntries(latest)).toEqual([{ key: 'sha', label: 'Base SHA', value: sha }]);
    expect(timelineDetailEntries(fixRound).map(entry => entry.label)).toEqual(['Base SHA', 'Review attempt']);
  });

  it('folds a generated run-finish summary and status into one title', () => {
    const completed = event({
      kind: TIMELINE_KIND.agentRunFinished,
      summary: 'codex run completed after 247.6s',
      details: { cli: 'codex', status: 'completed' },
    });

    expect(timelineEventTitle(completed)).toBe('Run finished · 247.6s');
    expect(timelineEventSummary(completed)).toBeNull();
    expect(timelineDetailEntries(completed)).toEqual([]);
  });

  it('identifies the run that consumed a follow-up and completion supersession', () => {
    const delivered = event({
      kind: TIMELINE_KIND.followUpConsumed,
      runId: 'run-42',
      summary: 'Follow-up delivered to run run-42 (steer).',
      details: { state: 'delivered', mode: 'steer', author: 'human:owner' },
    });
    const superseded = event({
      kind: TIMELINE_KIND.followUpSuperseded,
      summary: 'Queued follow-up superseded by task completion.',
      details: { state: 'superseded-by-completion' },
    });

    expect(timelineEventTitle(delivered)).toBe('Follow-up delivered to run run-42');
    expect(timelineEventTitle(superseded)).toBe('Follow-up superseded by completion');
    expect(timelineEventSummary(delivered)).toBeNull();
    expect(timelineEventSummary(superseded)).toBeNull();
  });

  it('removes generated lifecycle wording already carried by the title', () => {
    const started = event({
      kind: TIMELINE_KIND.agentRunStarted,
      summary: 'codex CLI start',
      details: { cli: 'codex', model: 'gpt-5.6-sol' },
    });
    const slot = event({
      kind: TIMELINE_KIND.runnerSlotAdmission,
      summary: 'Admitted to slot 1/2: predicted scope is disjoint',
      details: { slot: '1', maxParallelism: '2', decision: 'parallel-ok' },
    });
    const recovery = event({
      kind: TIMELINE_KIND.integrationRecoveryQueued,
      summary: 'Integration recovery queued: rebase task/AGT-2412 onto develop.',
    });

    expect(timelineEventTitle(started)).toBe('Run started');
    expect(timelineEventSummary(started)).toBeNull();
    expect(timelineEventTitle(slot)).toBe('Slot admitted · 1/2');
    expect(timelineEventSummary(slot)).toBe('Predicted scope is disjoint');
    expect(timelineDetailEntries(slot)).toEqual([
      { key: 'decision', label: 'Decision', value: 'parallel-ok' },
    ]);
    expect(timelineEventSummary(recovery)).toBe('Rebase task/AGT-2412 onto develop.');
  });

  it('names the open dependency of a started merge round once', () => {
    const summary = 'The merge round started although a dependency is open: AGT-5872 (3-progress).';
    const started = event({
      kind: TIMELINE_KIND.mergeRoundStartedWithOpenDependency,
      summary,
      details: { dependencies: 'AGT-5872', reason: 'The reviewed delivery only has to be merged again.' },
    });

    expect(timelineEventTitle(started)).toBe('Merge round started');
    expect(timelineEventSummary(started)).toBe(summary);
    expect(timelineDetailEntries(started)).toEqual([]);
  });

  it('names the move that took a delivery out of the integration queue once', () => {
    const summary = 'The card moved from 4-auto-review to 5e-escalated before its delivery was merged. '
      + 'The delivery was not merged into develop.';
    const withdrawn = event({
      kind: TIMELINE_KIND.integrationWithdrawn,
      summary,
      details: { from: '4-auto-review', to: '5e-escalated', movedBy: 'human:local-default',
        integrationBranch: 'develop', stage: 'pre-human-review' },
    });

    expect(timelineEventTitle(withdrawn)).toBe('Delivery not merged');
    expect(timelineEventSummary(withdrawn)).toBe(summary);
    expect(timelineDetailEntries(withdrawn).map(entry => entry.key)).toEqual(['movedBy']);
  });

  it('folds generated review and step summaries into their titles', () => {
    const preStep = event({
      kind: TIMELINE_KIND.preStepFinished,
      summary: 'Context retrieval completed',
      details: { step: 'context-retrieval', status: 'completed', durationMs: '1280' },
    });
    const review = event({
      kind: TIMELINE_KIND.humanReviewDecided,
      summary: 'Human review accepted the delivery',
      details: { decision: 'accept', reviewer: 'robert@example.com' },
    });

    expect(timelineEventTitle(preStep)).toBe('Pre-step finished · Context retrieval');
    expect(timelineEventSummary(preStep)).toBeNull();
    expect(timelineEventTitle(review)).toBe('Human review accepted');
    expect(timelineEventSummary(review)).toBeNull();
  });

  it('titles a Reviewer send back and keeps its note in the summary (AGT-3670)', () => {
    const sentBack = event({
      kind: TIMELINE_KIND.humanReviewDecided,
      actor: 'human:Rui Reviewer',
      summary: 'Rui Reviewer sent the card back: The header is still loud.',
      details: { decision: 'send-back', reviewer: 'Rui Reviewer', note: 'The header is still loud.' },
    });

    expect(timelineEventTitle(sentBack)).toBe('Human review sent back');
    expect(timelineEventSummary(sentBack)).toBe('Rui Reviewer sent the card back: The header is still loud.');
  });

  it.each([
    ['NotApplicable', '', 'not applicable'],
    ['Skipped', 'no verify commands derivable', 'not applicable'],
    ['Skipped', 'pipeline interrupted before command execution', 'skipped'],
  ])('keeps pipeline terminal status %s explicit', (status, reason, label) => {
    const gate = event({
      kind: TIMELINE_KIND.postStepFinished,
      summary: `Build/test gate ${label}`,
      details: { step: 'post-build-test-gate', status, reason },
    });

    expect(timelineEventTitle(gate)).toBe(`Post-step ${label} · Build/test gate`);
    expect(timelineEventSummary(gate)).toBeNull();
  });

  it('keeps a non-generated run-finish note that adds information', () => {
    const completed = event({
      kind: TIMELINE_KIND.agentRunFinished,
      summary: 'Agent reported that visual evidence could not be captured',
      details: { status: 'completed', durationSeconds: '15.2' },
    });

    expect(timelineEventTitle(completed)).toBe('Run finished · 15.2s');
    expect(timelineEventSummary(completed)).toContain('visual evidence');
  });

  it('removes defaults, zero counts, CLI duplication, and values already told in prose', () => {
    const started = event({
      kind: TIMELINE_KIND.agentRunStarted,
      summary: 'codex CLI start',
      details: {
        cli: 'codex',
        model: 'gpt-5.6-sol',
        quotaFallback: 'false',
        resumed: 'false',
        mcp: '0',
        fallbackReason: '',
        intent: 'start',
      },
    });

    expect(timelineDetailEntries(started)).toEqual([
      { key: 'model', label: 'Model', value: 'gpt-5.6-sol' },
    ]);
  });

  it('omits route CLI fields when their paired models already identify the clients', () => {
    const fallback = event({
      kind: TIMELINE_KIND.quotaFallbackActivated,
      summary: 'Quota fallback activated',
      details: {
        primaryCli: 'codex',
        primaryModel: 'gpt-5.6-sol',
        fallbackCli: 'codex',
        fallbackModel: 'gpt-5.6-terra',
      },
    });

    expect(timelineDetailEntries(fallback)).toEqual([
      { key: 'primaryModel', label: 'Primary Model', value: 'gpt-5.6-sol' },
      { key: 'fallbackModel', label: 'Fallback Model', value: 'gpt-5.6-terra' },
    ]);
  });

  it('does not repeat a reason already present in the event story', () => {
    const requeued = event({
      kind: TIMELINE_KIND.operatorRequeued,
      summary: 'Operator reopened the task for fresh assessment: verify density',
      details: { reason: 'verify density' },
    });

    expect(timelineEventReason(requeued)).toBeNull();
  });

  it('turns the execution-context count into a disclosure backed by exact sources', () => {
    const context = event({
      kind: TIMELINE_KIND.executionContext,
      summary: 'codex context: 3 sources, model gpt-5.6-sol, YOLO',
      details: {
        cli: 'codex',
        source: 'convention',
        sources: '2',
        mcp: '0',
        model: 'gpt-5.6-sol',
        thinkingLevel: 'medium',
        sourceItems: JSON.stringify([
          { kind: 'memory', label: 'AGENTS.md', path: '/repo/AGENTS.md', exists: true, detail: null },
          { kind: 'global-config', label: 'Codex config', path: '/home/.codex/config.toml', exists: true, detail: null },
        ]),
      },
    });

    expect(timelineEventTitle(context)).toBe('Execution context');
    expect(timelineEventSummary(context)).toBeNull();
    expect(timelineDetailEntries(context)).toEqual([]);
    expect(executionContextDisclosure(context)).toMatchObject({
      label: '2 sources',
      origin: 'Codex config conventions',
      sources: [{ label: 'AGENTS.md' }, { label: 'Codex config' }],
    });
  });

  it('omits an unexpandable legacy source count when no source elements survive', () => {
    const context = event({
      kind: TIMELINE_KIND.executionContext,
      details: { cli: 'codex', source: 'convention', sources: '3', mcp: '0' },
    });

    expect(executionContextDisclosure(context)).toBeNull();
  });
});
