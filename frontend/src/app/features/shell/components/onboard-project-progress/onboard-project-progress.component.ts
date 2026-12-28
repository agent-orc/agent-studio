import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ONBOARD_STEP_PRESENTATION, type OnboardStep, type OnboardStepKey } from '../onboard-project-dialog/onboard-project.model';

/** AGT-5514: what Studio does after "Create project", with one action on a failed step. */
@Component({
  selector: 'app-onboard-project-progress',
  standalone: true,
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './onboard-project-progress.component.html',
  styleUrl: './onboard-project-progress.component.scss',
})
export class OnboardProjectProgressComponent {
  readonly steps = input.required<readonly OnboardStep[]>();
  readonly act = output<OnboardStepKey>();
  readonly presentation = ONBOARD_STEP_PRESENTATION;
  /** Only the first failed step carries the primary button. */
  readonly firstFailed = computed(() => this.steps().find(step => step.state === 'failed' && step.action)?.key ?? null);
}
