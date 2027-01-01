import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, OnInit, afterNextRender, computed, inject, input, output, signal, viewChild,
} from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import type { StepUpTarget } from '../../../../models/step-up.model';
import type { DecisionBatchOutcome } from '../decision-batch/decision-batch.model';
import { DecisionMemberListComponent, type DecisionMemberRow } from '../decision-member-list/decision-member-list';
import type { WaitingRow } from '../decision-waiting';
import { OwnerAcceptanceService, type OwnerReadyCard } from '../owner-acceptance.service';

/** The server asks for this much of a reason when it accepts against open evidence. */
const REASON_LENGTH = 8;
const READS_AT_ONCE = 4;

interface Entry {
  readonly row: WaitingRow;
  readonly card: OwnerReadyCard | null;
  readonly reason: string;
  readonly outcome: DecisionBatchOutcome | null;
  readonly cause: string | null;
}

/**
 * AGT-5490: one confirmation for the cards the Owner selected. Each card goes
 * through the single acceptance route with its own reason, and each shows its
 * own outcome; a refused card does not stop the others.
 */
@Component({
  selector: 'app-decision-owner-confirm',
  imports: [DecisionMemberListComponent, DialogComponent, OwnerStepUpComponent, PendingButtonDirective],
  templateUrl: './decision-owner-confirm.html',
  styleUrl: './decision-owner-confirm.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionOwnerConfirmComponent implements OnInit {
  readonly rows = input.required<readonly WaitingRow[]>();
  readonly dismissed = output<void>();
  /** Emitted when the server answered a card, or its answer was lost, so the desk reads its list again. */
  readonly settled = output<void>();

  private readonly acceptance = inject(OwnerAcceptanceService);
  private readonly injector = inject(Injector);
  private readonly lifetime = inject(DestroyRef);
  private readonly doneButton = viewChild<ElementRef<HTMLButtonElement>>('doneButton');

  /** The selection when the dialog opened; accepted cards leave the desk behind it. */
  private readonly entries = signal<readonly Entry[]>([]);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly factor = signal<StepUpTarget | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly ready = computed(() => this.entries().filter(entry => entry.card && !settledOutcome(entry)));
  protected readonly done = computed(() => !this.loading() && !this.busy() && this.ready().length === 0);
  protected readonly accepted = computed(() => this.entries().filter(entry => entry.outcome === 'applied').length);
  protected readonly members = computed(() => this.entries().map(({ row, reason, outcome, cause }): DecisionMemberRow => ({
    id: row.id, key: row.key ?? '', title: row.title, note: row.decision?.item.ownerAcceptance?.sentence,
    reason, selected: true, outcome, cause,
  })));
  protected readonly title = computed(() => {
    const total = this.entries().length;
    return this.done() ? 'Acceptance result' : total === 1 ? 'Accept this card?' : `Accept ${total} cards?`;
  });
  protected readonly summary = computed(() => {
    const total = this.entries().length;
    return `${this.accepted()} of ${total} ${total === 1 ? 'card' : 'cards'} accepted.`;
  });

  ngOnInit(): void {
    this.entries.set(this.rows().map(row => ({
      row, card: null, outcome: null, cause: null,
      reason: ['Accepted by the Owner.', row.decision?.item.ownerAcceptance?.sentence].filter(Boolean).join(' '),
    })));
    void this.prepare();
  }

  protected cancel(): void {
    if (!this.busy()) this.dismissed.emit();
  }

  protected editReason(index: number, reason: string): void {
    // The second factor names the exact request that was refused.
    this.factor.set(null);
    this.update(index, { reason });
  }

  protected async submit(): Promise<void> {
    if (this.busy() || this.loading() || !this.ready().length) return;
    if (this.ready().some(entry => entry.reason.trim().length < REASON_LENGTH)) {
      this.error.set(`Every card needs a reason of at least ${REASON_LENGTH} characters.`);
      return;
    }
    this.error.set(null);
    this.factor.set(null);
    this.busy.set(true);
    let answered = false;
    this.entries.update(entries => entries.map(entry => this.ready().includes(entry) ? { ...entry, outcome: 'pending' } : entry));
    for (const [index, entry] of this.entries().entries()) {
      if (entry.outcome !== 'pending') continue;
      const answer = await this.acceptance.accept(entry.card!, entry.reason.trim());
      if (answer.kind === 'step-up') {
        // The factor admits this card only; the open ones wait and each may ask for its own.
        this.entries.update(entries => entries.map(open =>
          open.outcome === 'pending' ? { ...open, outcome: null } : open));
        this.factor.set(answer.target);
        break;
      }
      answered = true;
      this.update(index, answer.kind === 'applied' ? { outcome: 'applied' } : { outcome: answer.kind, cause: answer.cause });
    }
    this.busy.set(false);
    if (this.lifetime.destroyed) return;
    if (answered) this.settled.emit();
    if (this.done()) afterNextRender(() => this.doneButton()?.nativeElement.focus(), { injector: this.injector });
  }

  private async prepare(): Promise<void> {
    const waiting = [...this.entries().entries()];
    const read = async (): Promise<void> => {
      for (let next = waiting.shift(); next; next = waiting.shift()) {
        const [index, { row }] = next;
        const candidate = await this.acceptance.prepare(row.decision!.item);
        this.update(index, 'cause' in candidate ? candidate : { card: candidate });
      }
    };
    await Promise.all(Array.from({ length: READS_AT_ONCE }, read));
    this.loading.set(false);
  }

  private update(index: number, change: Partial<Entry>): void {
    this.entries.update(entries => entries.map((entry, at) => at === index ? { ...entry, ...change } : entry));
  }
}

function settledOutcome(entry: Entry): boolean {
  return entry.outcome !== null && entry.outcome !== 'pending';
}
