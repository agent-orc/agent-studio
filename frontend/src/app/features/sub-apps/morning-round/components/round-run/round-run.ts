import { ChangeDetectionStrategy, Component, ElementRef, afterNextRender, computed, effect, inject, Injector, input, signal, untracked, viewChild } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { containScrollKeys } from '../../../../../utils/contain-scroll-keys';
import { choiceOf, type RoundChoice, type RoundOutcome, type RoundPlan, type RoundScope } from '../../models/round-plan';
import { ready, type RoundSeat } from '../../models/round-seat';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundBoardService } from '../../services/round-board.service';

const SCOPES: readonly RoundScope[] = ['changed', 'all'];
type Entry = RoundChoice | 'loading' | 'nothing' | null;
const LOADING: Readonly<Record<RoundScope, Entry>> = { changed: 'loading', all: 'loading' };

/** "Run again" with its menu: who would write, what it costs, and each member's weekly balance. */
@Component({
  selector: 'app-round-run',
  imports: [PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-run.html',
  styleUrl: './round-run.scss',
  host: { '(document:pointerdown)': 'leave($event)', '(keydown.escape)': 'escape($event)' },
})
export class RoundRunComponent {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);
  private readonly round = inject(MorningRoundService);
  protected readonly board = inject(RoundBoardService);
  private readonly trigger = viewChild.required<ElementRef<HTMLElement>>('trigger');
  private readonly menu = viewChild<ElementRef<HTMLElement>>('menu');

  readonly seats = input.required<readonly RoundSeat[]>();

  protected readonly open = signal(false);
  protected readonly entries = signal(LOADING);
  protected readonly starting = signal<RoundScope | null>(null);
  /** Why the server did not plan or start a run. */
  protected readonly message = signal<string | null>(null);
  protected readonly containScrollKeys = containScrollKeys;
  protected readonly choices = computed(() => SCOPES.map(scope => {
    const entry = this.entries()[scope];
    const balances = this.isChoice(entry) ? entry.balances.map(row => {
      const seat = this.seats().find(candidate => candidate.role.id === row.roleId);
      const member = seat && ready(seat.member);
      const name = member?.id === row.instanceId ? member.name : seat?.role.title ?? row.roleId;
      const shortfall = row.estimatedTokens - row.tokensLeft;
      return {
        id: row.instanceId, name, estimate: row.estimatedTokens.toLocaleString('en-US'), left: row.tokensLeft.toLocaleString('en-US'),
        missing: shortfall > 0 ? shortfall.toLocaleString('en-US') : null,
      };
    }) : [];
    return { scope, entry, balances };
  }).filter(({ entry }) => entry !== null));
  /** Outdates the answers for a menu that was closed. */
  private opened = 0;

  constructor() {
    effect(() => {
      this.round.project();
      untracked(() => { this.close(); this.message.set(null); });
    });
  }

  protected async toggle(): Promise<void> {
    if (this.board.run() || this.starting()) return;
    if (this.open()) { this.close(); return; }
    const opened = ++this.opened;
    this.message.set(null);
    this.entries.set(LOADING);
    this.open.set(true);
    this.focus(() => this.menu());
    await Promise.all(SCOPES.map(async scope => {
      const outcome = await this.board.plan(scope);
      if (opened === this.opened) this.show(scope, outcome);
    }));
    if (opened !== this.opened) return;
    if (!this.choices().length) this.closeToTrigger();
    else afterNextRender(() => this.menu()?.nativeElement.scrollIntoView?.({ block: 'center' }), { injector: this.injector });
  }

  protected async start(choice: RoundChoice): Promise<void> {
    if (this.starting() || this.board.run()) return;
    const opened = this.opened;
    this.starting.set(choice.scope);
    const outcome = await this.board.start(choice.scope, choice.overLimit ? choice.instanceIds : null);
    this.starting.set(null);
    if (opened !== this.opened) {
      // The person closed the menu meanwhile and still has to see that nothing runs.
      if (outcome.kind === 'refused') this.message.set(outcome.message);
      else if (outcome.kind === 'over-limit' || outcome.kind === 'nothing') this.message.set('The run did not start. Please open the menu again.');
      return;
    }
    if (outcome.kind !== 'done') this.show(choice.scope, outcome);
    if (outcome.kind === 'over-limit') this.focus(() => this.menu());
    else if (outcome.kind !== 'nothing') this.closeToTrigger();
  }

  protected isChoice(entry: Entry): entry is RoundChoice {
    return entry !== null && typeof entry === 'object';
  }

  protected leave(event: Event): void {
    if (this.open() && !this.host.nativeElement.contains(event.target as Node)) this.close();
  }

  protected escape(event: Event): void {
    if (!this.open()) return;
    // The page around the menu stays as it is.
    event.stopPropagation();
    this.closeToTrigger();
  }

  private show(scope: RoundScope, outcome: RoundOutcome<RoundPlan>): void {
    let entry: Entry = null;
    switch (outcome.kind) {
      case 'done': {
        const plan = outcome.value;
        entry = plan.instanceIds?.length ? choiceOf(scope, plan) : 'nothing';
        break;
      }
      case 'over-limit': entry = choiceOf(scope, outcome.plan); break;
      case 'nothing': entry = 'nothing'; break;
      // The button itself says that a round is being written.
      case 'active': break;
      case 'refused': this.message.set(outcome.message); break;
    }
    this.entries.update(entries => ({ ...entries, [scope]: entry }));
  }

  private close(): void {
    this.opened++;
    this.open.set(false);
  }

  private closeToTrigger(): void {
    this.close();
    this.focus(() => this.trigger());
  }

  private focus(target: () => ElementRef<HTMLElement> | undefined): void {
    afterNextRender(() => target()?.nativeElement.focus(), { injector: this.injector });
  }
}
