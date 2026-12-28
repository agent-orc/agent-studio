import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { formatSeconds } from '../../models/run-figures';
import type { StudioStep } from '../../models/studio-version';
import { zoneTime } from '../../models/studio-version-text';

/** The eight steps of one version of Studio (AGT-5538): cards in a row, on the phone a list. */
@Component({
  selector: 'app-run-studio-steps',
  imports: [StatusIndicatorComponent],
  templateUrl: './run-studio-steps.html',
  styleUrl: './run-studio-steps.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunStudioStepsComponent {
  readonly steps = input.required<readonly StudioStep[]>();
  readonly timeZone = input.required<string>();

  protected time(step: StudioStep): string {
    if (step.atUtc) return zoneTime(step.atUtc, this.timeZone());
    const usual = step.usualSeconds === null ? '' : `usually ${formatSeconds(step.usualSeconds)}`;
    if (step.seconds === null) return usual || (['Done', 'Failed', 'Running', 'No report'].includes(step.label) ? 'No time reported' : '—');
    return step.label === 'Running' ? `${formatSeconds(step.seconds)} so far${usual ? `, ${usual}` : ''}` : formatSeconds(step.seconds);
  }

  /** Elapsed share of the usual time; it stays below the end while the step runs. */
  protected share(step: StudioStep): number | null {
    return step.label === 'Running' && step.seconds !== null && step.usualSeconds
      ? Math.min(95, Math.round(step.seconds / step.usualSeconds * 100)) : null;
  }
}
