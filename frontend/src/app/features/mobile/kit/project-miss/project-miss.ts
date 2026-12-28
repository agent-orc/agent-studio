import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { successNumber, trendText, valueText, type BriefProject } from '../../models/project-brief';
import { MobileLinkDirective } from '../mobile-link/mobile-link';

/** A project that misses its target, as a card that leads to it; on Projects and on Today. */
@Component({
  selector: 'app-project-miss',
  imports: [MobileLinkDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-miss.html',
})
export class ProjectMissComponent {
  readonly project = input.required<BriefProject>();
  protected readonly view = computed(() => {
    const number = successNumber(this.project());
    if (!number) return null;
    return {
      text: `${number.name}: ${valueText(number.value, number.unit)}, target ${valueText(number.target ?? null, number.unit)}`,
      trend: trendText(number.series),
    };
  });
}
