import { describe, expect, it } from 'vitest';
import type { LiveFigure } from './round-figures';
import { cardKeys, dayBefore, entryOf, filled, madeBy, objectionsTo, oldFigures, pageText, reasonText, roundTime, roundTitle, runStateOf, sourceLinks } from './round-page';
import type { RoundProject } from './round-project';
import type { RoundEntry, RoundRun, RoundStoredText } from './round-record';

const PROJECT: RoundProject = { id: 'PROJ-1', name: 'One', shortCode: 'ONE', workspaceId: 'ws', workspaceName: 'W', segment: 'one' };

function text(over: Partial<RoundStoredText> = {}): RoundStoredText {
  return {
    writtenAtUtc: '2026-12-28T06:40:00Z', say: '{f:bugs.open} bugs are open.', mark: 'proven', details: ['One is new.'],
    sources: [{ kind: 'card', ref: 'ONE-1' }], questions: [], decisionNotes: [], facts: [{ id: 'bugs.open', value: '4' }], ...over,
  };
}
function entry(over: Partial<RoundEntry> = {}): RoundEntry {
  return { roleId: 'quality-lead', instanceId: 'I1', state: 'written', changedAtUtc: '2026-12-28T06:40:00Z', text: text(), ...over };
}
function run(state: string, over: { finished?: string | null; reason?: string; by?: string } = {}): RoundRun {
  const finishedAtUtc = over.finished === undefined ? '2026-12-28T07:30:00Z' : over.finished;
  return { finishedAtUtc, startedBy: over.by ? { kind: 'person', name: over.by } : { kind: 'schedule', name: 'schedule' },
    members: [{ instanceId: 'I1', state, finishedAtUtc, tokens: 13_520, skills: ['morning-round', 'quality-report'], reason: over.reason ?? null }] };
}

describe('the words of a stored text', () => {
  it('puts the stored values into the placeholders and never shows one', () => {
    expect(filled('{f:a} and {f:b.c-1}, {f:gone}', [{ id: 'a', value: '4' }, { id: 'b.c-1', value: '7.1 h' }])).toBe('4 and 7.1 h, –');
  });

  it('shows the four parts of a report, else the main sentence and the details', () => {
    const report = { title: '{f:bugs.open} open bugs', parts: { happened: 'a', reason: 'b', next: 'c', unknown: 'd' } };
    expect(pageText(text({ report }))).toMatchObject({ headline: '4 open bugs', parts: [
      { title: 'What happened', text: 'a' }, { title: 'Why', text: 'b' }, { title: 'What I do next', text: 'c' }, { title: 'What I do not know', text: 'd' }] });
    expect(pageText(text())).toMatchObject({ headline: '4 bugs are open.', parts: [{ title: null, text: '4 bugs are open.' }, { title: null, text: 'One is new.' }] });
  });

  it('names every card once, also those of the prepared questions', () => {
    const questions = [{ question: 'q', answer: 'a', mark: 'derived' as const, sources: [{ kind: 'card', ref: 'ONE-2' }, { kind: 'card', ref: 'ONE-1' }, { kind: 'goal', ref: 'G' }] }];
    expect(cardKeys(pageText(text({ questions })))).toEqual(['ONE-1', 'ONE-2']);
    expect(cardKeys(null)).toEqual([]);
  });
});

describe('objections', () => {
  const objection = { toInstanceId: 'I2', text: '{f:bugs.open} bugs are missing.', sources: [{ kind: 'card', ref: 'ONE-9' }], facts: [{ id: 'bugs.open', value: '5' }] };
  const answer = { date: '2026-12-28', members: [
    entry({ text: text({ objection }) }), entry({ instanceId: 'I2', roleId: 'chief-of-staff', text: text({ objection: null }) }),
    entry({ instanceId: 'I3', roleId: 'review-lead', state: 'failed', text: null }),
  ] };

  it('stand with the member they are about and keep their own values', () => {
    expect(objectionsTo(answer, 'I2')).toEqual([{ roleId: 'quality-lead', instanceId: 'I1', text: '5 bugs are missing.', sources: objection.sources }]);
    expect(objectionsTo(answer, 'I1')).toEqual([]);
    expect(objectionsTo(null, 'I2')).toEqual([]);
    expect(cardKeys(pageText(text()), objectionsTo(answer, 'I2'))).toEqual(['ONE-1', 'ONE-9']);
  });
});

describe('the day of the round', () => {
  it('names an earlier day in the heading', () => {
    expect(roundTitle('2026-12-28', '2026-12-28')).toBe('Morning round');
    expect(roundTitle(null, '2026-12-28')).toBe('Morning round');
    expect(roundTitle('2026-12-25', '2026-12-28')).toBe('Round of Friday');
    expect(roundTitle('2026-12-21', '2026-12-28')).toMatch(/^Round of Monday,? 21 December$/);
    expect(dayBefore('2026-03-01', 1)).toBe('2026-02-28');
  });

  it('gives the time of the newest text', () => {
    const now = new Date('2026-12-28T08:00:00Z');
    expect(roundTime({ date: '2026-12-28', members: [entry()] }, now)).toMatch(/^Written today, \d\d:40$/);
    expect(roundTime({ date: null, members: [] }, now)).toBe('No text yet');
  });
});

