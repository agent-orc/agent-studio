import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, output, untracked } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  allConfirmed, canConfirm, choiceLabels, decisionCounts, type DecisionState,
} from '../../models/decision-state.model';
import { cardName, cardStartText, cardStartTone } from '../../../../models/decision-card-starts.model';
import { laneName } from '../../../../models/lane-presentation';
import type { DecisionCardStart, DecisionCardStarts } from '../../../../models/project-docs.model';
import { containScrollKeys } from '../../../../utils/contain-scroll-keys';

/**
 * UI-1 (UI-D2): the decision rail beside the report. One row per Dossier
 * question with its options, the recommendation, a note and its own Confirm.
 * The rail and the report's inline controls read and write one decision
 * state, so a pick on either side shows on both. A recommendation stays
 * `open` and an own choice stays `marked` until it is confirmed.
 */
@Component({
  selector: 'app-dossier-decision-rail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent, PendingButtonDirective],
  templateUrl: './dossier-decision-rail.html',
  styleUrl: './dossier-decision-rail.scss',
})
export class DossierDecisionRailComponent {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly states = input.required<readonly DecisionState[]>();
  /** True when no choice can change, for example outside Human review or while the Dossier reloads. */
  readonly locked = input(false);
  /** The question being confirmed, `all` for Confirm remaining, else null. */
  readonly busy = input<string | null>(null);
  /** The question last touched in the report or the rail. */
  readonly active = input<string | null>(null);
  /** What the last confirmation did to the cards of its options. */
  readonly cardStarts = input<DecisionCardStarts | null>(null);

  readonly mark = output<{ questionId: string; optionIds: string[] }>();
  readonly note = output<{ questionId: string; note: string }>();
  readonly confirm = output<string[]>();
  readonly reveal = output<string>();

  readonly counts = computed(() => decisionCounts(this.states()));
  readonly done = computed(() => allConfirmed(this.states()));
  readonly progress = computed(() => this.counts().total ? Math.round(this.counts().confirmed / this.counts().total * 100) : 0);
  readonly remaining = computed(() => this.states().filter(canConfirm).map(item => item.questionId));
  readonly disabled = computed(() => this.locked() || this.busy() !== null);
  readonly canConfirm = canConfirm;
  readonly choiceLabels = choiceLabels;
  readonly containScrollKeys = containScrollKeys;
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
    if (item.status === 'confirmed') return `Confirmed by ${item.confirmedBy ?? 'Owner'}`;
    if (item.choice.length === 0) return 'No option chosen';
    const recommended = item.choice.length === item.recommended.length && item.choice.every(id => item.recommended.includes(id));
    return recommended ? 'Recommendation' : 'Own choice';
  }

  pick(item: DecisionState, optionId: string, checked: boolean): void {
    const optionIds = item.kind === 'multi'
      ? checked ? [...item.choice.filter(id => id !== optionId), optionId] : item.choice.filter(id => id !== optionId)
      : [optionId];
    this.mark.emit({ questionId: item.questionId, optionIds });
  }

  write(item: DecisionState, event: Event): void {
    this.note.emit({ questionId: item.questionId, note: (event.target as HTMLTextAreaElement).value });
  }
}
