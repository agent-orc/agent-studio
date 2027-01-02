import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { visibleTestEvidence } from '../../../test-evidence';
import { CardTestsComponent } from '../../components/card-tests/card-tests';
import { ConditionProofsComponent } from '../../components/card-team/condition-proofs/condition-proofs';
import { QualityPanelComponent } from '../../components/prompt-pane/quality-panel/quality-panel.component';
import { TestEvidenceStatusComponent } from '../../../test-evidence';

@Component({
  selector: 'app-task-tests-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CardTestsComponent, ConditionProofsComponent, QualityPanelComponent, TestEvidenceStatusComponent],
  templateUrl: './tests.html',
  styleUrl: './tests.scss',
})
export class TaskTestsTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly evidence = computed(() => visibleTestEvidence(this.card().detail().info));
}