describe('runStateOf', () => {
  it('follows the entry while there are no runs', () => {
    expect(runStateOf(entry(), [], 'I1', true).kind).toBe('normal');
    expect(runStateOf(entry({ state: 'running', text: null }), [], 'I1', true).kind).toBe('running');
    expect(runStateOf(entry({ state: 'running', text: null }), [], 'I1', false).kind, 'a session of an earlier day').toBe('normal');
    expect(runStateOf(entry({ state: 'failed', text: null, reason: 'no-host' }), [], 'I1', true))
      .toEqual({ kind: 'failed', reason: 'No host could take the session in time.', atUtc: '2026-12-28T06:40:00Z' });
    expect(runStateOf(null, [], 'I1', true).kind).toBe('normal');
  });

  it('sees a later run that keeps the text of the day', () => {
    expect(runStateOf(entry(), [run('waiting', { finished: null })], 'I1', true).kind).toBe('running');
    expect(runStateOf(entry(), [run('failed', { reason: 'weekly-budget-used-up' })], 'I1', true)).toMatchObject({ kind: 'failed', atUtc: '2026-12-28T07:30:00Z' });
    expect(runStateOf(entry(), [run('failed', { finished: '2026-12-28T06:00:00Z' })], 'I1', true).kind, 'the text came after it').toBe('normal');
    expect(runStateOf(entry(), [run('waiting', { finished: null })], 'I2', true).kind, 'another member').toBe('normal');
  });

  it('never shows a code as a reason', () => {
    expect(reasonText('brand-new-code')).toBe('The session ended without a text.');
    expect(reasonText('The host was switched off.')).toBe('The host was switched off.');
  });
});

describe('madeBy', () => {
  it('takes the newest run that wrote a text', () => {
    expect(madeBy([run('failed', { by: 'kim' }), run('written')], 'I1')).toEqual({ by: 'the schedule', tokens: '13,520 tokens', skills: ['morning-round', 'quality-report'] });
    expect(madeBy([run('written', { by: 'kim' })], 'I1')?.by).toBe('kim');
    expect(madeBy([run('failed')], 'I1')).toBeNull();
  });
});

describe('oldFigures', () => {
  const live = (facts: Record<string, string>) => ({ facts }) as unknown as LiveFigure;

  it('compares the values of a text with the live figure', () => {
    expect(oldFigures(text(), live({ 'bugs.open': '6' }))).toEqual([{ id: 'bugs.open', words: 'Open bugs', then: '4', now: '6' }]);
    expect(oldFigures(text(), live({ 'bugs.open': '4' }))).toEqual([]);
    expect(oldFigures(text({ facts: [{ id: 'goal.G.steps', value: '3' }] }), live({ 'bugs.open': '6' }))).toEqual([]);
    expect(oldFigures(text(), null)).toEqual([]);
  });
});

describe('sourceLinks', () => {
  const links = (sources: { kind: string; ref: string }[]) => sourceLinks(sources, { project: PROJECT, memberId: 'I1',
    cards: [{ key: 'ONE-1', lane: '5-human-review' } as never] });

  it('leads to the page of each source and shows the lane of a card', () => {
    const [card, unknownCard, goal, deploy, report, figure, round] = links([
      { kind: 'card', ref: 'ONE-1' }, { kind: 'card', ref: 'ONE-9' }, { kind: 'goal', ref: 'GOAL-1' }, { kind: 'deploy', ref: 'run-1' },
      { kind: 'report', ref: 'TMR-1' }, { kind: 'figure', ref: 'environment:demo' }, { kind: 'figure', ref: 'round' }]);
    expect(card).toMatchObject({ label: 'ONE-1', href: expect.stringMatching(/#\/tasks\/ONE-1$/), lane: { tone: 'human-review' } });
    expect(unknownCard.lane).toBeNull();
    expect(goal.href).toMatch(/#\/goals\/PROJ-1\/GOAL-1$/);
    expect(deploy.href).toMatch(/#\/projects\/PROJ-1\/deploy$/);
    expect(report.href).toContain('report=TMR-1');
    expect(figure.href).toMatch(/deploy\?view=operations$/);
    expect(round.href).toBeNull();
  });

  it('lists a page once', () => {
    expect(links([{ kind: 'figure', ref: 'environments' }, { kind: 'figure', ref: 'environment:demo' }])).toHaveLength(1);
  });
});

it('finds the entry of a member by its instance, so a new member never gets the text of the one before', () => {
  const answer = { date: '2026-12-28', members: [entry()] };
  expect(entryOf(answer, 'I1')).toBe(answer.members[0]);
  expect(entryOf(answer, 'I2')).toBeNull();
  expect(entryOf(null, 'I1')).toBeNull();
});
