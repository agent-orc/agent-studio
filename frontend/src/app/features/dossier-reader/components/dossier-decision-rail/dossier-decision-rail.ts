import { DatePipe, NgTemplateOutlet } from '@angular/common';
import {
  ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, output, signal,
  untracked, viewChild,
} from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  allConfirmed, canConfirm, choiceLabels, decisionCounts, markedAnswers, railOrder, type DecisionState,
} from '../../models/decision-state.model';
import { CommentFieldComponent } from '../../../../components/comment-field/comment-field';
import { containScrollKeys } from '../../../../utils/contain-scroll-keys';

/**
 * UI-1 (UI-D2): the decision rail of the Dossier reader and the goal page. One
 * row per question with its options, the recommendation, a comment and its own
 * Confirm; a confirmed one shows its answer and takes more comment (AGT-5555).
 * The rail and the report's inline controls read and write one decision
 * state, so a pick on either side shows on both. A recommendation stays
 * `open` and an own choice stays `marked` until it is confirmed.
 */
@Component({
  selector: 'app-dossier-decision-rail',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CommentFieldComponent, DatePipe, DisclosureMarkerComponent, NgTemplateOutlet, PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './dossier-decision-rail.html',
  styleUrl: './dossier-decision-rail.scss',
})
export class DossierDecisionRailComponent {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);
  private readonly addField = viewChild<CommentFieldComponent>('addField');

  readonly states = input.required<readonly DecisionState[]>();
  /** True when no choice can change, for example outside Human review or while the Dossier reloads. */
  readonly locked = input(false);
  /** True for a person who may not decide: questions, options and answers without controls. */
  readonly readonly = input(false);
  /** The level of the rail's heading on the page around it. */
  readonly headingLevel = input(3);
  /** The question being written, `all` for several answers, else null. */
  readonly busy = input<string | null>(null);
  /** The question last touched in the report or the rail. */
  readonly active = input<string | null>(null);

  readonly mark = output<{ questionId: string; optionIds: string[] }>();
  readonly note = output<{ questionId: string; note: string }>();
  readonly confirm = output<string[]>();
  readonly reveal = output<string>();
  /** One more paragraph for the comment of a confirmed answer. */
  readonly addNote = output<{ questionId: string; note: string }>();

  readonly counts = computed(() => decisionCounts(this.states()));
  readonly done = computed(() => allConfirmed(this.states()));
  readonly progress = computed(() => this.counts().total ? Math.round(this.counts().confirmed / this.counts().total * 100) : 0);
  readonly marked = computed(() => markedAnswers(this.states()));
  /** The questions in rail order; each keeps its number in the Dossier. */
  readonly rows = computed(() => railOrder(this.states()).map(item => ({ item, number: this.states().indexOf(item) + 1 })));
  /** The confirmed answers whose options are open. */
  readonly expanded = signal<ReadonlySet<string>>(new Set());
  /** The paragraph being written, with the comment it goes below. */
  readonly adding = signal<{ questionId: string; text: string; below: string | null } | null>(null);
  readonly disabled = computed(() => this.locked() || this.busy() !== null);
  readonly canConfirm = canConfirm;
  readonly choiceLabels = choiceLabels;
  readonly containScrollKeys = containScrollKeys;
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

  // A recorded paragraph closes its field; after a failure the text stays.
  private readonly closeAddition = effect(() => {
    const states = this.states();
    const adding = untracked(this.adding);
    const item = states.find(candidate => candidate.questionId === adding?.questionId);
    if (adding && (!item || item.confirmedNote !== adding.below)) this.adding.set(null);
  });

  // A confirmed question moves and loses its button; the keyboard goes on in the list.
  private readonly keepFocus = effect(onCleanup => {
    if (this.busy() === null || !this.host.nativeElement.contains(document.activeElement)) return;
    onCleanup(() => afterNextRender(() => {
      if (!document.activeElement || document.activeElement === document.body) this.focus('[data-rail-list]');
    }, { injector: this.injector }));
  });

  tone(item: DecisionState): StatusTone {
    return item.status === 'confirmed' ? 'success' : item.status === 'marked' ? 'warning' : 'neutral';
  }

  statusLabel(item: DecisionState): string {
    if (item.status === 'confirmed') return 'Confirmed';
    if (item.status === 'marked') return 'Marked, not confirmed';
    return item.recommended.length > 0 ? 'Open, recommended' : 'Open';
  }

  /** Where the shown choice of an open question comes from. */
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
  }

  toggleOptions(questionId: string): void {
    this.expanded.update(expanded => {
      const next = new Set(expanded);
      if (!next.delete(questionId)) next.add(questionId);
      return next;
    });
  }

  startAddition(item: DecisionState): void {
    this.adding.set({ questionId: item.questionId, text: '', below: item.confirmedNote });
    afterNextRender(() => this.addField()?.focus(), { injector: this.injector });
  }

  writeAddition(text: string): void {
    this.adding.update(adding => adding && { ...adding, text });
  }

  saveAddition(): void {
    const adding = this.adding();
    if (adding?.text.trim()) this.addNote.emit({ questionId: adding.questionId, note: adding.text.trim() });
  }

  cancelAddition(): void {
    const questionId = this.adding()?.questionId;
    this.adding.set(null);
    afterNextRender(() => this.focus(`[data-question-id="${questionId}"] [data-testid="dossier-rail-add"]`), { injector: this.injector });
  }

  private focus(selector: string): void {
    this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus();
  }
}
