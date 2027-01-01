import { participantColorIndex } from 'coding-agent-chat/core';
import { describe, expect, it } from 'vitest';
import { draftMentions, recipientChip, recipientMentionCandidates, turnAuthor } from './chat-recipient';
import type { ChatRecipientMember, ChatRecipientResponse } from './models/orchestrator.model';

const quinn: ChatRecipientMember = { instanceId: 'quality-demo', handle: '@quinn-demo', name: 'Quinn Berg', role: 'Quality lead' };
const ops: ChatRecipientMember = { instanceId: 'ops-demo', handle: '@ops-demo', name: 'Ops', role: 'Operations' };
const preview = (response: Partial<ChatRecipientResponse>): ChatRecipientResponse =>
  ({ recipient: null, reason: 'studio', candidates: [], ...response });

describe('chat recipient presentation', () => {
  it('reads @handles the way the backend resolver does', () => {
    expect(draftMentions('Ask (@quinn-demo), not mail@ops-demo or @@x')).toEqual(['@quinn-demo']);
  });

  it('maps a member reply to an author with monogram initials and a stable categorical colour', () => {
    const author = turnAuthor({
      id: 'r1', ts: '', role: 'orchestrator', text: 'Answer.',
      memberInstanceId: 'quality-demo', memberHandle: '@quinn-demo', memberName: 'Quinn Berg', memberRole: 'Quality lead',
    });
    expect(author).toEqual({
      id: 'quality-demo', name: 'Quinn Berg', handle: 'quinn-demo', role: 'Quality lead', kind: 'agent',
      avatar: { initials: 'QB', colorIndex: participantColorIndex('quality-demo') },
    });
    expect(author!.avatar!.colorIndex).toBeGreaterThanOrEqual(1);
    expect(author!.avatar!.colorIndex).toBeLessThanOrEqual(8);
    expect(turnAuthor({ id: 'r2', ts: '', role: 'orchestrator', text: 'Studio.' })).toBeNull();
    expect(turnAuthor({ id: 'u1', ts: '', role: 'user', text: 'Hi', memberInstanceId: 'quality-demo' })).toBeNull();
  });

  it('shows the picture of the team file, and only the monogram without one', () => {
    const url = '/api/workspaces/ws/portraits/abc';
    const turn = { id: 'r1', ts: '', role: 'orchestrator' as const, text: 'Answer.', memberInstanceId: 'quality-demo', memberName: 'Quinn Berg' };
    expect(turnAuthor({ ...turn, memberPortraitUrl: url })!.avatar)
      .toEqual({ initials: 'QB', colorIndex: participantColorIndex('quality-demo'), imageUrl: url });
    expect(turnAuthor(turn)!.avatar).not.toHaveProperty('imageUrl');
    const response = preview({ recipient: { ...quinn, portraitUrl: url }, reason: 'handle', candidates: [{ ...quinn, portraitUrl: url }, ops] });
    expect(recipientChip(response, 'task', '').recipient!.avatar!.imageUrl).toBe(url);
    expect(recipientMentionCandidates(response, 'task').map(candidate => candidate.avatar!.imageUrl)).toEqual([url, undefined]);
  });

  it('names the reason for each routing case', () => {
    const chip = (response: Partial<ChatRecipientResponse>, draft = '', kind: 'task' | 'project' = 'task') =>
      recipientChip(preview(response), kind, draft);
    expect(chip({ recipient: quinn, reason: 'handle' }, 'Ask @quinn-demo').reason).toBe('you wrote @quinn-demo');
    expect(chip({ recipient: quinn, reason: 'conversation' }).reason).toBe('continues this conversation');
    expect(chip({ recipient: quinn, reason: 'coverage' }).reason).toBe('covers this card');
    expect(chip({ reason: 'multiple', candidates: [quinn, ops] }, '', 'project').reason).toBe('2 members cover this project');
    expect(chip({ reason: 'studio' })).toEqual({ recipient: null, reason: '', warning: false });
    expect(chip({ reason: 'paused', unavailable: [{ member: ops, reason: 'paused' }] }, 'Ask @ops-demo'))
      .toEqual({ recipient: null, reason: '@ops-demo is paused', warning: true });
    expect(recipientChip(null, 'task', '')).toEqual({ recipient: null, reason: '', warning: false });
  });

  it('names the former handle of a renamed member even after other mentions', () => {
    const chip = recipientChip(preview({ recipient: quinn, reason: 'alias', candidates: [quinn, ops], aliasOf: '@quinn-demo' }),
      'task', 'Tell @ops-demo that @quality-demo said so');
    expect(chip.reason).toBe('was @quality-demo');
    expect(chip.recipient?.handle).toBe('quinn-demo');
  });

  it('lists covering members first and disables the others with a reason for the context', () => {
    const candidates = recipientMentionCandidates(preview({
      candidates: [quinn],
      unavailable: [{ member: ops, reason: 'not-covering' }, { member: { ...ops, instanceId: 'x' }, reason: 'out-of-scope' }],
    }), 'workbench');
    expect(candidates.map(candidate => [candidate.id, candidate.disabledReason])).toEqual([
      ['quality-demo', undefined],
      ['ops-demo', 'Does not cover this Dossier'],
      ['x', 'Does not cover this project'],
    ]);
    expect(recipientMentionCandidates(null, 'task')).toEqual([]);
  });
});
