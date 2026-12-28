import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, inject, input, signal, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import type { RoundProject } from '../../models/round-project';
import { chosenText, consequenceText, minutesTitle, resultState, titleOf, type RoundRow } from '../../models/round-question';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { seatLabel, type RoundStop } from '../../models/round-seat';
import { counted } from '../../models/round-text';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundAnswersService } from '../../services/round-answers.service';

/** The last page: every decision with its answer, one "Send" for all of them, and what became of each. */
@Component({
  selector: 'app-round-minutes',
  imports: [OwnerStepUpComponent, PendingButtonDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-minutes.html',
  styleUrl: './round-minutes.scss',
})
export class RoundMinutesComponent {
  private readonly injector = inject(Injector);
  private readonly factor = viewChild<ElementRef<HTMLElement>>('factor');
  private readonly title = viewChild<ElementRef<HTMLElement>>('title');
  protected readonly answers = inject(RoundAnswersService);
  protected readonly round = inject(MorningRoundService);

  readonly project = input.required<RoundProject>();
  readonly stops = input.required<readonly RoundStop[]>();

  protected readonly rows = computed(() => this.answers.rows().map(row => ({
    row, id: row.id, title: titleOf(row), chosen: chosenText(row), consequence: consequenceText(row),
    state: row.result && resultState(row.result), message: row.result?.kind === 'failed' ? row.result.message : null,
    action: this.action(row), stop: this.stops().find(stop => stop.seat.role.id === row.role)!,
  })));
  protected readonly headline = computed(() => minutesTitle(this.answers.rows()));
  protected readonly lead = computed(() => {
    const rows = this.answers.rows();
    const sent = rows.filter(row => row.result?.kind === 'sent').length;
    if (rows.length === 0) return `No question of ${this.project().name} or its workspace is open.`;
    if (sent === rows.length) return 'The answers are recorded where each question came from.';
    return sent > 0 ? 'What was not sent stays open in Decisions.' : 'Check them once, then send them together. An open one stays in Decisions.';
  });
  protected readonly sendLabel = computed(() => `Send ${counted(this.answers.toSend().length, 'answer', 'answers')}`);
  /** "Send" stays until the first answers went out, and as long as one can be sent. */
  protected readonly canSend = computed(() => this.answers.sending() || this.answers.toSend().length > 0
    || this.rows().length > 0 && this.rows().every(entry => entry.row.result === null));
  /** The answer the next confirmation covers. */
  protected readonly confirming = computed(() => this.answers.sending() ? null : this.answers.toConfirm()[0] ?? null);
  protected readonly confirmTarget = computed(() => {
    const result = this.confirming()?.result;
    return result?.kind === 'waits' ? result.target : null;
  });
  protected readonly confirmTitle = computed(() => {
    const count = this.answers.toConfirm().length;
    return count === 1 ? 'One answer needs your second factor.' : `${count} answers need your second factor, one after the other.`;
  });
  /** The server asked again, for example because another action used the confirmation. */
  protected readonly refused = signal(false);
  protected readonly portraitOf = portraitOf;
  protected readonly seatLabel = seatLabel;
  protected readonly titleOf = titleOf;
  protected readonly chosenText = chosenText;

  protected async send(): Promise<void> {
    this.refused.set(false);
    await this.answers.send();
    this.showResult();
  }

  protected async confirmed(): Promise<void> {
    const id = this.confirming()?.id;
    await this.answers.confirmed();
    this.refused.set(this.answers.toConfirm().some(row => row.id === id));
    this.showResult();
  }

  /** "Change" opens the page of the member at this question. */
  protected want(row: RoundRow): void {
    this.answers.wanted.set(row.id);
  }

  /** The button that was pressed is gone: the keyboard goes to the confirmation, else to the headline. */
  private showResult(): void {
    afterNextRender(() => {
      const target = (this.factor() ?? this.title())?.nativeElement;
      target?.focus({ preventScroll: true });
      target?.scrollIntoView({ block: 'nearest' });
    }, { injector: this.injector });
  }

  private action(row: RoundRow): string | null {
    if (!row.waiting || row.result?.kind === 'sent' || row.result?.kind === 'sending') return null;
    return row.result?.kind === 'changed' ? 'Look again' : row.chosen.length ? 'Change' : 'Answer';
  }
}
