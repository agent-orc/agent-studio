import type { JournalEntry, JournalPage } from '../models/journal.model';

/** The time the fixtures count from: 28 December 2026, 12:00 UTC. */
export const JOURNAL_NOW = '2026-12-28T12:00:00Z';
/** The last visit in the fixtures: the first two entries are newer. */
export const JOURNAL_SINCE = '2026-12-27T18:40:00Z';

const PICTURE = '/api/tasks/DEMO-41/screenshot?path=board/';

function entry(id: string, kind: JournalEntry['kind'], at: string, title: string, more: Partial<JournalEntry> = {}): JournalEntry {
  return {
    id, kind, at, projectId: 'PROJ-001', project: 'Fixture Project', title, fullTitle: title, sentence: null, fullSentence: null,
    responsible: null, links: [], ...more,
  };
}

const LONG_QUESTION = 'Should the websites move to the second server before the holidays or after the yearly backup check?';

export function journalEntriesFixture(): JournalEntry[] {
  return [
    entry('deploy:d-96', 'changed', '2026-12-28T09:40:00Z', 'The board shows which card waits for a host', {
      sentence: 'A waiting card now names the host it needs.', fullSentence: 'A waiting card now names the host it needs.',
      responsible: 'Release lead',
      links: [{ kind: 'card', id: 'DEMO-41', label: 'DEMO-41' }, { kind: 'deploy', id: 'd-96', label: 'Version 4.6' }],
      cards: [{ key: 'DEMO-38', title: 'Shorter build of the start page' }, { key: 'DEMO-40', title: 'Dates in the list follow the time zone' }],
      picture: {
        cardKey: 'DEMO-41',
        pair: {
          view: 'Board', width: 1440, theme: 'light',
          before: { path: 'results/board/before-1440-light.png', url: PICTURE + 'before-1440-light.png', width: 1440, height: 900 },
          after: { path: 'results/board/after-1440-light.png', url: PICTURE + 'after-1440-light.png', width: 1440, height: 900 },
          marks: [{ number: 1, rect: { x: 36, y: 14, width: 28, height: 16 }, before: 'Only the word "Waiting"', after: 'The name of the host' }],
        },
      },
    }),
    entry('decision:card|DEMO-52|0', 'waits', '2026-12-28T07:15:00Z', 'Should the websites move to the second server before the…', {
      fullTitle: LONG_QUESTION, sentence: 'Both servers are ready.', fullSentence: 'Both servers are ready.',
      links: [{ kind: 'decision', id: 'card|DEMO-52|0', label: 'Decide' }, { kind: 'card', id: 'DEMO-52', label: 'DEMO-52' }],
    }),
    entry('improvement:PROJ-001:DEMO-30', 'learned', '2026-12-27T06:05:00Z', 'Builds run once for each card', {
      sentence: 'A build ran twice for the same change.', fullSentence: 'A build ran twice for the same change.', responsible: 'human:Sam',
      links: [{ kind: 'card', id: 'DEMO-30', label: 'DEMO-30' }, { kind: 'document', id: 'docs/builds.md', label: 'docs/builds.md' }],
      result: {
        label: 'Builds while coding', before: 29.4, after: 18.1, target: 20, outcome: 'better', reason: 'The value fell by 38 percent.',
        lesson: { decision: 'standard', reason: 'It holds for two weeks.', standardText: 'A check builds only the projects that changed.',
          documentPath: 'docs/builds.md', followUpCard: null },
      },
    }),
    entry('milestone:PROJ-001:MS-7', 'changed', '2026-12-26T15:20:00Z', 'The first team works without a break', {
      sentence: 'Seven days passed without a stop of the team.', fullSentence: 'Seven days passed without a stop of the team.', responsible: 'Team lead',
      links: [{ kind: 'milestone', id: 'MS-7', label: 'MS-7' }, { kind: 'decision-record', id: 'DEC-DEMO-7', label: 'DEC-DEMO-7' }], cards: [],
    }),
    entry('quick:PROJ-001:DEMO-33', 'changed', '2026-12-26T10:02:00Z', 'Wider search field', {
      responsible: 'human:Sam', takenBack: true, links: [{ kind: 'card', id: 'DEMO-33', label: 'DEMO-33' }], cards: [],
    }),
    entry('improvement:PROJ-001:DEMO-21', 'learned', '2026-12-25T06:05:00Z', 'Reviews start without a wait', {
      links: [{ kind: 'card', id: 'DEMO-21', label: 'DEMO-21' }],
      result: { label: 'Wait for review', before: 11.2, after: 12.6, target: 6, outcome: 'worse', reason: 'The value rose by 13 percent.', lesson: null },
    }),
    entry('deploy:d-95', 'changed', '2026-12-24T16:05:00Z', 'Version 4.5', {
      responsible: 'Release lead', links: [{ kind: 'deploy', id: 'd-95', label: 'Version 4.5' }], cards: [],
    }),
  ];
}

export function journalPageFixture(entries: readonly JournalEntry[] = journalEntriesFixture(), more: Partial<JournalPage> = {}): JournalPage {
  return {
    entries, next: null, unread: null,
    steps: [
      { id: 'fault', count: 4 }, { id: 'cause', count: 0 }, { id: 'proposal', count: 3 }, { id: 'trial', count: 2 },
      { id: 'result', count: 5 }, { id: 'standard', count: 1 },
    ],
    ...more,
  };
}
