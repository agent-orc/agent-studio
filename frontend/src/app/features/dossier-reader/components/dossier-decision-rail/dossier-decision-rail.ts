import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { NgTemplateOutlet } from '@angular/common';
import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, output, signal, untracked,
} from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { CommentFieldComponent } from '../../../../components/comment-field/comment-field';
import { cardName, cardStartText, cardStartTone } from '../../../../models/decision-card-starts.model';
import { laneName } from '../../../../models/lane-presentation';
import type { DecisionCardStart, DecisionCardStarts } from '../../../../models/project-docs.model';
import { containScrollKeys } from '../../../../utils/contain-scroll-keys';
import {
  MAX_NOTE, addedNote, allConfirmed, canConfirm, choiceLabels, decisionCounts, extendNote, markedQuestions, type DecisionState,
} from '../../models/decision-state.model';
import { DossierDecisionCommentsComponent } from '../dossier-decision-comments/dossier-decision-comments';
import { DossierDecisionProgressComponent } from '../dossier-decision-progress/dossier-decision-progress';

/**
 * UI-1 (UI-D2): the decision rail of a Dossier. Open questions come first, each
 * with its options, the recommendation, a comment and its own Confirm; an answer
 * the Dossier records is collapsed to question, choice and comment (AGT-5555).
 * The rail and the document's inline controls read and write one decision
 * state, so a pick on either side shows on both. A recommendation stays
 * `open` and an own choice stays `marked` until it is confirmed.
 */
@Component({
  selector: 'app-dossier-decision-rail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, CommentFieldComponent, DisclosureMarkerComponent, DossierDecisionCommentsComponent, DossierDecisionProgressComponent, NgTemplateOutlet,
    PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './dossier-decision-rail.html',
  styleUrl: './dossier-decision-rail.scss',
})
export class DossierDecisionRailComponent {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  readonly states = input.required<readonly DecisionState[]>();
  /** True when no choice can change, for example outside Human review or while the Dossier reloads. */
  readonly locked = input(false);
  /** The question being confirmed, `all` for several at once, else null. */
  readonly busy = input<string | null>(null);
  /** The question last touched in the report or the rail. */
  readonly active = input<string | null>(null);
  /** False for a person who may only read: questions, options and answers without controls. */
  readonly canDecide = input(true);
  /** Why nothing can be decided here; it stands in place of the explanation. */
  readonly notice = input<string | null>(null);
  /** `panel` fills its place and scrolls inside; `page` takes its natural height. */
  readonly layout = input<'panel' | 'page'>('panel');
  /** The place of the title in the outline of the page. */
  readonly headingLevel = input(3);
  /** What the last confirmation did to the cards of its options. */
  readonly cardStarts = input<DecisionCardStarts | null>(null);
  /** Who plans the cards of an answer that names none; null leaves it to the document. */
  readonly planner = input<string | null>(null);

  readonly mark = output<{ questionId: string; optionIds: string[] }>();
  readonly note = output<{ questionId: string; note: string }>();
  readonly confirm = output<string[]>();
  /** A new paragraph for the comment of a confirmed answer. */
  readonly addComment = output<{ questionId: string; text: string }>();
  readonly reveal = output<string>();

  readonly counts = computed(() => decisionCounts(this.states()));
  readonly done = computed(() => allConfirmed(this.states()));
  readonly progress = computed(() => this.counts().total ? Math.round(this.counts().confirmed / this.counts().total * 100) : 0);
  /** Only own choices are confirmed together; an untouched recommendation stays open. */
  readonly marked = computed(() => markedQuestions(this.states()));
  /** What waits comes first; each question keeps the number it has in the document. */
  readonly rows = computed(() => this.states().map((item, index) => ({ item, number: index + 1 }))
    .sort((a, b) => Number(a.item.status === 'confirmed') - Number(b.item.status === 'confirmed')));
  /** The confirmed questions whose options are open. */
  readonly opened = signal<ReadonlySet<string>>(new Set());
  readonly disabled = computed(() => this.locked() || this.busy() !== null);
  readonly canConfirm = canConfirm;
  readonly choiceLabels = choiceLabels;
  readonly addedNote = addedNote;
  readonly cardName = cardName;
  readonly cardStartText = cardStartText;
  readonly cardStartTone = cardStartTone;
  readonly laneName = laneName;
  private readonly startedCards = computed(() =>
    new Map((this.cardStarts()?.answers ?? []).map(answer => [answer.decisionId, answer.cards])));
  /** How many shown choices still wait: marked own picks and open recommendations; together with the confirmed count they make the total. */
  readonly waiting = computed(() => [
    ...(this.counts().marked ? [`${this.counts().marked} marked`] : []),
    ...(this.counts().open ? [`${this.counts().open} open`] : []),
  ].join(' · '));

