import { describe, expect, it } from 'vitest';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { cardNow, type CardNowInput } from './card-now.model';

const SINCE = '2026-12-28T11:58:00Z';
const info = (state: string, extra: Record<string, unknown> = {}) =>
  ({ id: 'AGT-1', key: 'AGT-1', state, enteredLaneAt: SINCE, projectName: 'demo', ...extra }) as unknown as TaskInfo;
const now = (state: string, extra: Record<string, unknown> = {}, facts: Partial<CardNowInput> = {}) =>
  cardNow({ info: info(state, extra), running: false, escalated: state === '5e-escalated', delivery: null, ...facts });
const park = (lane: string, extra: Record<string, unknown> = {}) => ({ parkedBlocker: { lane, blockerType: 'agent-needs-input',
  reason: 'The key for the mail service is missing.', parkedAt: '2026-12-27T08:00:00Z', requiresDecisionCard: false,
  decision: null, conditionKind: '', conditionDescription: '', ...extra } });
const delivery = (state: 'none' | 'delivered' | 'merged' | 'live', deploys = true, since: string | null = null) => ({ state, deploys, since });

describe('cardNow (AGT-5867)', () => {
  it('asks the person for the decision in Human Review', () => {
    expect(now('5-human-review')).toMatchObject({ kind: 'decide', headline: 'You decide: accept or send back', action: 'decide',
      needsPerson: true, who: 'You', since: SINCE, label: 'You decide: accept or send back', labelTone: 'info' });
  });

  it.each([
    ['gaps in the brief', '2-ready', { briefCheck: { status: 'findings', findings: [{}, {}] } }, 'The brief has 2 gaps', 'brief'],
    ['the count of a board card', '1-preparation', { briefCheck: { status: 'findings', findingCount: 1 } }, 'The brief has 1 gap', 'brief'],
    ['an open decision card', '1-preparation', { kind: 'decision', decision: { status: 'pending' } }, 'Your choice is missing', null],
    ['a card waiting for a decision', '1-preparation', { blockedBy: ['AGT-9'] }, 'A decision is missing: AGT-9', null],
    ['two decisions', '2-ready', { blockedBy: ['AGT-9', 'AGT-10'] }, 'Decisions are missing: AGT-9, AGT-10', null],
    ['a design decision', '5-human-review', { designDecisions: [{ blocksAcceptance: true, message: 'Choose one of the two drafts.' }] },
      'Your design decision is missing', 'decide'],
    ['a question of the agent', '3-progress', { needsInput: { reason: 'Which port?' } }, 'The agent needs your answer', null],
    ['an answer that waits', '3-progress', { needsInput: {}, pendingIntent: { mode: 'steer', prompt: 'Port 80' } }, 'Your answer waits for the next run', null],
  ])('says in words what is missing: %s', (_name, state, extra, headline, action) => {
    expect(now(state, extra)).toMatchObject({ kind: 'missing', headline, action, needsPerson: true, who: 'You' });
  });

  it.each([
    ['nothing known', {}, 'Waits for a free place'],
    ['full places', { liveStatus: { queue: { kind: 'runner', reasonCode: 'slots-full' } } }, 'Waits for a free place'],
    ['another card', { waitsOn: { blocked: true, items: [{ key: 'AGT-2', fulfilled: false }, { key: 'AGT-3', fulfilled: true }] } }, 'Waits for AGT-2'],
    ['a hold', { pickupHold: { mechanism: 'goal-paused', reason: '' } }, 'Held while its goal is paused'],
    ['the runner', { liveStatus: { queue: { kind: 'runner', reasonCode: 'paused' } } }, 'Not picked · runner paused'],
  ])('says what a Ready card waits for: %s', (_name, extra, headline) => {
    expect(now('2-ready', extra)).toMatchObject({ kind: 'ready', headline, action: 'run', needsPerson: false });
  });

  it.each(['1-preparation', '2-ready', '3-progress', '3b-code-not-complete', '4-auto-review', '5-human-review', '5e-escalated', '6-completed'])(
    'explains the headline of %s in one to three sentences', state => {
      expect(now(state).sentences.length).toBeGreaterThan(0);
      expect(now(state).sentences.length).toBeLessThan(4);
    });

  it('offers to stop a run, and to start one between two runs', () => {
    expect(now('3-progress', { execution: { startedAt: '2026-12-28T12:10:00Z' } }, { running: true }))
      .toMatchObject({ kind: 'working', headline: 'The agent works', action: 'stop', who: 'Agent', since: '2026-12-28T12:10:00Z' });
    expect(now('3-progress')).toMatchObject({ kind: 'working', action: 'run' });
  });

  it('says that the review runs, also while its host works', () => {
    for (const running of [true, false])
      expect(now('4-auto-review', {}, { running })).toMatchObject({ kind: 'reviewing', headline: 'The review runs', action: null, needsPerson: false });
  });

  it('says in words what stopped the card', () => {
    expect(now('5e-escalated')).toMatchObject({ kind: 'stopped', headline: 'Stopped: the card needs your decision', label: 'Escalated', labelTone: 'warning', action: null });
    expect(now('5e-escalated', { reviewProjection: { blockingAspects: [{ aspect: 'aspect-code-quality', reason: '' }] } }).headline)
      .toBe('Stopped by the review: code quality');
    expect(now('5e-escalated', park('5e-escalated'))).toMatchObject({ kind: 'stopped', label: 'Parked', headline: 'Stopped: Agent needs input', since: '2026-12-27T08:00:00Z' });
    expect(now('3b-code-not-complete')).toMatchObject({ kind: 'stopped', headline: 'The agent stopped before the work was complete' });
    expect(now(TaskState.FailedPickup)).toMatchObject({ kind: 'stopped', headline: 'No host could start this card' });
  });

  it.each([
    ['before the figures are read', null, 'Accepted'],
    ['merged, with deploys', delivery('merged'), 'Accepted, goes live with the next deploy'],
    ['live', delivery('live', true, '2026-12-28T13:52:00'), 'Live since 28 Dec, 13:52'],
    ['live without a time', delivery('live'), 'Live'],
    ['in a project without deploys', delivery('merged', false), 'Accepted'],
    ['without a merge', delivery('delivered'), 'Accepted'],
  ])('an accepted card says where it is: %s', (_name, where, headline) => {
    expect(now('6-completed', {}, { delivery: where })).toMatchObject({ kind: 'settled', headline, action: null, needsPerson: false, labelTone: 'success' });
  });

  describe('when several signals are present', () => {
    it('a live run leads, as in the outcome of the run', () => {
      expect(now('3-progress', { needsInput: {}, ...park('3-progress') }, { running: true, escalated: true }).kind).toBe('working');
    });

    it('acceptance settles every earlier warning', () => {
      expect(now('6-completed', { needsInput: {}, blockedBy: ['AGT-9'], ...park('6-completed') }, { escalated: true }).kind).toBe('settled');
      expect(now('7-archive', { blockedBy: ['AGT-9'] })).toMatchObject({ kind: 'settled', headline: 'Archived' });
    });

    it('the head keeps its order: parked, escalated, blocked, needs input', () => {
      const all = { needsInput: {}, blockedBy: ['AGT-9'] };
      expect(now('5e-escalated', { ...all, ...park('5e-escalated') }).label).toBe('Parked');
      expect(now('5e-escalated', all).label).toBe('Escalated');
      expect(now('2-ready', all).label).toBe('Blocked');
      expect(now('2-ready', { needsInput: {} }).label).toBe('Needs input');
    });

    it('a park of an earlier lane is over', () => {
      expect(now('5-human-review', park('5e-escalated')).kind).toBe('decide');
    });

    it('an escalation in Human Review keeps both decisions', () => {
      expect(now('5-human-review', {}, { escalated: true })).toMatchObject({ kind: 'stopped', action: 'decide' });
    });

    it('a gap in the brief no longer counts after the run', () => {
      expect(now('5-human-review', { briefCheck: { status: 'findings', findings: [{}] } }).kind).toBe('decide');
    });
  });
});
