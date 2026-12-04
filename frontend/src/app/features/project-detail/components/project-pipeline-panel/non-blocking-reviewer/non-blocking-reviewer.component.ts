import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { CliModelSelectorComponent } from '../../../../../components/cli-model-selector';
import type { CliType } from '../../../../../models/task.model';
import type { PipelineStepSetting } from '../../../../task-pipeline';

type Reviewer = NonNullable<PipelineStepSetting['nonBlockingReviewer']>;

@Component({
  selector: 'app-non-blocking-reviewer',
  imports: [CliModelSelectorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './non-blocking-reviewer.component.html',
  styleUrl: './non-blocking-reviewer.component.scss',
})
export class NonBlockingReviewerComponent {
  readonly stepId = input.required<string>();
  readonly reviewer = input<Reviewer | null>();
  readonly disabled = input(false);
  readonly reviewerChange = output<Reviewer | null>();
  readonly reviewClis: readonly CliType[] = ['claude', 'codex'];
}
