import { describe, expect, it } from 'vitest';
import type { RoundPageText } from './round-page';
import { pageText } from './round-page-text';
import { ROUND_ROLES } from './round-role';
import type { RoundSeat } from './round-seat';

const project = { id: 'P-1', name: 'Website', shortCode: 'WEB', workspaceId: 'ws', workspaceName: 'W', segment: 'website' };
const now = new Date(2026, 11, 28, 9, 10);
const seat: RoundSeat = {
  role: ROUND_ROLES[3],
  figure: { state: 'ready', value: {
    value: '4', unit: '', note: '2 new', tone: 'plain', rowsTitle: 'Open bugs', more: { label: 'Open', route: '/x' }, facts: {}, readAt: 0,
    rows: [{ id: '1', label: 'WEB-31', route: '/tasks/WEB-31', text: 'Sign-in fails', meta: '3 days', state: { label: 'New', tone: 'danger' } }],
  } },
  member: { state: 'ready', value: {
    id: 'TMI-4', name: 'Jordan', line: null, portraitUrl: null,
    report: { state: 'ready', value: { id: 'R', sentence: 'Two new bugs.', date: 'Today, 07:45', publishedAtUtc: '2026-12-28T06:45:00Z', age: null, status: { label: 'Bad', tone: 'danger' } } },
  } },
};

const written: RoundPageText = {
  headline: 'Sign-in is the weak spot.', mark: 'proven', sources: [], writtenAtUtc: '2026-12-28T06:45:00Z',
  parts: [{ title: 'Why', text: 'Two bugs have no test.' }, { title: null, text: 'Both are in review.' }],
  questions: [{ question: 'Which bug is worse?', answer: 'WEB-31.', mark: 'derived', sources: [] }],
};

describe('pageText', () => {
  it('holds what the page shows', () => {
    const text = pageText(seat, project, null, now);
    expect(text).toContain('Project: Website');
    expect(text).toContain('28 December 2026');
    expect(text).toContain('Open bugs: 4 (2 new)');
    expect(text).toContain('Latest report, Today, 07:45, status Bad: Two new bugs.');
    expect(text).toContain('- WEB-31 | Sign-in fails | 3 days | New');
  });

  it('holds the written report instead of the team report while the page shows one', () => {
    const text = pageText(seat, project, written, now);
    expect(text).toMatch(/Report, written .*28 December 2026.*: Sign-in is the weak spot\./);
    expect(text).toContain('Why: Two bugs have no test.\nBoth are in review.');
    expect(text).toContain('Question: Which bug is worse?\nAnswer: WEB-31.');
    expect(text).not.toContain('Latest report');
    expect(text).toContain('- WEB-31 | Sign-in fails | 3 days | New');
  });

  it('names a part that is missing instead of leaving it out', () => {
    const text = pageText({ ...seat, figure: { state: 'failed' }, member: { state: 'loading' } }, project, null, now);
    expect(text).toContain('Open bugs: not available on the page');
    expect(text).toContain('Latest report: not available on the page');
  });

  it('stays below the limit of the server', () => {
    const long = { ...seat, figure: { state: 'ready' as const, value: { value: '', unit: '', note: 'x'.repeat(20_000), tone: 'plain' as const, rowsTitle: '', rows: [], more: { label: '', route: '' }, facts: {}, readAt: 0 } } };
    expect(pageText(long, project, null, now)).toHaveLength(12_000);
  });
});
