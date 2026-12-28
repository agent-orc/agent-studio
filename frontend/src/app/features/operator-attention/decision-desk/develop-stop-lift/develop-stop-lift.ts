import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, sendConfirmed, type StepUpTarget } from '../../../../models/step-up.model';
import { decisionError } from '../decision-action.service';
import type { DecisionLink } from '../decision-detail';

/** The answer of the lift route (AGT-4760). */
interface StopLift { runId: string; tipSha: string; resolvedIncidents?: string[] }

/**
 * AGT-4760: "Lift develop stop: environment fault" in Needs you. The Owner writes a reason,
 * verifies a second factor, and Studio marks the red run as an environment fault, clears the
 * stop and requests a fresh post-merge run of the current tip.
 */
@Component({
  selector: 'app-develop-stop-lift',
  imports: [OwnerStepUpComponent],
  templateUrl: './develop-stop-lift.html',
  styleUrl: './develop-stop-lift.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '[class.open]': 'open()' },
})
export class DevelopStopLiftComponent {
  private readonly http = inject(HttpClient);
  readonly route = input.required<DecisionLink>();
  readonly lifted = output<void>();
  readonly open = signal(false);
  readonly reason = signal('');
  readonly verifying = signal(false);
  readonly pending = signal(false);
  readonly error = signal('');
  readonly result = signal<StopLift | null>(null);
  readonly ready = computed(() => this.reason().trim().length > 0 && this.reason().length <= 500);

  readonly purpose = computed<StepUpTarget | null>(() => this.ready() ? {
    action: STEP_UP_ACTIONS.developStopLift, method: 'POST', url: this.route().href, body: { reason: this.reason().trim() },
    sentence: 'You confirm: lift the develop stop as an environment fault, for the reason above.',
  } : null);

  async lift(): Promise<void> {
    const purpose = this.purpose();
    if (!purpose || this.pending()) return;
    this.pending.set(true);
    this.error.set('');
    try {
      const lift = await firstValueFrom(sendConfirmed<StopLift>(this.http, purpose));
      this.result.set(lift);
      this.open.set(false);
      this.lifted.emit();
    } catch (failure) {
      this.error.set(decisionError(failure, 'The develop stop could not be lifted. Refresh and try again.'));
    } finally {
      this.pending.set(false);
    }
  }
}
