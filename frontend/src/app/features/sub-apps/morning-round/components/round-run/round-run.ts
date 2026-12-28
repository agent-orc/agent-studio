import { ChangeDetectionStrategy, Component, ElementRef, afterNextRender, computed, effect, inject, Injector, input, signal, untracked, viewChild } from '@angular/core';
import { choiceOf, type RoundChoice, type RoundOutcome, type RoundPlan, type RoundScope } from '../../models/round-plan';
import { ready, type RoundSeat } from '../../models/round-seat';
import { MorningRoundService } from '../../services/morning-round.service';
import { RoundBoardService } from '../../services/round-board.service';

const SCOPES: readonly RoundScope[] = ['changed', 'all'];
type Entry = RoundChoice | 'loading' | 'nothing' | null;
const LOADING: Readonly<Record<RoundScope, Entry>> = { changed: 'loading', all: 'loading' };

/** "Run again" with its menu: who would write, what it costs, and what is left of today's limit. */
@Component({
  selector: 'app-round-run',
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
  protected readonly choices = computed(() => SCOPES.map(scope => ({ scope, entry: this.entries()[scope] })).filter(({ entry }) => entry !== null));
  /** Outdates the answers for a menu that was closed. */
  private opened = 0;

  constructor() {
    effect(() => {
      this.round.project();
      untracked(() => { this.close(); this.message.set(null); });
    });
  }

  protected async toggle(): Promise<void> {
    if (this.board.run()) return;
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
  }

  protected async start(choice: RoundChoice): Promise<void> {
    if (this.starting()) return;
    const opened = this.opened;
    this.starting.set(choice.scope);
    const outcome = await this.board.start(choice.scope, choice.overLimit);
    this.starting.set(null);
    if (opened !== this.opened) {
      // The person closed the menu meanwhile and still has to see that nothing runs.
      if (outcome.kind === 'refused') this.message.set(outcome.message);
      else if (outcome.kind === 'over-limit' || outcome.kind === 'nothing') this.message.set('The run did not start. Please open the menu again.');
      return;
    }
    if (outcome.kind !== 'done') this.show(choice.scope, outcome, choice);
    if (outcome.kind !== 'over-limit' && outcome.kind !== 'nothing') this.closeToTrigger();
  }

  protected names(choice: RoundChoice): string {
    return this.seats().flatMap(({ role, member }) => {
      const person = ready(member);
      return person && choice.instanceIds.includes(person.id) ? [`${person.name} (${role.title})`] : [];
    }).join(', ');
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

  /** `before` is the choice a start was refused for; it keeps the names. */
  private show(scope: RoundScope, outcome: RoundOutcome<RoundPlan | unknown>, before?: RoundChoice): void {
    const limit = this.board.settings()?.tokenLimit ?? null;
    let entry: Entry = null;
    switch (outcome.kind) {
      case 'done': {
        const plan = outcome.value as RoundPlan;
        entry = plan.instanceIds?.length ? choiceOf(scope, plan, limit) : 'nothing';
        break;
      }
      case 'over-limit': entry = choiceOf(scope, { instanceIds: before?.instanceIds, ...outcome.plan }, limit); break;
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
