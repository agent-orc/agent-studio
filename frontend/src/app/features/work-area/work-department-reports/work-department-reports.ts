import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DEPARTMENT_STATUS, type OverviewDepartment } from '../models/department-tally';

@Component({
  selector: 'app-work-department-reports',
  imports: [DatePipe, DecimalPipe, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './work-department-reports.html',
  styleUrl: './work-department-reports.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkDepartmentReportsComponent {
  readonly reports = input.required<{ rows: readonly OverviewDepartment[]; unavailable: readonly string[] } | null>();
  readonly loading = input.required<boolean>();
  /** The header's workspace scope the reports come from (AGT-5115). */
  readonly scope = input('All workspaces');
  protected readonly status = DEPARTMENT_STATUS;
}
