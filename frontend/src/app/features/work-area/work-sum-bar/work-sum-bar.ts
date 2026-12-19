import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { laneTone } from '../../../models/lane-presentation';
import type { WorkLaneSummary } from '../../../models/work-lanes';

/**
 * Open cards as one bar by lane (Increment 3 Overview). Each segment grows by
 * its lane count, and the legend names every lane with the count the segment
 * stands for, so the visible parts add up to the panel total (R3).
 */
@Component({
  selector: 'app-work-sum-bar',
  templateUrl: './work-sum-bar.html',
  styleUrl: './work-sum-bar.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkSumBarComponent {
  readonly summary = input.required<WorkLaneSummary>();
  protected readonly laneTone = laneTone;
}
