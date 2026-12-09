import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { RUN_TIME_CATEGORY_LABELS, type RunTimeCategory, type RunTimeDay } from '../../models/project-run-time.model';
import { dayCategories, dayColumns, formatHours, type DayColumn } from '../cycle-time-run-time/run-time-format';

type DayKind = 'coding' | 'review';

/**
 * Hours per day by run-time category, as stacked columns relative to the
 * busiest day, for coding runs or reviews. The table under the chart lists
 * the same hours per day and category.
 */
@Component({
  selector: 'app-run-time-days',
  standalone: true,
  imports: [SegmentedControlComponent, TooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './run-time-days.component.html',
  styleUrl: './run-time-days.component.scss',
})
export class RunTimeDaysComponent {
  readonly days = input.required<readonly RunTimeDay[]>();

  readonly kind = signal<DayKind>('coding');
  readonly kinds = [
    { value: 'coding' as DayKind, label: 'Coding runs', testid: 'run-time-days-coding' },
    { value: 'review' as DayKind, label: 'Reviews', testid: 'run-time-days-review' },
  ];
  readonly columns = computed<DayColumn[]>(() => dayColumns(this.days(), this.kind()));
  readonly categories = computed<RunTimeCategory[]>(() => dayCategories(this.days(), this.kind()));
  readonly hours = formatHours;

  label(category: RunTimeCategory): string {
    return RUN_TIME_CATEGORY_LABELS[category];
  }

  cell(column: DayColumn, category: RunTimeCategory): string {
    const seconds = column.segments.find(s => s.category === category)?.seconds ?? 0;
    return seconds > 0 ? formatHours(seconds) : '–';
  }

  tooltip(column: DayColumn): string {
    return [`${column.label}: ${formatHours(column.totalSeconds)}`,
      ...column.segments.map(s => `${s.label} ${formatHours(s.seconds)}`)].join(' · ');
  }
}
