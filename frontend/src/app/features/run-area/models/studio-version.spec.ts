import { describe, expect, it } from 'vitest';
import {
  LIVE_COMMIT, NEXT_COMMIT, STUDIO_NOW, STUDIO_SCENARIOS, instance, nextVersion, record, runningRun, snapshot, wentBackRecord, type StudioScenario,
} from '../testing/studio-version-fixtures';
import { studioAttempts, studioSteps, studioSubject } from './studio-version';
import { historyRow, holdNotice, subjectNotice, yourPart } from './studio-version-text';

function page(scenario: StudioScenario) {
  const attempts = studioAttempts(scenario.records, scenario.instance);
  const subject = studioSubject(scenario.version, attempts);
  const steps = studioSteps(subject, attempts, Date.parse(STUDIO_NOW));
  return { attempts, subject, steps, labels: steps.map(step => step.label), notice: subjectNotice(subject, scenario.version) };
}
const minutes = (steps: ReturnType<typeof page>['steps']) => steps.map(step => step.seconds === null ? null : step.seconds / 60);

describe('studio version page model (AGT-5538)', () => {
  it('names the eight steps in the order of the card', () => {
    expect(page(STUDIO_SCENARIOS.owner).steps.map(step => step.name)).toEqual(
      ['Chosen', 'Built', 'Full check', 'Tried on a copy', 'Quiet moment', 'Switch', 'Watched', 'Hosts follow']);
  });

  it('shows a running report with the elapsed and the usual time', () => {
    const { subject, steps, labels } = page(STUDIO_SCENARIOS.running);
    expect(subject).toMatchObject({ state: 'running', commit: NEXT_COMMIT });
    expect(labels).toEqual(['Done', 'Done', 'Running', 'Next', 'Open', 'Open', 'Open', 'Open']);
    expect(steps[2]).toMatchObject({ seconds: 11 * 60, usualSeconds: 14 * 60, current: true });
    // Usual times come from the closed record: the switch ends where its watch begins.
    expect(steps.slice(3).map(step => step.usualSeconds! / 60)).toEqual([3, 18, 2, 37, 62]);
  });

  it('takes the cards of a running report only up to its commit', () => {
    const at = (developCommit: string, targetCommit: string) =>
      page({ ...STUDIO_SCENARIOS.running, instance: { ...instance({ ...runningRun(), targetCommit }), developCommit } }).subject.attempt?.cards?.length;
    expect(at(NEXT_COMMIT, NEXT_COMMIT)).toBe(6);
    expect(at('f'.repeat(40), 'b7720e9ac'.padEnd(40, '3'))).toBe(5);
    expect(at('f'.repeat(40), 'e'.repeat(40))).toBeUndefined();
  });

  it.each([['hold', 'hold'], ['owner', 'owner'], ['went-back', 'went-back'], ['nothing', 'nothing'], ['no-check-result', 'no-check-result']] as const)(
    'reads %s from the stored answers', (name, state) => expect(page(STUDIO_SCENARIOS[name]).subject.state).toBe(state));

  it('counts a prepared version as built, checked and tried, without inventing times', () => {
    const { steps, labels } = page(STUDIO_SCENARIOS.owner);
    expect(labels).toEqual(['Done', 'Done', 'Done', 'Done', 'Waiting', 'Open', 'Open', 'Open']);
    expect(steps[0].atUtc).toBe('2026-12-28T11:00:00Z');
    expect(minutes(steps)).toEqual(Array(8).fill(null));
  });

  it('puts a way back on the watch, with its reason and the unchanged hosts', () => {
    const { steps, labels, notice } = page(STUDIO_SCENARIOS['went-back']);
    expect(labels).toEqual(['Done', 'Done', 'Done', 'Done', 'Done', 'Done', 'Failed', 'Unchanged']);
    expect(minutes(steps)).toEqual([null, null, null, null, 18, 3, 21, null]);
    expect(notice?.text).toContain('failed: the push was refused. Studio was not reachable for 1.8 min.');
    expect(notice?.text).not.toContain('/var/lib');
    expect(steps[6].note).toBe('One claim and one push in the test project: 6 runs, 2 failed');
  });

  it('follows a new question about the same commit after a way back', () => {
    const version = snapshot({ next: nextVersion({ askedAtUtc: '2026-12-28T12:40:00Z' }), decision: { result: 'may-start', reason: null, earliestUtc: null, facts: [] } });
    expect(page({ version, records: [wentBackRecord()], instance: instance() }).subject.state).toBe('ready');
  });

  it('keeps waiting for the Owner although the try that asked is recorded as stopped', () => {
    const asked = record({ id: 'asked', startedAtUtc: '2026-12-28T12:39:00Z', endedAtUtc: '2026-12-28T12:41:00Z', toCommit: NEXT_COMMIT, fromCommit: LIVE_COMMIT, outcome: 'stopped-before-switch',
      steps: [{ name: 'Builds', startedAtUtc: null, endedAtUtc: null, outcome: 'failed', note: `${NEXT_COMMIT} waits for the Owner.` }] });
    expect(page({ ...STUDIO_SCENARIOS.owner, records: [asked] }).subject.state).toBe('owner');
  });

  it('separates a red check from a check without a result', () => {
    const red = { ...STUDIO_SCENARIOS.nothing, records: STUDIO_SCENARIOS.nothing.records.slice(2) };
    expect(page(red).subject.state).toBe('stopped');
    expect(page(red).notice?.text).toBe('The full check was red. The live version stays.');
    expect(page(red).labels.slice(1, 4)).toEqual(['Done', 'Failed', 'Not started']);
  });

  it('shows the watch that runs inside the switch step of a report', () => {
    const run = runningRun();
    const steps = [...run.steps.map(step => ({ ...step, state: 'succeeded', finishedAtUtc: '2026-12-28T12:35:00Z' })),
      { name: 'switch', state: 'running', startedAtUtc: '2026-12-28T12:35:00Z', finishedAtUtc: null, message: 'All checks passed. The watch ends in 30 minutes' }];
    const { labels, steps: shown } = page({ ...STUDIO_SCENARIOS.running, instance: instance({ ...run, steps }) });
    expect(labels[5]).toBe('Done');
    expect(shown[6]).toMatchObject({ label: 'Running', seconds: null, note: 'All checks passed. The watch ends in 30 minutes' });
  });

  it('reads a try without reports as silent and takes the closed record over its report', () => {
    expect(page({ ...STUDIO_SCENARIOS.running, instance: instance({ ...runningRun(), state: 'stalled' }) }).labels[2]).toBe('No report');
    const closed = record({ id: 'deploy-running', toCommit: NEXT_COMMIT, startedAtUtc: '2026-12-28T12:24:00Z', endedAtUtc: '2026-12-28T12:40:00Z' });
    const { attempts, subject } = page({ ...STUDIO_SCENARIOS.running, records: [closed] });
    expect(attempts).toHaveLength(1);
    expect(subject.state).toBe('nothing');
  });

  it('does not call a rollout to the hosts a next version', () => {
    const hosts = record({ id: 'hosts', fromCommit: LIVE_COMMIT, toCommit: LIVE_COMMIT, startedAtUtc: '2026-12-28T12:00:00Z', outcome: 'partial', steps: [] });
    const { attempts, subject } = page({ ...STUDIO_SCENARIOS.nothing, records: [hosts, record()] });
    expect(subject.state).toBe('nothing');
    expect(historyRow(attempts[0], LIVE_COMMIT, 'UTC').result).toBe('Hosts incomplete');
    expect(historyRow(attempts[1], LIVE_COMMIT, 'Europe/Berlin')).toMatchObject({ when: 'Mon 28 Dec, 08:00', result: 'Live', cards: 3, outage: '51 s', duration: '2 h 26 min' });
  });

  it('leaves records of project environments out', () => {
    expect(studioAttempts([record({ project: 'Website', environmentId: 'production' })], null)).toEqual([]);
  });

  it('says who holds, why, and which hold Studio cannot end', () => {
    expect(holdNotice(STUDIO_SCENARIOS.hold.version)?.text).toMatch(/^Held by Robin Owner since Mon 28 Dec, 13:20\. Reason: Demo at 15:00\./);
    const waits = (reason: string) => snapshot({ next: nextVersion(), decision: { result: 'wait', reason, earliestUtc: null, facts: [] } });
    expect(holdNotice(waits('two-ways-back'))?.text).toContain('twice within 24 hours');
    expect(holdNotice(waits('hold'))?.text).toContain('file on the Studio server');
    expect(holdNotice(waits('distance'))).toBeNull();
  });

  it('names what needs the Owner and a value that could not be compared', () => {
    const facts = [{ rule: 'roles', subject: 'role catalogue', old: null, new: null }, { rule: 'card', subject: 'AGT-7' }];
    const version = snapshot({ next: nextVersion({ ownerFacts: facts }), decision: { result: 'needs-owner', reason: null, earliestUtc: null, facts }, canWrite: false });
    const { subject, notice } = page({ ...STUDIO_SCENARIOS.owner, version });
    expect(notice).toMatchObject({ title: 'This version waits for the Owner', text: expect.stringContaining('It changes who may do what. AGT-7 asks for the Owner.') });
    const rows = new Map(yourPart(subject, version).map(row => [row.label, row.value]));
    expect(rows.get('Rights, sign-in')).toBe('Could not be compared, counts as changed');
    expect(rows.get('Stored data')).toBe('Unchanged');
  });
});
