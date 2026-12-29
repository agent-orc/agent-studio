import { describe, expect, it } from 'vitest';
import type { NowResponse, NowRunningCard } from './now.model';
import {
  dayViews, openChangesLine, providerName, recoveryLine, resetLine, reviewLine, surenessLine, technologyRows, technologyTitle, versionLine, waitingLine,
  workLine,
} from './now-text';

const NOW = new Date('2026-12-27T09:00:00Z');
const BERLIN = 'Europe/Berlin';
const CARD: NowRunningCard = {
  key: 'AGT-1', title: 'Card', project: 'Agent Studio', step: 'review', minutes: 6,
  steps: [
    { step: 'coding', startedAt: '2026-12-26T22:30:00Z', endedAt: '2026-12-27T08:54:00Z' },
    { step: 'review', startedAt: '2026-12-27T08:54:00Z', endedAt: null },
  ],
};

describe('now-text', () => {
  it('names the step, and leaves out a time nobody recorded', () => {
    expect(workLine(CARD)).toBe('Review for 6 minutes');
    expect(workLine({ ...CARD, step: 'merge', minutes: null })).toBe('Merge');
  });

  it('names the local dates, scales against the best day and marks today', () => {
    const days = dayViews([{ date: '2026-12-25', finished: 0 }, { date: '2026-12-26', finished: 8 }, { date: '2026-12-27', finished: 1 }]);
    expect(days.map(day => day.short)).toEqual(['Fri', 'Sat', 'Today']);
    expect(days.map(day => day.percent)).toEqual([0, 100, 13]);
    expect(days.map(day => day.text)).toEqual(['Friday: 0 cards finished', 'Saturday: 8 cards finished', 'Today: 1 card finished']);
    expect(days.map(day => `${day.finished} ${day.when}`)).toEqual(['0 on Friday', '8 on Saturday', '1 today']);
    expect(dayViews([{ date: '2026-12-27', finished: 0 }])[0].percent).toBe(0);
  });

  it('shows times in the zone of the workspace', () => {
    const row = { provider: 'claude', usedPercent: 10, resetsAt: '2026-12-29T12:00:00Z' };
    expect(resetLine(row, NOW, BERLIN)).toBe('Starts again on Tuesday, 13:00');
    expect(resetLine({ ...row, resetsAt: '2026-12-27T12:00:00Z' }, NOW, BERLIN)).toBe('Starts again today at 13:00');
    expect(resetLine({ ...row, resetsAt: null }, NOW, BERLIN)).toBeNull();
    expect(versionLine({ name: '1', switchedAt: '2026-12-27T06:00:00Z', healthy: true }, NOW, BERLIN)).toBe('live since today, 07:00');
    expect(versionLine({ name: '1', switchedAt: null, healthy: null }, NOW, BERLIN)).toBeNull();
  });

  it('tells review and recovery in words', () => {
    expect([null, 0, 1, 4].map(reviewLine)).toEqual([
      'Not available right now.', 'No card is in review.', '1 card is in review.', '4 cards are in review.']);
    expect([null, 0].map(recoveryLine)).toEqual(['Not available right now.', 'Nothing to recover.']);
    expect(recoveryLine(1)).toMatch(/^1 unsaved change found after a restart\./);
    expect(recoveryLine(2)).toMatch(/^2 unsaved changes found/);
  });

  it('says how sure a live version is, and marks an estimate', () => {
    const row = { project: 'Website', target: 'Beta', percent: 97, open: 3, estimate: false, lastFullCheckAt: '2026-12-27T08:15:00Z' };
    expect(surenessLine(row)).toBe('97 % sure');
    expect(surenessLine({ ...row, percent: 90, estimate: true })).toBe('90 % sure, estimate');
    expect(surenessLine({ ...row, percent: null })).toBe('Not counted yet');
    expect(surenessLine({ ...row, coveredDays: 23 })).toBe('97 % sure, test runs of 23 days');
    expect(surenessLine({ ...row, percent: 90, estimate: true, coveredDays: 1 })).toBe('90 % sure, estimate, test runs of 1 day');
    expect(surenessLine({ ...row, coveredDays: null })).toBe('97 % sure');
    expect(openChangesLine(row, NOW, BERLIN)).toBe('3 open changes. Last full check today at 09:15.');
    expect(openChangesLine({ ...row, open: 1, lastFullCheckAt: '2026-12-26T08:15:00Z' }, NOW, BERLIN))
      .toBe('1 open change. Last full check on Saturday, 09:15.');
    expect(openChangesLine({ ...row, open: 0, lastFullCheckAt: null }, NOW, BERLIN)).toBe('No open change. No full check yet.');
  });

  it('keeps the name of an unknown provider readable', () => {
    expect(providerName('codex')).toBe('Codex');
    expect(providerName('newcli')).toBe('Newcli');
  });

  const ANSWER: NowResponse = {
    at: NOW.toISOString(), timeZone: BERLIN, health: { state: 'good', problems: [] }, counts: null, days: null, running: null,
    version: { name: '96', switchedAt: '2026-12-27T04:48:00Z', healthy: true },
    subscriptions: [{ provider: 'claude', usedPercent: 1, resetsAt: null }, { provider: 'codex', usedPercent: 1, resetsAt: null }], unavailable: [],
  };

  it('says that the technology works only when a fresh answer knows it', () => {
    expect(technologyTitle(ANSWER, false)).toBe('The technology works');
    expect(technologyTitle(ANSWER, true)).toBe('The technology worked at the last check');
    expect(technologyTitle({ ...ANSWER, unavailable: ['health'] }, false)).toBe('Some checks do not answer');
    expect(technologyTitle({ ...ANSWER, health: { state: 'broken', problems: [] }, unavailable: ['health'] }, false)).toBe('Something is broken');
  });

  it('lists the technology and names what nobody measures', () => {
    const servers = { tone: 'success', text: 'All four servers are fine.' } as const;
    const rows = technologyRows(ANSWER, NOW, servers);
    expect(rows.map(row => `${row.name}: ${row.text}`)).toEqual([
      'Websites: Not measured', 'Studio: Version 96, live since today, 05:48', 'Servers: All four servers are fine.',
      'Connection to the providers: Claude and Codex answer',
    ]);
    expect(rows.map(row => row.servers === true)).toEqual([true, true, true, false]);
    // A person who may not see the servers gets no links.
    expect(technologyRows(ANSWER, NOW, null).map(row => [row.name, row.servers])).toEqual([
      ['Websites', undefined], ['Studio', undefined], ['Test server', undefined], ['Connection to the providers', undefined]]);
    expect(technologyRows({ ...ANSWER, version: { ...ANSWER.version!, healthy: false }, subscriptions: [] }, NOW, servers).map(row => row.tone))
      .toEqual(['neutral', 'danger', 'success', 'neutral']);
  });

  it('says how many cards of the line wait for a decision', () => {
    expect(waitingLine(0, 3)).toBeNull();
    expect(waitingLine(11, 7)).toBe('A line is normal. 7 of the 11 cards wait for a decision from you, the others for a free place.');
    expect(waitingLine(3, 4)).toBe('A line is normal. 4 cards wait for a decision from you.');
    expect(waitingLine(3, 0)).toBe('A line is normal. No card waits for a decision from you.');
    expect(waitingLine(3, null)).toContain('not available');
  });
});
