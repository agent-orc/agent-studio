import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { PersonaReport } from '../persona-team-view/persona-team.model';

@Component({
  selector: 'app-persona-report-content',
  standalone: true,
  imports: [DecimalPipe, StatusIndicatorComponent],
  templateUrl: './persona-report-content.html',
  styleUrl: './persona-report-content.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PersonaReportContentComponent {
  readonly report = input.required<PersonaReport>();
}
