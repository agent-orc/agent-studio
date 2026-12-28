import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { MobileLineChartComponent } from '../../../kit/mobile-line-chart/mobile-line-chart';
import { MobileMarkComponent } from '../../../kit/mobile-mark/mobile-mark';
import { stateWord, targetText, trendText, weekLabels, type BriefNumber } from '../../../models/project-brief';
import { ProjectBriefService } from '../../../services/project-brief.service';

/** One number of a project with its line, target and sentences; a sheet says how it is measured. */
@Component({
  selector: 'app-project-number',
  imports: [MobileLineChartComponent, MobileMarkComponent, MobileSheetComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-number.html',
})
export class ProjectNumberComponent {
  readonly number = input.required<BriefNumber>();
  /** The answer to "Is it successful?", for the number that measures it. */
  readonly verdict = input<string | null>(null);

  private readonly projects = inject(ProjectBriefService);
  protected readonly howOpen = signal(false);
  /** An answer without a history has only the newest value. */
  protected readonly series = computed(() => {
    const { series, value } = this.number();
    return series?.length ? series : [value];
  });
  protected readonly labels = computed(() => weekLabels(this.projects.brief()?.measuredAt ?? null, this.series().length));
  protected readonly trend = computed(() => trendText(this.number().series));
  protected readonly state = computed(() => {
    const { state, target, unit, better } = this.number();
    return target === undefined ? `${stateWord(state)}. No target` : `${stateWord(state)}. Target: ${targetText(target, unit, better)}`;
  });
}
