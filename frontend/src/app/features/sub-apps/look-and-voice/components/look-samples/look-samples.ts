import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { LookMember } from '../../models/look-draft';
import { failureText, missingText, ranOver, type SampleResult } from '../../models/look-samples';
import { LookService, refusalOf } from '../../services/look.service';

/** A finished try with the tones it compared. */
interface Outcome {
  readonly member: string;
  readonly stored: string;
  readonly voice: string;
  readonly result: SampleResult | null;
  readonly problem: string | null;
}

/** "Try it": three answers of the member in the stored and in the new tone next to each other. It saves nothing. */
@Component({
  selector: 'app-look-samples',
  imports: [PendingButtonDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-samples.html',
  styleUrl: './look-samples.scss',
})
export class LookSamplesComponent {
  private readonly look = inject(LookService);
  private readonly destroyed = inject(DestroyRef);

  readonly member = input.required<LookMember>();
  /** The style text of the draft. */
  readonly voice = input.required<string>();

  /** Name of the member that answers now. The server takes one try at a time per person. */
  protected readonly asking = signal<string | null>(null);
  private readonly outcome = signal<Outcome | null>(null);

  private readonly stored = computed(() => this.look.storedVoice(this.member().id));
  protected readonly same = computed(() => this.voice() === this.stored());
  /** The last try, while its member is open and "as today" is still what the team file has. */
  protected readonly shown = computed(() => {
    const outcome = this.outcome();
    if (outcome?.member !== this.member().id || outcome.stored !== this.stored()) return null;
    return {
      problem: outcome.problem,
      changed: outcome.voice !== this.voice(),
      tokens: outcome.result?.tokens.toLocaleString('en-GB'),
      ranOver: !!outcome.result && ranOver(outcome.result),
      rows: outcome.result?.samples.map(sample => ({
        ...sample,
        answers: [
          { key: 'current', label: 'As today', text: sample.current.text, failure: failureText(sample.current.error) },
          { key: 'draft', label: 'New tone', text: sample.draft.text, failure: failureText(sample.draft.error) },
        ],
        missing: sample.comparison ? missingText(sample.comparison) : '',
      })) ?? [],
    };
  });

  protected ask(): void {
    if (this.asking() || this.same()) return;
    const tried = { member: this.member().id, stored: this.stored(), voice: this.voice() };
    this.asking.set(this.member().name);
    this.outcome.set(null);
    // Leaving the page ends the request, and with it the try on the server.
    this.look.samples(tried.member, tried.voice).pipe(takeUntilDestroyed(this.destroyed)).subscribe({
      next: result => this.finish({ ...tried, result, problem: null }),
      error: (error: unknown) => this.finish({ ...tried, result: null, problem: `There are no answers. ${refusalOf(error).message ?? 'Try again.'}` }),
    });
  }

  private finish(outcome: Outcome): void {
    this.outcome.set(outcome);
    this.asking.set(null);
  }
}
