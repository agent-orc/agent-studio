import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { taskPanePath } from '../../../../core/navigation/task-detail-pane';
import type { TaskInfo } from '../../../../models/task.model';
import { CardTestsService } from '../../services/card-tests.service';
import { taskUrlKey } from '../../state/task-url';
import { CardTestCoverageComponent } from './card-test-coverage/card-test-coverage';
import { CardTestFilesComponent } from './card-test-files/card-test-files';
import { CardTestRoundsComponent } from './card-test-rounds/card-test-rounds';
import { MISSING } from './card-tests-text';

/** The tests a card added, what each round checked and how well its files are covered (AGT-5863). */
@Component({
  selector: 'app-card-tests',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DecimalPipe, LoadingSurfaceComponent, CardTestCoverageComponent, CardTestFilesComponent, CardTestRoundsComponent],
  templateUrl: './card-tests.html',
  styleUrl: './card-tests.scss',
})
export class CardTestsComponent {
  protected readonly tests = inject(CardTestsService);
  readonly task = input.required<TaskInfo>();

  protected readonly missing = MISSING;
  protected readonly codeHref = computed(() => {
    const key = taskUrlKey(this.task());
    return key ? `#${taskPanePath(key, 'code')}` : null;
  });

  protected retry(): void {
    this.tests.retry(this.task().id, this.task().projectName);
  }
}
