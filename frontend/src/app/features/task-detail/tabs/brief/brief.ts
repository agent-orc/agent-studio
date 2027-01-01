import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { OlderBriefOfferComponent } from '../../components/older-brief-offer/older-brief-offer.component';
import { BriefCheckPanelComponent } from '../../components/brief-check-panel/brief-check-panel.component';
import { TaskPromptSectionComponent } from '../prompt/prompt';

@Component({
  selector: 'app-task-brief-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [OlderBriefOfferComponent, BriefCheckPanelComponent, TaskPromptSectionComponent],
  templateUrl: './brief.html',
  styleUrl: './brief.scss',
})
export class TaskBriefTabComponent {
  readonly card = input.required<TaskDetailComponent>();
}
