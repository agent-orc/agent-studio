import { Injectable, computed, inject, linkedSignal, signal } from '@angular/core';
import type { TaskDetailPane } from '../../../core/navigation/task-detail-pane';
import type { CardChatView, CardFocus, CardSelection } from '../../../models/card-focus.model';
import type { CardStatement } from '../../../models/card-team.model';
import { CardChatService } from '../../../services/card-chat.service';
import { TAB_ROLES, cardQuestions, type CardQuestionFacts } from './card-questions.model';

/** The open card page: which card, which tab, and what is on record. */
export interface OpenCard {
  taskKey: string;
  taskId: string;
  watchPath: string;
  running: boolean;
  tab: TaskDetailPane;
  facts: CardQuestionFacts;
  opening: readonly CardStatement[];
}

interface Choice {
  selection: CardSelection | null;
  wholeCard: boolean;
}

/**
 * AGT-5860: what the person looks at on the card page, for the chat beside it.
 * The card page publishes the open card and tab; a tab component calls
 * {@link select} when the person picks a file, a line or a picture. No tab
 * knows the chat, so a new kind of selection needs no change there. Another
 * tab or card starts again from the tab; Overview starts from the whole card.
 */
@Injectable({ providedIn: 'root' })
export class CardChatFocusService {
  private readonly card = signal<OpenCard | null>(null);
  private readonly place = computed(() => {
    const card = this.card();
    return { taskKey: card?.taskKey, tab: card?.tab };
  }, { equal: (a, b) => a.taskKey === b.taskKey && a.tab === b.tab });
  private readonly choice = linkedSignal<{ tab?: TaskDetailPane }, Choice>({
    source: this.place,
    computation: ({ tab }) => ({ selection: null, wholeCard: tab === 'overview' }),
  });

  readonly focus = computed<CardFocus | null>(() => {
    const tab = this.card()?.tab;
    const { selection, wholeCard } = this.choice();
    if (!tab || wholeCard) return null;
    if (!selection) return { kind: 'tab', tab };
    return selection.kind === 'picture' ? { kind: 'picture', tab, pictureId: selection.pictureId } : { ...selection, tab };
  });

  readonly view = computed<CardChatView | null>(() => {
    const card = this.card();
    if (!card) return null;
    const focus = this.focus();
    const { facts, ...identity } = card;
    return {
      ...identity, focus,
      about: focus && aboutLabel(focus, this.choice().selection),
      roleId: TAB_ROLES[card.tab],
      questions: cardQuestions(card.tab, facts, focus),
      askAboutWholeCard: () => this.askAboutWholeCard(),
    };
  });

  constructor() {
    inject(CardChatService).connect(this.view);
  }

  /** The card page publishes what it shows; null when it closes. */
  showCard(card: OpenCard | null): void {
    this.card.set(card);
  }

  /** The person picked a part of the tab; null when they gave it up. */
  select(selection: CardSelection | null): void {
    if (selection) this.choice.set({ selection, wholeCard: false });
    else this.choice.update(choice => choice.selection ? { ...choice, selection: null } : choice);
  }

  askAboutWholeCard(): void {
    this.choice.set({ selection: null, wholeCard: true });
  }
}

function aboutLabel(focus: CardFocus, selection: CardSelection | null): string {
  switch (focus.kind) {
    case 'tab': return focus.tab[0].toUpperCase() + focus.tab.slice(1);
    case 'file': return fileName(focus.path);
    case 'line': return `${fileName(focus.path)}, line ${focus.line}`;
    case 'picture': return (selection?.kind === 'picture' && selection.caption) || fileName(focus.pictureId);
  }
}

function fileName(path: string): string {
  return path.slice(path.lastIndexOf('/') + 1);
}
