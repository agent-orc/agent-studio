import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { developDetail, developLabel, developStateKnown, developTone, readDevelopState } from './develop-state';

@Component({
  selector: 'app-develop-state-indicator',
  standalone: true,
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './develop-state-indicator.component.html',
  styleUrl: './develop-state-indicator.component.scss',
})
export class DevelopStateIndicatorComponent {
  readonly project = input<string | null>(null);
  readonly row = readDevelopState(this.project);
  readonly known = computed(() => developStateKnown(this.row()));
  readonly label = computed(() => developLabel(this.row()));
  readonly tone = computed(() => developTone(this.row()));
  readonly detail = computed(() => developDetail(this.row()));
}
