import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { visibleTestEvidence } from '../../../test-evidence';
import { QualityPanelComponent } from '../../components/prompt-pane/quality-panel/quality-panel.component';
import { TestEvidenceStatusComponent } from '../../../test-evidence';

@Component({
  selector: 'app-task-tests-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [QualityPanelComponent, TestEvidenceStatusComponent],
  templateUrl: './tests.html',
  styleUrl: './tests.scss',
})
export class TaskTestsTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly evidence = computed(() => visibleTestEvidence(this.card().detail().info));
}
