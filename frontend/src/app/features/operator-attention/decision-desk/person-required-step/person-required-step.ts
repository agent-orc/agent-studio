import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { evidenceHref, type DecisionPersonStep } from '../decision-detail';

const statuses: Record<DecisionPersonStep['status'], { tone: StatusTone; label: string }> = {
  required: { tone: 'warning', label: 'Person required' },
  running: { tone: 'running', label: 'Post-merge verification running' },
  waiting: { tone: 'neutral', label: 'Waiting for Studio to observe progress' },
  observed: { tone: 'success', label: 'Outcome observed' },
};

@Component({
  selector: 'app-person-required-step',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './person-required-step.html',
  styleUrl: './person-required-step.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PersonRequiredStepComponent {
  readonly step = input.required<DecisionPersonStep>();
  readonly recheck = output<void>();
  readonly status = computed(() => statuses[this.step().status] ?? statuses.waiting);
  readonly link = computed(() => {
    const surface = this.step().surface;
    if (!surface) return null;
    if (surface.href === '/workspace/team') return '#' + surface.href;
    if (surface.href.startsWith(
      'https://github.com/agent-orc/agent-studio/blob/main/docs/operations/setup/linux-runner-host.md#',
    )) return surface.href;
    return evidenceHref(surface);
  });
}
