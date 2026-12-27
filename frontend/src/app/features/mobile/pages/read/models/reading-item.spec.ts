import { describe, expect, it } from 'vitest';
import type { ReleasePageListItem } from '../../../../release-pages';
import type { ReadingMark } from '../state/reading-memory.store';
import { documentItem, minutesLeft, readingKey, readingOverview, releaseItem, releaseTitle, reportItem, searchReading, versionOf } from './reading-item';

const NOW = new Date(2026, 11, 27, 12);
const PROJECT = { id: 'PROJ-1', name: 'Demo App' };
const ago = (days: number) => new Date(NOW.getTime() - days * 86_400_000).toISOString();

function item(id: string, change: Partial<Parameters<typeof documentItem>[1]> = {}) {
  return documentItem(PROJECT, {
    id, key: null, title: `Title ${id}`, kind: 'concept', updatedAt: ago(30), sentence: '', minutes: 4, questions: 0, current: true, ...change,
  });
}

function release(version: string, days: number) {
  return releaseItem(PROJECT, { release: { releaseId: version, version, commitSha: '', channel: '', createdAtUtc: ago(days) }, cardCount: 2,
    liveIn: [] } satisfies ReleasePageListItem);
}

const mark = (change: Partial<ReadingMark> = {}): ReadingMark =>
  ({ openedAt: ago(1), segment: 'full', textSize: 'medium', progress: 0.5, readVersion: null, answered: [], ...change });

describe('reading overview', () => {
  it('puts each document in one block: continue, questions, new, then by kind; history in none', () => {
    const items = [
      item('started', { questions: 1 }), item('asks', { questions: 2 }), item('fresh', { updatedAt: ago(2) }),
      item('guide', { kind: 'guide' }), item('concept'), item('no-kind', { kind: null }), item('own', { kind: 'journal' }),
      item('history', { current: false }),
    ];
    const overview = readingOverview(items, { [readingKey(items[0])]: mark() }, NOW);

    expect(overview.continued).toEqual({ item: items[0], progress: 0.5 });
    expect(overview.sections.map(section => [section.title, section.items.map(row => row.document!.id)])).toEqual([
      ['With questions for you', ['asks']], ['New', ['fresh']], ['Concepts', ['concept', 'no-kind']], ['Guides', ['guide']],
      ['Journal', ['own']],
    ]);
  });

  it('continues the document opened last and drops one that was read or only opened', () => {
    const items = [item('older'), item('newer'), item('read'), item('peeked')];
    const marks = {
      [readingKey(items[0])]: mark({ openedAt: ago(3) }), [readingKey(items[1])]: mark({ openedAt: ago(2) }),
      [readingKey(items[2])]: mark({ openedAt: ago(1), readVersion: versionOf(items[2].updatedAt) }),
      [readingKey(items[3])]: mark({ openedAt: ago(0), progress: 0.01 }),
    };
    expect(readingOverview(items, marks, NOW).continued?.item).toBe(items[1]);
  });

  it('counts unread documents since the start of yesterday', () => {
    const items = [item('today', { updatedAt: ago(0.1) }), item('yesterday', { updatedAt: ago(1.4) }), item('before', { updatedAt: ago(1.6) }),
      item('seen', { updatedAt: ago(0.2) })];
    const marks = { [readingKey(items[3])]: mark({ readVersion: versionOf(items[3].updatedAt) }) };
    expect(readingOverview(items, marks, NOW).newSinceYesterday).toBe(2);
  });

  it('shows at most three new releases per project and none older than seven days; the search finds them all', () => {
    const items = [1, 2, 3, 4, 9].map(day => release(`1.${day}`, day));
    const sections = readingOverview(items, {}, NOW).sections;
    expect(sections).toHaveLength(1);
    expect(sections[0].items.map(row => row.title)).toEqual([1, 2, 3].map(day => `What changed in version 1.${day}`));
    expect(searchReading(items, 'version').items).toHaveLength(5);
  });
});

describe('reading search', () => {
  it('needs every word in title or sentence and lists history last', () => {
    const items = [item('a', { title: 'Hosting now', current: false, updatedAt: ago(1) }), item('b', { title: 'New hosting', sentence: 'It works now.' }),
      item('c', { title: 'Hosting' })];
    expect(searchReading(items, ' NOW hosting ').items.map(row => row.document!.id)).toEqual(['b', 'a']);
  });

  it('says when there are more than it shows', () => {
    const found = searchReading(Array.from({ length: 51 }, (_, index) => item(`d${index}`)), 'title');
    expect([found.items.length, found.more]).toEqual([50, true]);
  });
});

describe('reading items', () => {
  it('never shows a commit id as a version', () => {
    expect(releaseTitle({ version: '0a1b2c3d4e', createdAtUtc: '2026-12-09T12:00:00Z' })).toBe('What changed on 9 December');
    expect(releaseTitle({ version: 'v2.4.0', createdAtUtc: '2026-12-09T12:00:00Z' })).toBe('What changed in version 2.4.0');
  });

  it('describes a report by its first plain sentence', () => {
    const report = { id: 'r1', teamMemberId: 'qa', publishedAtUtc: ago(1), state: 'published', statusReason: '**All** passed. More.', openItems: [] };
    expect(reportItem('ws', report, 'Quality')).toMatchObject({ path: ['reports', 'ws', 'r1'], title: 'Report from Quality', sentence: 'All passed.' });
    expect(reportItem('ws', { ...report, statusReason: undefined }, null)).toMatchObject({ title: 'Report of a team member', sentence: 'No open points.' });
  });

  it('never promises less than a minute', () => {
    expect([minutesLeft(8, 0), minutesLeft(8, 0.5), minutesLeft(8, 0.999)]).toEqual([8, 4, 1]);
  });
});
