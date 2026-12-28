import { describe, expect, it } from 'vitest';
import type { TodayNeed } from './today-text';
import { todayTopic } from './today-topic';

const need = (title: string, occurrenceId: string | null): TodayNeed => ({ id: title, title, why: 'It waits.', occurrenceId, link: { page: 'decide', subPath: [] } });

describe('todayTopic (AGT-5595)', () => {
  it('numbers only what is a question, in the order of the text', () => {
    const topic = todayTopic({ id: 'r', name: 'Rowan', role: 'chief-of-staff', handle: '@r', project: 'P' }, {
      headline: 'Three things need you today', lead: 'Everything else runs.', others: '2 other decisions can wait', stale: true, operations: null, goals: [],
      needs: [need('Move?', 'q|1'), need('May the team keep working?', null), need('Which color?', 'q|2')],
      changes: [{ id: 'version', text: 'Version 96 is live.', link: { page: 'now', subPath: [] }, member: null }],
    });
    expect(topic.questions).toEqual([{ id: 'q|1', title: 'Move?' }, { id: 'q|2', title: 'Which color?' }]);
    expect(topic.text).toBe('Three things need you today.\nEverything else runs.\nSome parts of the page are older or could not be read.\n'
      + 'Question 1: Move? It waits.\nMay the team keep working? It waits.\nQuestion 2: Which color? It waits.\n2 other decisions can wait.\n'
      + 'What has changed since the last visit:\n- Version 96 is live.');
  });
});