  /** The question whose Confirm had the focus; its row collapses once the document has the answer. */
  private confirming: string | null = null;
  private readonly focusConfirmed = effect(() => {
    const item = this.states().find(state => state.questionId === this.confirming);
    if (item?.status !== 'confirmed' || this.disabled()) return;
    this.confirming = null;
    this.keepFocus(item.questionId, row => row.querySelector('[data-testid="dossier-rail-toggle"]'));
  });

  // The rail scrolls itself, never the page: a pick in the report brings its row into the rail's view.
  private readonly follow = effect(() => {
    const id = this.active();
    if (!id) return;
    untracked(() => {
      const list = this.host.nativeElement.querySelector<HTMLElement>('[data-rail-list]');
      const row = Array.from(list?.querySelectorAll<HTMLElement>('[data-question-id]') ?? [])
        .find(candidate => candidate.dataset['questionId'] === id);
      if (!list || !row || list.scrollHeight <= list.clientHeight) return;
      const top = row.offsetTop - list.offsetTop;
      if (top < list.scrollTop || top + row.offsetHeight > list.scrollTop + list.clientHeight)
        list.scrollTop = Math.max(0, top - 8);
    });
  });

  cardsOf(item: DecisionState): readonly DecisionCardStart[] {
    return this.startedCards().get(item.questionId) ?? [];
  }

  /** Only a rail that scrolls itself keeps the scroll keys; on a page they scroll the page. */
  onListKey(event: KeyboardEvent): void {
    if (this.layout() === 'panel') containScrollKeys(event);
  }

  tone(item: DecisionState): StatusTone {
    return item.status === 'confirmed' ? 'success' : item.status === 'marked' ? 'warning' : 'neutral';
  }

  statusLabel(item: DecisionState): string {
    if (item.status === 'confirmed') return 'Confirmed';
    if (item.status === 'marked') return 'Marked, not confirmed';
    return item.recommended.length > 0 ? 'Open, recommended' : 'Open';
  }

  /** Where the shown choice comes from. */
  provenance(item: DecisionState): string {
    if (item.choice.length === 0) return 'No option chosen';
    const recommended = item.choice.length === item.recommended.length && item.choice.every(id => item.recommended.includes(id));
    return recommended ? 'Recommendation' : 'Own choice';
  }

  pick(item: DecisionState, optionId: string, checked: boolean): void {
    const optionIds = item.kind === 'multi'
      ? checked ? [...item.choice.filter(id => id !== optionId), optionId] : item.choice.filter(id => id !== optionId)
      : [optionId];
    this.mark.emit({ questionId: item.questionId, optionIds });
    // A changed answer moves to the open questions; the focus goes with it.
    this.keepFocus(item.questionId, row => Array.from(row.querySelectorAll<HTMLElement>('[data-option-id]'))
      .find(option => option.dataset['optionId'] === optionId)?.querySelector('input') ?? null);
  }

  /** Taking the recommended option that is already shown is a choice, too; the browser reports no change for it, and no click for Space. */
  choose(item: DecisionState, optionId: string): void {
    if (item.kind === 'single' && item.status === 'open' && item.choice.includes(optionId)) this.pick(item, optionId, true);
  }

  toggle(questionId: string): void {
    this.opened.update(opened => {
      const next = new Set(opened);
      if (!next.delete(questionId)) next.add(questionId);
      return next;
    });
  }

  confirmOne(questionId: string): void {
    this.confirming = questionId;
    this.opened.update(opened => new Set([...opened].filter(id => id !== questionId)));
    this.confirm.emit([questionId]);
  }

  /** What the comment may still take; the recorded part counts, too. */
  noteRoom(item: DecisionState): number {
    return MAX_NOTE - (item.confirmedNote ? item.confirmedNote.length + 2 : 0);
  }

  write(item: DecisionState, text: string): void {
    this.note.emit({ questionId: item.questionId, note: extendNote(item.confirmedNote, text) });
  }

  private keepFocus(questionId: string, find: (row: HTMLElement) => HTMLElement | null): void {
    afterNextRender(() => {
      const row = Array.from(this.host.nativeElement.querySelectorAll<HTMLElement>('[data-question-id]'))
        .find(candidate => candidate.dataset['questionId'] === questionId);
      const target = row ? find(row) : null;
      const focused = document.activeElement;
      // Only a focus the change took away is restored, never one the person moved on.
      if (target && (!focused || focused === document.body)) target.focus();
    }, { injector: this.injector });
  }
}
