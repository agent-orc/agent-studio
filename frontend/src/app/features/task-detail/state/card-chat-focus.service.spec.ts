import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import { TASK_DETAIL_PANES, type TaskDetailPane } from '../../../core/navigation/task-detail-pane';
import { CardChatFocusService, type OpenCard } from './card-chat-focus.service';
import { TAB_ROLES, cardQuestions, type CardQuestionFacts } from './card-questions.model';

const NOTHING: CardQuestionFacts = {
  decisionOpen: false, acceptable: false, brief: false, result: false, changedFiles: false, tests: false, live: false,
  mergeStopped: false, batch: false, pictures: false, reviewed: false, objections: false, attempts: 0, cost: false, waiters: false,
};
const EVERYTHING: CardQuestionFacts = {
  ...Object.fromEntries(Object.keys(NOTHING).map(key => [key, true])) as unknown as CardQuestionFacts, live: false, attempts: 2,
};

function card(tab: TaskDetailPane, taskKey = 'FIX-20'): OpenCard {
  return { taskKey, taskId: taskKey, watchPath: '/tmp/fixture', running: false, tab, facts: EVERYTHING, opening: [] };
}

describe('CardChatFocusService', () => {
  let service: CardChatFocusService;
  beforeEach(() => service = TestBed.inject(CardChatFocusService));

  it('is about the whole card on Overview and about the tab elsewhere', () => {
    service.showCard(card('overview'));
    expect(service.view()).toMatchObject({ focus: null, about: null, roleId: 'review-lead' });

    service.showCard(card('tests'));
    expect(service.view()).toMatchObject({ focus: { kind: 'tab', tab: 'tests' }, about: 'Tests', roleId: 'quality-lead' });

    service.askAboutWholeCard();
    expect(service.view()).toMatchObject({ focus: null, about: null });
  });

  it('names the selected file, line and picture', () => {
    service.showCard(card('code'));
    service.select({ kind: 'file', path: 'backend/Team/TeamPresentation.cs', commit: 'abc' });
    expect(service.view()).toMatchObject({
      about: 'TeamPresentation.cs', focus: { kind: 'file', tab: 'code', path: 'backend/Team/TeamPresentation.cs', commit: 'abc' },
    });
    expect(service.view()?.questions[0]).toBe('What does this file do here?');

    service.select({ kind: 'line', path: 'backend/Team/TeamPresentation.cs', line: 40, commit: 'abc' });
    expect(service.view()?.about).toBe('TeamPresentation.cs, line 40');

    service.showCard(card('pictures'));
    service.select({ kind: 'picture', pictureId: 'results/morning-round.png', caption: 'Morning round with own looks' });
    expect(service.view()).toMatchObject({
      about: 'Morning round with own looks', focus: { kind: 'picture', tab: 'pictures', pictureId: 'results/morning-round.png' },
    });
  });

  it('keeps a selection while the card updates and drops it with another tab or card', () => {
    const file = { kind: 'file', path: 'a.cs' } as const;
    service.showCard(card('code'));
    service.select(file);
    service.showCard({ ...card('code'), running: true });
    expect(service.focus()).toMatchObject(file);

    service.showCard(card('code', 'FIX-21'));
    expect(service.focus()).toEqual({ kind: 'tab', tab: 'code' });

    service.select(file);
    service.showCard(card('tests', 'FIX-21'));
    expect(service.focus()).toEqual({ kind: 'tab', tab: 'tests' });
  });

  it('keeps the whole card when a tab gives up a selection it never made', () => {
    service.showCard(card('code'));
    service.askAboutWholeCard();
    service.select(null);
    expect(service.focus()).toBeNull();
  });

  it('has nothing to say once the card page closed', () => {
    service.showCard(card('code'));
    service.showCard(null);
    expect(service.view()).toBeNull();
  });
});

describe('cardQuestions', () => {
  it('offers at most three questions per tab and none without data', () => {
    for (const tab of TASK_DETAIL_PANES) {
      const offered = cardQuestions(tab, EVERYTHING, null);
      expect(offered.length, tab).toBeGreaterThan(0);
      expect(offered.length, tab).toBeLessThanOrEqual(3);
      expect(cardQuestions(tab, NOTHING, null), tab).toEqual(tab === 'overview' ? ['What happens next?'] : []);
      expect(TAB_ROLES[tab], tab).toBeTruthy();
    }
  });
});
