import { describe, expect, it } from 'vitest';
import type { DecideQuestion } from '../../decide';
import { chiefOfStaff, memberTopic, questionTopic, talkPerson, talkText, teamTopic } from './talk-topic';
import type { TeamBrief, TeamMember } from './team-brief';

const NOW = new Date('2026-12-28T09:00:00Z');
const member = (id: string, name: string, role: string, answers = true): TeamMember => ({
  id, name, role, department: 'team', state: 'working', lastRun: { at: '2026-12-28T07:00:00Z', text: 'All is ready.' },
  ...(answers ? { chat: { handle: `@${id}`, projectName: 'Website' } } : {}),
});
const ROWAN = member('rowan', 'Rowan', 'Chief of staff');
const SAM = member('sam', 'Sam', 'Release manager');
const BRIEF: TeamBrief = {
  team: { state: 'working', canRenew: true, members: 2, workingMembers: 2 }, members: [SAM, ROWAN],
  goals: [{ project: 'P', projectName: 'Website', key: 'G1', title: 'A new version every day', kind: 'goal', state: 'running', steps: 4, stepsDone: 2,
    responsible: { name: 'Sam', filled: true, instanceId: 'sam' } }],
  activity: [{ at: '2026-12-28T07:00:00Z', member: 'sam', text: 'The server is ready.' }, { at: '2026-12-27T07:00:00Z', member: 'gone', text: 'Old.' }],
};

describe('the topic of a conversation (AGT-5595)', () => {
  it('needs a member who can answer', () => {
    expect(talkPerson(member('noah', 'Noah', 'Reliability engineer', false))).toBeNull();
    expect(chiefOfStaff({ ...BRIEF, members: [SAM] })).toBeNull();
    expect(chiefOfStaff(BRIEF)).toEqual({ id: 'rowan', name: 'Rowan', role: 'chief-of-staff', handle: '@rowan', project: 'Website' });
  });

  it('gives a question its number, the choices and the project it was asked in', () => {
    const person = talkPerson(SAM, SAM.chat, 'Other')!;
    const question = { item: { occurrenceId: 'q|1' }, kind: 'card', title: 'When do we move?', text: 'It takes one hour.', facts: [{ label: 'Goal', value: 'Move' }],
      options: [{ id: 'fri', label: 'Friday', text: 'Few visitors.', recommended: true }, { id: 'mon', label: 'Monday' }] } as unknown as DecideQuestion;
    const topic = questionTopic(person, question, { why: 'Only you decide.', waits: null, due: null });
    expect(topic).toMatchObject({ place: 'question', title: 'When do we move?', questions: [{ id: 'q|1', title: 'When do we move?' }], person: { project: 'Other' } });
    expect(topic.text).toBe('Question 1: When do we move?\nIt takes one hour.\nWhy the Owner is asked: Only you decide.\n'
      + 'Possible answers:\n- Friday. Recommended by Sam. Few visitors.\n- Monday.\nWhat else is known:\n- Goal: Move');
  });

  it('tells the whole team, or one member with its own results and goals', () => {
    const team = teamTopic(chiefOfStaff(BRIEF)!, BRIEF, NOW).text;
    expect(team).toContain('Sam, Release manager: Works. Last result: All is ready.');
    expect(team).toContain('- Sam: The server is ready.\n- A former member: Old.');
    expect(team).toContain('A new version every day: On track, 2 of 4 steps, answers for it: Sam');
    const own = memberTopic(talkPerson(ROWAN)!, ROWAN, BRIEF, NOW, 'Keeps the overview.');
    expect(own.title).toBe('The work of Rowan');
    expect(own.text).toContain('Purpose: Keeps the overview.');
    expect(own.text).not.toMatch(/server|version/);
  });

  it('stays below the limit of the server', () => {
    expect(talkText('x'.repeat(13_000), null, '')).toHaveLength(12_000);
  });
});
