import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { AGENT_RECIPIENT, cardMembers, cardRecipient } from './card-recipient';
import type { ChatRecipientMember, ChatRecipientResponse } from './models/orchestrator.model';
import { CardRecipientStore } from './state/card-recipient.store';

const member = (instanceId: string, roleId: string, role = roleId): ChatRecipientMember =>
  ({ instanceId, handle: `@${instanceId}`, name: instanceId, role, roleId });
const PREVIEW: ChatRecipientResponse = {
  recipient: null, reason: 'multiple', candidates: [member('riley', 'review-lead', 'Review'), member('quinn', 'quality-lead')],
  unavailable: [{ member: member('cora', 'cost-controller'), reason: 'not-covering' }, { member: member('remy', 'release-manager'), reason: 'paused' }],
};

describe('cardRecipient', () => {
  const members = cardMembers(PREVIEW);

  it('lists who may answer, with the review lead named as such', () => {
    expect(members.map(({ participant }) => [participant.id, participant.role]))
      .toEqual([['riley', 'Review lead'], ['quinn', 'quality-lead'], ['cora', 'cost-controller']]);
  });

  it('addresses the role of the tab and leaves a missing role to Studio', () => {
    expect(cardRecipient('quality-lead', members, undefined)?.id).toBe('quinn');
    expect(cardRecipient('cost-controller', members, undefined)?.id).toBe('cora');
    expect(cardRecipient('release-manager', members, undefined)).toBeUndefined();
  });

  it('follows the choice of the person, unless that member left', () => {
    expect(cardRecipient('quality-lead', members, { participantId: 'riley' })?.id).toBe('riley');
    expect(cardRecipient('quality-lead', members, { participantId: AGENT_RECIPIENT.id })).toBe(AGENT_RECIPIENT);
    expect(cardRecipient('quality-lead', members, { participantId: null })).toBeNull();
    expect(cardRecipient('quality-lead', members, { participantId: 'gone' })?.id).toBe('quinn');
  });
});

describe('CardRecipientStore', () => {
  beforeEach(() => localStorage.clear());

  it('keeps the choice of each card across a reload and survives a broken store', () => {
    const store = TestBed.inject(CardRecipientStore);
    store.choose('FIX-20', 'riley');
    store.choose('FIX-21', null);
    TestBed.resetTestingModule();

    const restored = TestBed.inject(CardRecipientStore);
    expect(restored.choiceFor('FIX-20')).toEqual({ participantId: 'riley' });
    expect(restored.choiceFor('FIX-21')).toEqual({ participantId: null });
    expect(restored.choiceFor('FIX-22')).toBeUndefined();

    TestBed.resetTestingModule();
    localStorage.setItem('atp.studio.cardChatRecipients', '{"no":"list"}');
    expect(TestBed.inject(CardRecipientStore).choiceFor('FIX-20')).toBeUndefined();
  });
});
