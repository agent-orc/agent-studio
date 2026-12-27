import type { OpinionGroupEvent } from 'coding-agent-chat/core';
import type { RegistryWorkspaceListItem } from '../../models/task.model';
import { ownerDecisionLabel, teamEditorHref } from './chat-opinion';
import { buildOrchestratorConversationEvents } from './components/orchestrator-side-sheet/orchestrator-side-sheet.util';
import type { ChatOpinionGroup, OrchestratorChatTurn } from './models/orchestrator.model';

const member = (id: string, name: string) => ({ instanceId: id, handle: `@${name.toLowerCase()}`, name, role: 'Reviewer' });

const turns: OrchestratorChatTurn[] = [
  { id: 'q1', ts: '2026-12-20T10:00:00Z', role: 'user', text: 'Ship it?' },
  { id: 'a1', ts: '2026-12-20T10:00:10Z', role: 'orchestrator', text: 'Yes, ship it.', memberInstanceId: 'm-1', memberName: 'Avery' },
  { id: 'o1', ts: '2026-12-20T10:00:20Z', role: 'orchestrator', text: 'No, wait.', memberInstanceId: 'm-2', memberName: 'Blake',
    opinion: { role: 'second-opinion', questionTurnId: 'q1', decisionId: 'DEC-DF-1', turns: 2 } },
  { id: 'd1', ts: '2026-12-20T10:00:30Z', role: 'orchestrator', text: 'Blake is right.', memberInstanceId: 'm-3', memberName: 'Casey',
    opinion: { role: 'dispute', questionTurnId: 'q1', decisionId: 'DEC-DF-1', turns: 3 } },
];

function group(change: Partial<ChatOpinionGroup> = {}): ChatOpinionGroup {
  return {
    decisionId: 'DEC-DF-1', kind: 'answer', questionTurnId: 'q1', answerTurnId: 'a1', question: 'Ship it?',
    at: '2026-12-20T10:00:15Z', state: 'done', outcome: 'dissent', choice: 'no', expectedSteps: 6, minTurns: 2, maxTurns: 3,
    canOverride: true, options: [{ id: 'yes', label: 'Yes' }, { id: 'no', label: 'No' }],
    opinions: [
      { role: 'first', turnId: 'a1', member: member('m-1', 'Avery'), text: 'Yes, ship it.', status: 'done', blind: false,
        verdict: { position: 'Ship.', stance: 'yes' } },
      { role: 'second-opinion', turnId: 'o1', member: member('m-2', 'Blake'), text: 'No, wait.', status: 'done', blind: true,
        verdict: { position: 'Wait.', stance: 'no' } },
    ],
    decision: { role: 'dispute', turnId: 'd1', member: member('m-3', 'Casey'), text: 'Blake is right.', status: 'done', blind: false,
      verdict: { position: 'Wait for the fix.', stance: 'no' } },
    ...change,
  };
}

const events = (transcript: OrchestratorChatTurn[], groups: ChatOpinionGroup[], editor = '') =>
  buildOrchestratorConversationEvents(transcript, [], [], 'Demo', 'test', true, [], groups, editor);

describe('second opinions in the conversation', () => {
  it('shows one group in place of the first answer and hides the independent turns', () => {
    const projected = events(turns, [group()]);
    expect(projected.map(event => event.id)).toEqual(['q1', 'a1']);
    const shown = projected[1] as OpinionGroupEvent;
    expect(shown.kind).toBe('opinion.group');
    expect(shown.outcome).toBe('dissent');
    expect(shown.opinions.map(opinion => [opinion.author.name, opinion.text, opinion.blind]))
      .toEqual([['Avery', 'Yes, ship it.', false], ['Blake', 'No, wait.', true]]);
    expect(shown.decision?.author.name).toBe('Casey');
    expect(shown.decision?.text).toContain('Wait for the fix.');
  });

  it('names the owner override and its lesson in the group', () => {
    const overridden = { choice: 'yes', reason: 'The customer accepts it.', at: '2026-12-20T11:00:00Z', lessonRecorded: true };
    const replaced = events(turns, [group({ choice: 'yes', overridden: { ...overridden, replaces: 'no' } })])[1] as OpinionGroupEvent;
    expect(replaced.decision?.author.name).toBe('Casey');
    expect(replaced.decision?.text).toContain('Overridden by the owner · lesson recorded');
    expect(replaced.decision?.text).toContain('The customer accepts it.');

    const open = events(turns, [group({ decision: null, choice: 'yes', overridden })])[1] as OpinionGroupEvent;
    expect(open.decision?.author.name).toBe('Owner');
    expect(open.decision?.text).toContain('Decided by the owner · lesson recorded');
    expect(ownerDecisionLabel({ ...overridden, lessonRecorded: false, replaces: 'no' })).toBe('Overridden by the owner');
  });

  it('keeps the message of a proposal and places its group after it', () => {
    const projected = events(turns, [group({ kind: 'proposal' })]);
    expect(projected.map(event => [event.id, event.kind])).toEqual([
      ['q1', 'message.user'], ['a1', 'message.orchestrator'], ['opinion:DEC-DF-1', 'opinion.group'],
    ]);
  });

  it('keeps independent answers readable when no group is returned', () => {
    expect(events(turns, []).map(event => event.id)).toEqual(['q1', 'a1', 'o1', 'd1']);
  });

  it('links a missing giver to the team editor', () => {
    const href = teamEditorHref([{ id: 'ws-1', projects: [{ id: 'proj-1', displayName: 'Demo' }] } as unknown as RegistryWorkspaceListItem], 'Demo');
    expect(href).toBe('#/workspace/team/editor%3Aproj-1?workspace=ws-1');
    const notice: OrchestratorChatTurn = { id: 'n1', ts: '2026-12-20T10:01:00Z', role: 'orchestrator', text: 'No giver.',
      opinion: { role: 'notice', questionTurnId: 'q1', turns: 0 } };
    expect(JSON.stringify(events([...turns.slice(0, 2), notice], [], href))).toContain(`[Open team editor](${href})`);
  });
});
